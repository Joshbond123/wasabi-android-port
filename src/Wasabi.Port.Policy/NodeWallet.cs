using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using NBitcoin.RPC;
using WalletWasabi.Blockchain.Analysis.Clustering;
using WalletWasabi.Blockchain.Keys;
using WalletWasabi.Models;

namespace Wasabi.Port.Policy;

/// <summary>Everything the UI needs to draw the wallet, taken from real sources only.</summary>
public sealed record WalletSnapshot(
	Money Balance,
	int UtxoCount,
	long NodeHeight,
	string Chain,
	string NodeDetail);

/// <summary>One unspent output owned by this wallet, as the node reports it.</summary>
public sealed record WalletCoin(uint256 TxId, uint VOut, Money Amount, Script ScriptPubKey);

/// <summary>
/// A real Bitcoin wallet on top of the genuine Wasabi key manager.
/// <para>
/// This is deliberately not a reimplementation of Wasabi's wallet stack. Key generation, seed
/// encryption, BIP32/BIP84 derivation and gap-limit management all come from
/// <see cref="KeyManager"/>; transaction construction and signing come from NBitcoin, which is the
/// same library Wasabi itself signs with. What this class adds is only the glue a phone-sized node
/// client needs: ask the user's node which of our scripts are funded, build a transaction, sign it,
/// broadcast it — all through the Tor-gated RPC client.
/// </para>
/// <para>
/// Scope, stated plainly: no BIP158 filter sync (Wasabi normally downloads filters from the
/// coordinator's server), no CoinJoin inputs, no coin control. Utxo discovery uses
/// <c>scantxoutset</c> against the user's own node, which is exact for the UTXO set but only sees
/// confirmed outputs.
/// </para>
/// </summary>
public sealed class NodeWallet : IDisposable
{
	private readonly RPCClient? _rpc;

	private RPCClient RequireRpc() => _rpc ?? throw new InvalidOperationException("No Bitcoin network connection is configured. Wallet keys are available offline; balance and sending require a node.");
	private readonly Network _network;
	private readonly string _password;
	private KeyManager _keys;
	private bool _disposed;

	private NodeWallet(KeyManager keys, RPCClient? rpc, Network network, string password)
	{
		_keys = keys;
		_rpc = rpc;
		_network = network;
		_password = password;
	}

	public KeyManager Keys => _keys;

	public Network Network => _network;

	public string WalletFilePath => _keys.FilePath ?? string.Empty;

	/// <summary>The mnemonic, available only in the moment right after creation.</summary>
	public Mnemonic? NewlyCreatedMnemonic { get; private set; }

	public string WalletName => _keys.WalletName;

	/// <summary>Drop the one-time display reference after the user confirms their backup.</summary>
	public void ForgetNewlyCreatedMnemonic() => NewlyCreatedMnemonic = null;

	/// <summary>Restrict wallet names to a single portable filename under the wallet directory.</summary>
	public static string WalletPath(string directory, string name)
	{
		if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name is "." or ".." ||
			name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
		{
			throw new ArgumentException("Use 1–80 letters, numbers, hyphens or underscores for the wallet name.", nameof(name));
		}
		return Path.Combine(directory, name + ".json");
	}

	/// <summary>Creates a fresh BIP84 wallet, encrypted with <paramref name="password"/>.</summary>
	public static NodeWallet Create(string walletDirectory, string walletName, string password, Network network, RPCClient? rpc)
	{
		Directory.CreateDirectory(walletDirectory);
		RestrictDirectory(walletDirectory);

		string path = WalletPath(walletDirectory, walletName);
		if (File.Exists(path))
		{
			throw new InvalidOperationException($"A wallet named '{walletName}' already exists.");
		}

		KeyManager keys = KeyManager.CreateNew(out Mnemonic mnemonic, password, network, path);
		return new NodeWallet(keys, rpc, network, password) { NewlyCreatedMnemonic = mnemonic };
	}

	/// <summary>Restores a wallet from an existing mnemonic; the fingerprint and addresses must match.</summary>
	public static NodeWallet Recover(string walletDirectory, string walletName, Mnemonic mnemonic, string password, Network network, RPCClient? rpc)
	{
		ArgumentNullException.ThrowIfNull(mnemonic);
		Directory.CreateDirectory(walletDirectory);
		RestrictDirectory(walletDirectory);

		string path = WalletPath(walletDirectory, walletName);
		if (File.Exists(path))
		{
			throw new InvalidOperationException($"A wallet named '{walletName}' already exists. Choose a different name.");
		}

		KeyManager keys = KeyManager.Recover(
			mnemonic,
			password,
			network,
			KeyManager.GetAccountKeyPath(network, ScriptPubKeyType.Segwit),
			filePath: path);

		return new NodeWallet(keys, rpc, network, password);
	}

