using System;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using NBitcoin;
using Wasabi.Port.Policy;
using Wasabi.Port.Wallet;

namespace Wasabi.Android;

/// <summary>
/// Process-wide holder for the things that must exist once: the Tor daemon, the network gate and
/// the open wallet. Activities and the foreground service share it, so the wallet survives the UI
/// being destroyed and the service does not start a second tor.
/// </summary>
public static class WalletRuntime
{
	private static readonly SemaphoreSlim TorLock = new(1, 1);
	private static readonly SemaphoreSlim WalletLock = new(1, 1);

	public static TorSupervisor? Tor { get; private set; }

	public static WalletService? Wallet { get; private set; }

	public static AppConfig Config { get; private set; } = AppConfig.Default;

	public static BridgeOptions Bridges { get; private set; } = BridgeOptions.Direct;

	public static string? LastTorDetail { get; private set; }

	public static void Initialize(Context context)
	{
		ArgumentNullException.ThrowIfNull(context);
		Config = AppConfigStore.Load(context);
		Bridges = BridgeSettingsStore.Load(context);

		ApplicationContext = context.ApplicationContext;
		Tor ??= new TorSupervisor(context);
		Tor.Bridges = Bridges;
	}

	public static Context? ApplicationContext { get; private set; }

	public static void UpdateConfig(Context context, AppConfig config)
	{
		Config = config;
		AppConfigStore.Save(context, config);
	}

	public static void UpdateBridges(Context context, BridgeOptions bridges)
	{
		Bridges = bridges;
		BridgeSettingsStore.Save(context, bridges);
		if (Tor is not null)
		{
			Tor.Bridges = bridges;
		}
	}

	/// <summary>Starts tor once per process; concurrent callers await the same start.</summary>
	public static async Task<TorStartResult> EnsureTorAsync(CancellationToken cancellationToken)
	{
		if (Tor is null)
		{
			throw new InvalidOperationException("WalletRuntime.Initialize was not called.");
		}

		await TorLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (Tor.Gate.State == TorGateState.Connected)
			{
				return new TorStartResult(true, Tor.Gate.State, null, "already running", Tor.TorBinaryPath);
			}

			TorStartResult result = await Tor.StartAsync(cancellationToken).ConfigureAwait(false);
			LastTorDetail = result.Detail;
			return result;
		}
		finally
		{
			TorLock.Release();
		}
	}

	/// <summary>
	/// Opens (or returns) the wallet, which requires Tor to be up first: the wallet's only chain
	/// view is the node, and the node is only reachable through Tor.
	/// </summary>
	public static async Task<(WalletService? Wallet, string? Error)> OpenWalletAsync(
		string password,
		CancellationToken cancellationToken)
	{
		if (ApplicationContext is null || Tor is null)
		{
			return (null, "runtime not initialized");
		}

		TorStartResult tor = await EnsureTorAsync(cancellationToken).ConfigureAwait(false);
		if (!tor.Ok)
		{
			return (null, $"Tor is not available: {tor.Detail}");
		}

		if (Wallet is not null)
		{
			return (Wallet, null);
		}

		await WalletLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (Wallet is not null)
			{
				return (Wallet, null);
			}

			if (!Config.IsNodeConfigured)
			{
				return (null, "No Bitcoin node configured. Add one in Settings — this wallet has no other backend.");
			}

			Network network = NetworkFor(Config.Network);
			string walletPath = System.IO.Path.Combine(
				ApplicationContext.FilesDir!.AbsolutePath,
				$"{Config.WalletName}.json");

			var endpoint = new NodeEndpoint
			{
				Host = Config.NodeHost.Trim(),
				Port = Config.NodePort,
				Credential = Config.NodeCredential,
			};

			if (System.IO.File.Exists(walletPath))
			{
				Wallet = await WalletService
					.LoadAsync(walletPath, password, network, endpoint, Tor.Gate, Tor.SocksProxyUri, Config.NodeWalletName, cancellationToken)
					.ConfigureAwait(false);
			}
			else
			{
				Wallet = await WalletService
					.CreateAsync(walletPath, password, network, endpoint, Tor.Gate, Tor.SocksProxyUri, Config.NodeWalletName, cancellationToken)
					.ConfigureAwait(false);
			}

			return (Wallet, null);
		}
		catch (Exception ex)
		{
			return (null, $"{ex.GetType().Name}: {ex.Message}");
		}
		finally
		{
			WalletLock.Release();
		}
	}

	public static void CloseWallet()
	{
		Wallet?.Dispose();
		Wallet = null;
	}

	public static Network NetworkFor(string name) => name.ToLowerInvariant() switch
	{
		"mainnet" => Network.Main,
		"testnet" => Network.TestNet,
		"testnet4" => Network.TestNet4,
		"signet" => Network.Signet,
		"regtest" => Network.RegTest,
		_ => Network.TestNet4,
	};
}
