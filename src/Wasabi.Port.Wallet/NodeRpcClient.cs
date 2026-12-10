using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using NBitcoin.RPC;
using Newtonsoft.Json.Linq;
using Wasabi.Port.Policy;

namespace Wasabi.Port.Wallet;

/// <summary>A UTXO as the node reports it, already checked against our own keys.</summary>
public sealed record NodeUtxo(
	string TxId,
	uint Vout,
	decimal Amount,
	int Confirmations,
	string ScriptPubKeyHex,
	string Address)
{
	public OutPoint OutPoint => new(uint256.Parse(TxId), Vout);

	public TxOut TxOut => new(Money.Coins(Amount), Script.FromHex(ScriptPubKeyHex));
}

public sealed record NodeFeeEstimate(int TargetBlocks, decimal BtcPerKvb, string Detail);

/// <summary>
/// The wallet's only link to the chain: the user's own Bitcoin Core node, over Tor.
/// <para>
/// Design decision (<c>docs/06</c> §1): the node is used as a <b>watch-only</b> backend. The app
/// imports ranged descriptors derived from the genuine Wasabi <c>KeyManager</c> into a dedicated
/// node wallet, then reads UTXOs and fee estimates from it. The node never receives a private key,
/// and the app never trusts a third-party server. Spending is signed on the device.
/// </para>
/// </summary>
public sealed class NodeRpcClient : IDisposable
{
	private readonly RPCClient _rpc;

	public NodeRpcClient(NodeEndpoint endpoint, Network network, TorGate gate, Uri socksProxyUri, string? nodeWalletName = null)
	{
		ArgumentNullException.ThrowIfNull(endpoint);
		ArgumentNullException.ThrowIfNull(gate);

		Network = network;

		// /wallet/<name> selects the node-side wallet (Bitcoin Core path-based selection).
		Uri baseUri = endpoint.ToUri();
		Uri rpcUri = string.IsNullOrWhiteSpace(nodeWalletName)
			? baseUri
			: new Uri(baseUri, $"wallet/{Uri.EscapeDataString(nodeWalletName)}");

		RpcTransportDecision decision = BitcoinRpcTransportPolicy.Decide(rpcUri, out string reason);
		if (decision == RpcTransportDecision.Rejected)
		{
			throw new ClearnetBlockedException($"Bitcoin RPC endpoint rejected: {reason}");
		}

		if (string.IsNullOrWhiteSpace(endpoint.Credential) ||
			!RPCCredentialString.TryParse(endpoint.Credential, out RPCCredentialString? credentials) ||
			credentials is null)
		{
			throw new ArgumentException("A Bitcoin Core RPC credential is required.", nameof(endpoint));
		}

		gate.EnsureTrafficAllowed();

		_rpc = new RPCClient(credentials, rpcUri, network)
		{
			HttpClient = Socks5HttpClientFactory
				.Create(WalletWasabi.Models.TorMode.Enabled, socksProxyUri, gate)
				.CreateClient("bitcoin-rpc-node"),
		};

		_rpc.HttpClient.Timeout = TimeSpan.FromSeconds(45);
	}

	public Network Network { get; }

	/// <summary>Raw JSON-RPC call. Throws <see cref="RPCException"/> for node-side errors.</summary>
	public async Task<JToken> CallAsync(string method, params object[] parameters)
	{
		RPCResponse response = await _rpc.SendCommandAsync(method, parameters).ConfigureAwait(false);
		return response.Result;
	}

	public async Task<long> GetBlockCountAsync(CancellationToken cancellationToken = default)
		=> (long)await CallAsync("getblockcount").ConfigureAwait(false);

	public async Task<bool> WalletExistsAsync(string walletName, CancellationToken cancellationToken = default)
	{
		JToken list = await CallAsync("listwallets").ConfigureAwait(false);
		return list.Any(w => string.Equals(w.ToString(), walletName, StringComparison.Ordinal));
	}