	/// <summary>Opens an existing encrypted wallet file.</summary>
	public static NodeWallet Load(string walletFilePath, string password, Network network, RPCClient? rpc)
	{
		if (!File.Exists(walletFilePath))
		{
			throw new FileNotFoundException("No wallet file at that path.", walletFilePath);
		}

		KeyManager keys = KeyManager.FromFile(walletFilePath);
		var wallet = new NodeWallet(keys, rpc, network, password);

		// Real password check: derive the account key with the supplied password and compare it
		// with the account xpub stored in the file. A wrong password must fail here, not later.
		ExtKey master = keys.GetMasterExtKey(password);
		if (!master.Derive(keys.SegwitAccountKeyPath).Neuter().PubKey.Equals(keys.SegwitExtPubKey.PubKey))
		{
			throw new InvalidOperationException("Wrong wallet password.");
		}

		return wallet;
	}

	public static IEnumerable<string> ListWallets(string walletDirectory)
		=> Directory.Exists(walletDirectory)
			? Directory.EnumerateFiles(walletDirectory, "*.json").Select(Path.GetFileNameWithoutExtension).OfType<string>()
			: [];

	/// <summary>A fresh receive address from the genuine key manager, gap limit respected.</summary>
	public string GetReceiveAddress()
	{
		HdPubKey key = _keys.GetNextReceiveKey(LabelsArray.Empty, ScriptPubKeyType.Segwit);
		return key.P2wpkhScript.GetDestinationAddress(_network)?.ToString()
			?? throw new InvalidOperationException("The key manager returned a script with no address.");
	}

	/// <summary>Every script we own, as scripts (used for discovery and change).</summary>
	private IEnumerable<(HdPubKey Key, Script Script)> OwnedScripts()
		=> _keys.GetKeys().Select(k => (k, k.P2wpkhScript));

	/// <summary>
	/// Asks the node which of our scripts are funded. <c>scantxoutset</c> is used because the node
	/// is somebody else's wallet: it does not know our addresses and we do not want to import them.
	/// </summary>
	public async Task<IReadOnlyList<WalletCoin>> DiscoverCoinsAsync(CancellationToken cancellationToken = default)
	{
		var descriptors = OwnedScripts()
			.Select(o => $"addr({o.Script.GetDestinationAddress(_network)})")
			.Distinct()
			.ToArray();

		if (descriptors.Length == 0)
		{
			return [];
		}

		// Chunked: a 40+ descriptor scan in one RPC is fine, but keep the request bounded.
		var coins = new List<WalletCoin>();
		foreach (string[] chunk in descriptors.Chunk(40))
		{
			RPCResponse response = await RequireRpc()
				.SendCommandAsync("scantxoutset", cancellationToken, "start", chunk)
				.ConfigureAwait(false);

			if (response.Error is not null)
			{
				throw new InvalidOperationException($"scantxoutset failed: {response.Error.Message}");
			}

			Newtonsoft.Json.Linq.JToken unspents = response.Result?["unspents"] ?? new Newtonsoft.Json.Linq.JArray();
			foreach (Newtonsoft.Json.Linq.JToken unspent in unspents.Children())
			{
				coins.Add(new WalletCoin(
					uint256.Parse(unspent.Value<string>("txid")!.ToUpperInvariant()),
					unspent.Value<uint>("vout"),
					Money.Coins(unspent.Value<decimal>("amount")),
					Script.FromHex(unspent.Value<string>("scriptPubKey")!)));
			}
		}

		return coins;
	}

	/// <summary>Balance and node state in one round trip, for the overview screen.</summary>
	public async Task<WalletSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
	{
		WalletSnapshot node = await ReadNodeAsync(cancellationToken).ConfigureAwait(false);
		IReadOnlyList<WalletCoin> coins = await DiscoverCoinsAsync(cancellationToken).ConfigureAwait(false);
		Money total = coins.Aggregate(Money.Zero, (sum, c) => sum + c.Amount);
		return node with { Balance = total, UtxoCount = coins.Count };
	}

	private async Task<WalletSnapshot> ReadNodeAsync(CancellationToken cancellationToken)
	{
		RPCResponse info = await RequireRpc().SendCommandAsync("getblockchaininfo", cancellationToken).ConfigureAwait(false);
		long height = info.Result?.Value<long>("blocks") ?? -1;
		string chain = info.Result?.Value<string>("chain") ?? "unknown";
		return new WalletSnapshot(Money.Zero, 0, height, chain, $"node at height {height} on {chain}");
	}

