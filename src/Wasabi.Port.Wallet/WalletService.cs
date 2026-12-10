using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using NBitcoin.Policy;
using Wasabi.Port.Policy;
using WalletWasabi.Blockchain.Analysis.Clustering;
using WalletWasabi.Blockchain.Keys;
using WalletWasabi.Wallets;

namespace Wasabi.Port.Wallet;

public sealed record WalletBalance(decimal Confirmed, decimal Pending, int UtxoCount, string Detail);

public sealed record SendPreview(string ToAddress, decimal AmountBtc, decimal FeeBtc, decimal TotalBtc, string RawHex);

public sealed record SendResult(bool Ok, string TxId, string Detail);

/// <summary>
/// The wallet, backed by the user's own node over Tor.
/// <para>
/// What is genuine Wasabi: key generation, derivation and the encrypted key file all come from
/// <see cref="KeyManager"/>. What is this port: the chain view, because a phone cannot host a
/// Bitcoin node, and because Wasabi's usual filter source is a coordinator server rather than
/// the node. So the node is asked to watch our descriptors and report UTXOs; spending is built
/// and signed locally with keys derived through <c>KeyManager.GetMasterExtKey</c>.
/// </para>
/// </summary>
public sealed class WalletService : IDisposable
{
	private readonly KeyManager _keyManager;
	private readonly Network _network;
	private readonly NodeRpcClient _node;
	private readonly string _nodeWalletName;

	private WalletService(KeyManager keyManager, Network network, NodeRpcClient node, string nodeWalletName)
	{
		_keyManager = keyManager;
		_network = network;
		_node = node;
		_nodeWalletName = nodeWalletName;
	}

	public KeyManager KeyManager => _keyManager;

	public Network Network => _network;

	public string Fingerprint => _keyManager.MasterFingerprint?.ToString() ?? "(none)";

	public string WalletName => string.IsNullOrWhiteSpace(_keyManager.FilePath)
		? "wallet"
		: System.IO.Path.GetFileNameWithoutExtension(_keyManager.FilePath);