	public async Task CreateWatchOnlyWalletAsync(string walletName, CancellationToken cancellationToken = default)
	{
		try
		{
			// Positional arguments: createwallet <name> <disable_private_keys> <blank> <passphrase>
			// <avoid_reuse> <descriptors>. Named-parameter objects are not accepted here (Core
			// treats a single object parameter as wallet_name and rejects the call).
			await CallAsync("createwallet", walletName, true, true, "", false, true).ConfigureAwait(false);
		}
		catch (RPCException ex) when (ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
		{
			// Fine: reuse it.
		}
	}

	/// <summary>
	/// Adds a checksum to a descriptor via <c>getdescriptorinfo</c>. Bitcoin Core rejects
	/// ranged imports whose descriptor has no checksum.
	/// </summary>
	public async Task<string> GetDescriptorWithChecksumAsync(string descriptor)
	{
		JToken info = await CallAsync("getdescriptorinfo", descriptor).ConfigureAwait(false);
		return info["descriptor"]?.ToString() ?? descriptor;
	}

	public async Task ImportDescriptorAsync(string descriptor, bool internalDescriptor, string label, int range = 1000)
	{
		string withChecksum = await GetDescriptorWithChecksumAsync(descriptor).ConfigureAwait(false);

		// Bitcoin Core refuses a label together with a range ("Ranged descriptors should not have
		// a label"), so the label is only carried for descriptive purposes elsewhere.
		_ = label;

		var request = new JObject
		{
			["desc"] = withChecksum,
			["active"] = true,
			["timestamp"] = "now",
			["internal"] = internalDescriptor,
			["range"] = new JArray(0, range),
		};

		JToken result = await CallAsync("importdescriptors", new JArray(request)).ConfigureAwait(false);
		JToken? first = result.FirstOrDefault();
		if (first?["success"]?.Value<bool>() == false)
		{
			throw new InvalidOperationException(
				$"importdescriptors failed: {first["error"]?["message"]?.ToString() ?? first.ToString()}");
		}
	}

	public async Task<List<NodeUtxo>> ListUnspentAsync(CancellationToken cancellationToken = default)
	{
		JToken result = await CallAsync("listunspent", 0, 9_999_999).ConfigureAwait(false);

		var utxos = new List<NodeUtxo>();
		foreach (JToken item in result)
		{
			utxos.Add(
				new NodeUtxo(
					TxId: item["txid"]!.ToString(),
					Vout: (uint)item["vout"]!.Value<int>(),
					Amount: item["amount"]!.Value<decimal>(),
					Confirmations: item["confirmations"]!.Value<int>(),
					ScriptPubKeyHex: item["scriptPubKey"]!.ToString(),
					Address: item["address"]?.ToString() ?? ""));
		}

		return utxos;
	}

	public async Task<decimal> GetBalanceAsync(CancellationToken cancellationToken = default)
	{
		JToken balances = await CallAsync("getbalances").ConfigureAwait(false);
		JToken? mine = balances["mine"];
		return mine?["trusted"]?.Value<decimal>() ?? 0m;
	}

	public async Task<NodeFeeEstimate> EstimateFeeAsync(int targetBlocks = 6, CancellationToken cancellationToken = default)
	{
		JToken estimate;
		try
		{
			estimate = await CallAsync("estimatesmartfee", targetBlocks).ConfigureAwait(false);
		}
		catch (RPCException)
		{
			return new NodeFeeEstimate(targetBlocks, 0.00001m, "node gave no estimate; using 1 sat/vB");
		}

		JToken? rate = estimate["feerate"];
		if (rate is null || rate.Type == JTokenType.Null)
		{
			// A regtest/signet node with no fee history answers exactly like this. Saying "1 sat/vB"
			// out loud is better than inventing a number.
			return new NodeFeeEstimate(targetBlocks, 0.00001m, "no fee history on this node; using 1 sat/vB");
		}

		decimal btcPerKvb = rate.Value<decimal>();
		return new NodeFeeEstimate(
			targetBlocks,
			btcPerKvb,
			string.Format(CultureInfo.InvariantCulture, "node estimate for {0} blocks: {1} BTC/kvB", targetBlocks, btcPerKvb));
	}

	public async Task<string> SendRawTransactionAsync(Transaction transaction, CancellationToken cancellationToken = default)
	{
		JToken txid = await CallAsync("sendrawtransaction", transaction.ToHex()).ConfigureAwait(false);
		return txid.ToString();
	}

	public async Task<string> TestMempoolAcceptAsync(Transaction transaction, CancellationToken cancellationToken = default)
	{
		JToken result = await CallAsync("testmempoolaccept", new JArray(transaction.ToHex())).ConfigureAwait(false);
		JToken? first = result.FirstOrDefault();
		if (first?["allowed"]?.Value<bool>() == true)
		{
			return "accepted by the node's mempool policy";
		}

		return $"rejected: {first?["reject-reason"]?.ToString() ?? first?.ToString() ?? "unknown reason"}";
	}

	public void Dispose() => _rpc.HttpClient?.Dispose();
}