	/// <summary>
	/// Builds and signs a transaction spending our coins to <paramref name="destination"/>.
	/// Throws if the wallet cannot cover amount + fee; it never guesses or substitutes funds.
	/// </summary>
	public async Task<Transaction> BuildTransactionAsync(
		string destination,
		Money amount,
		FeeRate feeRate,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(amount);

		BitcoinAddress to = BitcoinAddress.Create(destination, _network);
		IReadOnlyList<WalletCoin> coins = await DiscoverCoinsAsync(cancellationToken).ConfigureAwait(false);
		if (coins.Count == 0)
		{
			throw new InvalidOperationException("No confirmed coins for this wallet on the node.");
		}

		var builder = _network.CreateTransactionBuilder();
		builder.AddCoins(coins.Select(c => new Coin(c.TxId, c.VOut, c.Amount, c.ScriptPubKey)));

		// Wasabi's own key lookup: it selects the keys whose scripts are actually being spent
		// (external or change, segwit or taproot) and derives them from the decrypted master key.
		// Hand-rolling this is exactly how you sign with the wrong key and get a witness that
		// does not match the output — the node rejects it with 'witness program hash mismatch'.
		// NBitcoin's Key is not an ISecret in this version, so wrap each one in a BitcoinSecret,
		// which is what the transaction builder accepts.
		ISecret[] secrets = _keys
			.GetSecrets(_password, coins.Select(c => c.ScriptPubKey).ToArray())
			.Select(k => (ISecret)new BitcoinSecret(k, _network))
			.ToArray();

		if (secrets.Length == 0)
		{
			throw new InvalidOperationException("None of the coins belong to this wallet's keys.");
		}

		builder.AddKeys(secrets);

		HdPubKey changeKey = _keys.GetNextReceiveKey(LabelsArray.Empty, ScriptPubKeyType.Segwit);
		Script change = changeKey.P2wpkhScript;

		builder.Send(to, amount);
		builder.SetChange(change);
		builder.SendEstimatedFees(feeRate);

		return builder.BuildTransaction(sign: true);
	}

	/// <summary>Broadcasts a signed transaction through the node (over Tor).</summary>
	public async Task<uint256> BroadcastAsync(Transaction tx, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(tx);

		RPCResponse response = await RequireRpc()
			.SendCommandAsync("sendrawtransaction", cancellationToken, tx.ToHex())
			.ConfigureAwait(false);

		if (response.Error is not null)
		{
			throw new InvalidOperationException($"The node rejected the transaction: {response.Error.Message}");
		}

		string txid = response.Result?.ToObject<string>()
			?? throw new InvalidOperationException("The node returned no transaction id.");
		return uint256.Parse(txid);
	}

	/// <summary>Build, sign and broadcast in one step; the send screen's only entry point.</summary>
	public async Task<uint256> SendAsync(
		string destination,
		Money amount,
		FeeRate feeRate,
		CancellationToken cancellationToken = default)
	{
		Transaction tx = await BuildTransactionAsync(destination, amount, feeRate, cancellationToken).ConfigureAwait(false);
		return await BroadcastAsync(tx, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>Waits for the node to report the transaction in a block.</summary>
	public async Task<long> WaitForConfirmationsAsync(
		uint256 txId,
		TimeSpan timeout,
		CancellationToken cancellationToken = default)
	{
		DateTime deadline = DateTime.UtcNow + timeout;
		while (DateTime.UtcNow < deadline)
		{
			try
			{
				RPCResponse raw = await RequireRpc()
					.SendCommandAsync("getrawtransaction", cancellationToken, txId.ToString(), 1)
					.ConfigureAwait(false);

				if (raw.Error is null && raw.Result?["confirmations"] is not null)
				{
					return raw.Result.Value<long>("confirmations");
				}
			}
			catch (Exception)
			{
				// Still in the mempool or not yet visible; try again.
			}

			await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
		}

		return 0;
	}

	private static void RestrictDirectory(string path)
	{
		// Owner-only, mirroring what the Android sandbox gives us for free.
		try
		{
			if (!OperatingSystem.IsWindows())
			{
				File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
			}
		}
		catch (Exception)
		{
			// Best effort; the Android app directory is already private.
		}
	}

	public void Dispose()
	{
		NewlyCreatedMnemonic = null;
		_disposed = true;
	}
}