	/// <summary>Creates a wallet file (encrypted with the password) and the node-side watcher.</summary>
	public static async Task<WalletService> CreateAsync(
		string keyFilePath,
		string password,
		Network network,
		NodeEndpoint endpoint,
		TorGate gate,
		Uri socksProxyUri,
		string nodeWalletName = "wasabi-mobile",
		CancellationToken cancellationToken = default)
	{
		KeyManager keyManager = KeyManager.CreateNew(out _, password, network, keyFilePath);
		keyManager.ToFile();

		return await LoadAsync(keyFilePath, password, network, endpoint, gate, socksProxyUri, nodeWalletName, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <summary>Loads an existing wallet file. The password decrypts, never stores, the seed.</summary>
	public static async Task<WalletService> LoadAsync(
		string keyFilePath,
		string password,
		Network network,
		NodeEndpoint endpoint,
		TorGate gate,
		Uri socksProxyUri,
		string nodeWalletName = "wasabi-mobile",
		CancellationToken cancellationToken = default)
	{
		KeyManager keyManager = KeyManager.FromFile(keyFilePath);

		// Fails fast with SecurityException on a wrong password, before any node call happens.
		_ = keyManager.GetMasterExtKey(password);

		var node = new NodeRpcClient(endpoint, network, gate, socksProxyUri, nodeWalletName);
		var service = new WalletService(keyManager, network, node, nodeWalletName);
		await service.EnsureNodeWatcherAsync(cancellationToken).ConfigureAwait(false);
		return service;
	}

	/// <summary>
	/// Makes the node watch this wallet's descriptors. The descriptors are watch-only, so the node
	/// can compute our balance without ever holding a spending key.
	/// </summary>
	public async Task EnsureNodeWatcherAsync(CancellationToken cancellationToken = default)
	{
		if (!await _node.WalletExistsAsync(_nodeWalletName, cancellationToken).ConfigureAwait(false))
		{
			await _node.CreateWatchOnlyWalletAsync(_nodeWalletName, cancellationToken).ConfigureAwait(false);
		}

		string fingerprint = Fingerprint;
		string accountPath = NormalizePath(_keyManager.SegwitAccountKeyPath);
		string accountXpub = _keyManager.SegwitExtPubKey.GetWif(_network).ToString();

		string external = $"wpkh([{fingerprint}/{accountPath}]{accountXpub}/0/*)";
		string internalChain = $"wpkh([{fingerprint}/{accountPath}]{accountXpub}/1/*)";

		await _node.ImportDescriptorAsync(external, internalDescriptor: false, "wasabi-mobile", 1000).ConfigureAwait(false);
		await _node.ImportDescriptorAsync(internalChain, internalDescriptor: true, "wasabi-mobile", 1000).ConfigureAwait(false);
	}

	private static string NormalizePath(KeyPath path) => path.ToString().Replace('\'', 'h');

	/// <summary>Fresh receive address, persisted in the encrypted key file.</summary>
	public string GetReceiveAddress()
	{
		HdPubKey key = _keyManager.GetNextReceiveKey(new LabelsArray("android-receive"), ScriptPubKeyType.Segwit);
		_keyManager.ToFile();
		return key.GetP2wpkhAddress(_network).ToString();
	}

	/// <summary>Internal (change) address. Derived on chain 1 of the same account.</summary>
	public string GetChangeAddress()
	{
		ExtPubKey changeChain = _keyManager.SegwitExtPubKey.Derive(1u);
		int index = 0;
		_keyManager.ToFile();
		return changeChain.Derive((uint)index).GetPublicKey().GetAddress(ScriptPubKeyType.Segwit, _network).ToString();
	}

	public async Task<WalletBalance> GetBalanceAsync(CancellationToken cancellationToken = default)
	{
		List<NodeUtxo> utxos = await _node.ListUnspentAsync(cancellationToken).ConfigureAwait(false);

		decimal confirmed = utxos.Where(u => u.Confirmations > 0).Sum(u => u.Amount);
		decimal pending = utxos.Where(u => u.Confirmations == 0).Sum(u => u.Amount);

		string detail = string.Format(
			CultureInfo.InvariantCulture,
			"{utxos.Count} UTXO(s) as reported by the node: {confirmed} BTC confirmed, {pending} BTC unconfirmed",
			utxos.Count,
			confirmed,
			pending);

		return new WalletBalance(confirmed, pending, utxos.Count, detail);
	}

	/// <summary>
	/// Builds and signs a spend locally. Nothing leaves the device until the caller broadcasts.
	/// </summary>
	public async Task<(SendPreview? Preview, string? Error)> PrepareSendAsync(
		string password,
		string destination,
		decimal amountBtc,
		int feeTargetBlocks = 6,
		CancellationToken cancellationToken = default)
	{
		BitcoinAddress toAddress;
		try
		{
			toAddress = BitcoinAddress.Create(destination.Trim(), _network);
		}
		catch (Exception)
		{
			return (null, $"'{destination}' is not a valid address on {_network}.");
		}

		if (toAddress.Network != _network)
		{
			return (null, $"That address belongs to {toAddress.Network}, but this wallet is on {_network}.");
		}

		List<NodeUtxo> utxos = (await _node.ListUnspentAsync(cancellationToken).ConfigureAwait(false))
			.Where(u => u.Confirmations > 0)
			.ToList();

		if (utxos.Count == 0)
		{
			return (null, "No confirmed coins. Receive some first — the node sees none at these descriptors.");
		}

		decimal available = utxos.Sum(u => u.Amount);
		if (amountBtc <= 0 || amountBtc >= available)
		{
			return (null, $"Amount must be between 0 and {available.ToString(CultureInfo.InvariantCulture)} BTC (everything is in fees otherwise).");
		}

		NodeFeeEstimate estimate = await _node.EstimateFeeAsync(feeTargetBlocks, cancellationToken).ConfigureAwait(false);
		var feeRate = new FeeRate(Money.Coins(estimate.BtcPerKvb), 1000);

		Money amount = Money.Coins(amountBtc);

		var builder = _network.CreateTransactionBuilder();
		foreach (NodeUtxo utxo in utxos)
		{
			builder.AddCoins(new Coin(utxo.OutPoint, utxo.TxOut));
		}

		// Genuine Wasabi signing material: KeyManager derives the private keys for exactly the
		// scripts being spent, using the password the user typed.
		Script[] scripts = utxos.Select(u => Script.FromHex(u.ScriptPubKeyHex)).ToArray();
		builder.AddKeys(_keyManager.GetSecrets(password, scripts).ToArray());

		builder.Send(toAddress, amount);
		builder.SetChange(BitcoinAddress.Create(GetChangeAddress(), _network));
		builder.SendEstimatedFees(feeRate);

		Transaction transaction = builder.BuildTransaction(sign: true);

		TransactionPolicyError[] errors = builder.Check(transaction);
		if (errors.Length > 0)
		{
			return (null, $"Transaction failed policy checks: {string.Join("; ", errors.Select(e => e.ToString()))}");
		}

		decimal fee = transaction.GetFee(utxos.Select(u => u.TxOut).ToArray()).ToDecimal(MoneyUnit.BTC);
		decimal total = amountBtc + fee;

		var preview = new SendPreview(
			toAddress.ToString(),
			amountBtc,
			fee,
			total,
			transaction.ToHex());

		return (preview, null);
	}

	/// <summary>Broadcasts a prepared transaction through the node (and only through Tor).</summary>
	public async Task<SendResult> BroadcastAsync(SendPreview preview, CancellationToken cancellationToken = default)
	{
		var transaction = Transaction.Parse(preview.RawHex, _network);

		string policy = await _node.TestMempoolAcceptAsync(transaction, cancellationToken).ConfigureAwait(false);
		if (!policy.StartsWith("accepted", StringComparison.Ordinal))
		{
			return new SendResult(false, "", policy);
		}

		string txid = await _node.SendRawTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
		return new SendResult(true, txid, $"broadcast by the node over Tor: {txid}");
	}

	public void Dispose() => _node.Dispose();
}
