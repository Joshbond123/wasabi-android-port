using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using NBitcoin;
using NBitcoin.RPC;
using Wasabi.Port.Policy;

namespace Wasabi.Android;

/// <summary>
/// Holds the open wallet for the app: one <see cref="NodeWallet"/> plus the Tor-gated RPC client
/// it talks through. Everything here is real; when something cannot be done (no node configured,
/// Tor down, wrong password) the caller gets an exception with the actual reason and the UI shows
/// that reason.
/// </summary>
public sealed class WalletSession
{
	private readonly Context _context;

	public WalletSession(TorSupervisor tor, Context context)
	{
		Tor = tor ?? throw new ArgumentNullException(nameof(tor));
		_context = context ?? throw new ArgumentNullException(nameof(context));
	}

	public TorSupervisor Tor { get; }

	public NodeWallet? Wallet { get; private set; }

	public RPCClient? Rpc { get; private set; }

	public WalletSnapshot? LastSnapshot { get; private set; }

	public string WalletDirectory => Path.Combine(_context.FilesDir!.AbsolutePath, "wallets");

	public bool HasWallet => Wallet is not null;

	public string NetworkName => SelectedNetwork.ToString();

	/// <summary>Main net is supported but the UI defaults to a test chain, as the brief requires.</summary>
	public static Network SelectedNetwork { get; private set; } = Network.TestNet;

	public static void SelectNetwork(Network network) => SelectedNetwork = network;

	public static IReadOnlyList<Network> SupportedNetworks { get; } = [Network.TestNet, Network.RegTest, Network.Main];

	/// <summary>
	/// Opens a Tor-gated RPC client for the configured node. Throws
	/// <see cref="ClearnetBlockedException"/> when Tor is not usable — the wallet never falls back.
	/// </summary>
	public RPCClient OpenRpc(NodeSettings settings)
	{
		ArgumentNullException.ThrowIfNull(settings);

		string credential = NodeSettings.LoadCredential(_context)
			?? throw new InvalidOperationException("No node credential stored. Configure the node first.");

		Rpc = TorRpcClientFactory.CreateRaw(
			settings.ToEndpoint(credential),
			SelectedNetwork,
			Tor.Gate,
			Tor.SocksProxyUri);

		return Rpc;
	}

	public NodeWallet CreateWallet(string name, string password, NodeSettings settings)
	{
		Direct_EnsureNotOpen();
		Wallet = NodeWallet.Create(WalletDirectory, name, password, SelectedNetwork, settings.IsConfigured ? OpenRpc(settings) : null);
		return Wallet;
	}

	public NodeWallet RecoverWallet(string name, Mnemonic mnemonic, string password, NodeSettings settings)
	{
		Direct_EnsureNotOpen();
		Wallet = NodeWallet.Recover(WalletDirectory, name, mnemonic, password, SelectedNetwork, settings.IsConfigured ? OpenRpc(settings) : null);
		return Wallet;
	}

	public NodeWallet OpenWallet(string name, string password, NodeSettings settings)
	{
		Direct_EnsureNotOpen();
		string path = NodeWallet.WalletPath(WalletDirectory, name);
		Wallet = NodeWallet.Load(path, password, SelectedNetwork, settings.IsConfigured ? OpenRpc(settings) : null);
		return Wallet;
	}

	/// <summary>Locks this session without deleting its encrypted wallet file.</summary>
	public void CloseWallet()
	{
		Wallet?.Dispose();
		Wallet = null;
		LastSnapshot = null;
		Rpc = null;
	}

	public async Task<WalletSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
	{
		NodeWallet wallet = Wallet ?? throw new InvalidOperationException("No wallet is open.");
		LastSnapshot = await wallet.RefreshAsync(cancellationToken).ConfigureAwait(false);
		return LastSnapshot;
	}

	public async Task<string> GetReceiveAddressAsync()
	{
		NodeWallet wallet = Wallet ?? throw new InvalidOperationException("No wallet is open.");
		return await Task.FromResult(wallet.GetReceiveAddress()).ConfigureAwait(false);
	}

	public async Task<uint256> SendAsync(string destination, Money amount, FeeRate feeRate, CancellationToken cancellationToken = default)
	{
		NodeWallet wallet = Wallet ?? throw new InvalidOperationException("No wallet is open.");
		uint256 txid = await wallet
			.SendAsync(destination, amount, feeRate, cancellationToken)
			.ConfigureAwait(false);

		// Refresh so the overview screen cannot keep showing a stale balance after a spend.
		LastSnapshot = await wallet.RefreshAsync(cancellationToken).ConfigureAwait(false);
		return txid;
	}

	public IEnumerable<string> ListWallets() => NodeWallet.ListWallets(WalletDirectory);

	private void Direct_EnsureNotOpen()
	{
		if (Wallet is not null)
		{
			throw new InvalidOperationException("A wallet is already open in this session.");
		}
	}
}
