using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using NBitcoin.RPC;
using WalletWasabi.BitcoinRpc;
using WalletWasabi.Models;

namespace Wasabi.Port.Policy;

/// <summary>
/// Where the user's own Bitcoin Core node lives. Everything is reached through Tor, so a
/// clearnet hostname here is fine: the exit node is what talks to it, never the phone.
/// </summary>
public sealed record NodeEndpoint
{
	public required string Host { get; init; }
	public required int Port { get; init; }

	/// <summary>
	/// Bitcoin Core credential, either <c>user:password</c> or the contents of a cookie file
	/// (<c>__cookie__:hexsecret</c>). Never written to logs.
	/// </summary>
	public string? Credential { get; init; }

	public bool UseHttps { get; init; }

	public Uri ToUri() => new($"{(UseHttps ? "https" : "http")}://{Host}:{Port}/");

	/// <summary>Redacted form, safe for logs, the UI, and screenshots.</summary>
	public string Describe() => $"{(UseHttps ? "https" : "http")}://{Host}:{Port}/ (credentials redacted)";
}

/// <summary>What the node answered, straight from <c>getblockchaininfo</c>.</summary>
public sealed record NodeProbeResult(
	bool Ok,
	string Chain,
	long Blocks,
	long Headers,
	double VerificationProgress,
	bool InitialBlockDownload,
	string Detail);

/// <summary>
/// Builds the genuine NBitcoin <see cref="RPCClient"/> used by Wasabi's own
/// <see cref="RpcClientBase"/>, with one difference from upstream that matters on a phone:
/// <para>
/// Upstream (<c>WalletWasabi.Client/Global.cs:329-333</c>) only swaps in a Tor transport when
/// the RPC host ends in <c>.onion</c>:
/// </para>
/// <code>
/// // Use Tor only if the address ends with .onion. Especially, do not use Tor for loopback.
/// if (bitcoinRpcUri.DnsSafeHost.EndsWith(".onion", ...)) { internalRpcClient.HttpClient = ...; }
/// </code>
/// <para>
/// For a clearnet RPC host that leaves NBitcoin's default handler in place, i.e. the wallet
/// talks to the node over the user's real address. Here the guarded SOCKS5 client is assigned
/// <b>unconditionally</b>, and there is no code path that leaves the default handler attached.
/// </para>
/// </summary>
public static class TorRpcClientFactory
{
	/// <summary>
	/// Creates a Wasabi <see cref="RpcClientBase"/>. Throws
	/// <see cref="ClearnetBlockedException"/> rather than degrade if the endpoint or the gate
	/// makes a Tor-only call impossible.
	/// </summary>
	public static RpcClientBase Create(
		NodeEndpoint endpoint,
		Network network,
		TorGate gate,
		Uri socksProxyUri)
	{
		ArgumentNullException.ThrowIfNull(endpoint);
		ArgumentNullException.ThrowIfNull(gate);

		Uri rpcUri = endpoint.ToUri();
		RpcTransportDecision decision = BitcoinRpcTransportPolicy.Decide(rpcUri, out string reason);
		if (decision == RpcTransportDecision.Rejected)
		{
			throw new ClearnetBlockedException($"Bitcoin RPC endpoint rejected: {reason}");
		}

		if (string.IsNullOrWhiteSpace(endpoint.Credential) ||
			!RPCCredentialString.TryParse(endpoint.Credential, out RPCCredentialString? credentials) ||
			credentials is null)
		{
			throw new ArgumentException(
				"A Bitcoin Core RPC credential is required (user:password or the cookie value).", nameof(endpoint));
		}

		// The gate is consulted here as well, so a call made while Tor is down fails before any
		// socket is created.
		gate.EnsureTrafficAllowed();

		var rpcClient = new RPCClient(credentials, rpcUri, network);

		// Unconditional: never NBitcoin's default (direct) handler, regardless of host.
		rpcClient.HttpClient = Socks5HttpClientFactory
			.Create(TorMode.Enabled, socksProxyUri, gate)
			.CreateClient("bitcoin-rpc");

		// Tor circuits can take a while; the default 100 s makes a dead node feel like a hang.
		rpcClient.HttpClient.Timeout = TimeSpan.FromSeconds(45);

		return new RpcClientBase(rpcClient);
	}

	/// <summary>
	/// Same client, but returned as the raw NBitcoin <see cref="RPCClient"/> so components that
	/// need arbitrary RPC calls (the wallet's script discovery, broadcasting) share one transport.
	/// </summary>
	public static RPCClient CreateRaw(NodeEndpoint endpoint, Network network, TorGate gate, Uri socksProxyUri)
	{
		ArgumentNullException.ThrowIfNull(endpoint);
		ArgumentNullException.ThrowIfNull(gate);

		RpcTransportDecision decision = BitcoinRpcTransportPolicy.Decide(endpoint.ToUri(), out string reason);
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

		var rpcClient = new RPCClient(credentials, endpoint.ToUri(), network)
		{
			HttpClient = Socks5HttpClientFactory
				.Create(TorMode.Enabled, socksProxyUri, gate)
				.CreateClient("bitcoin-rpc"),
		};

		rpcClient.HttpClient.Timeout = TimeSpan.FromSeconds(45);
		return rpcClient;
	}

	/// <summary>
	/// Asks the node for <c>getblockchaininfo</c> and reports what it actually said. Used by the
	/// "test node" action and by the privacy diagnostics screen, so both show real data or an
	/// honest error.
	/// </summary>
	public static async Task<NodeProbeResult> ProbeAsync(
		RpcClientBase client,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(client);

		try
		{
			BlockchainInfo info = await client.GetBlockchainInfoAsync(cancellationToken).ConfigureAwait(false);

			// BlockchainInfo.Chain is the node's own Network, deserialized from getblockchaininfo.
			string chain = info.Chain?.ChainName.ToString() ?? "unknown";
			long blocks = (long)info.Blocks;
			long headers = (long)info.Headers;
			double progress = info.VerificationProgress;
			bool ibd = info.InitialBlockDownload;

			string detail = string.Format(
				CultureInfo.InvariantCulture,
				"node reachable over Tor — chain {0}, height {1}/{2}, verification {3:P1}{4}",
				chain,
				blocks,
				headers,
				progress,
				ibd ? " (still in initial block download)" : "");

			return new NodeProbeResult(true, chain, blocks, headers, progress, ibd, detail);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			// The caller asked us to stop: propagate.
			throw;
		}
		catch (TaskCanceledException ex)
		{
			// HttpClient.Timeout elapsed. Over Tor this happens when a circuit or the onion
			// service is not ready yet, so it must be a retryable result, not an exception.
			return new NodeProbeResult(
				Ok: false,
				Chain: "unreachable",
				Blocks: -1,
				Headers: -1,
				VerificationProgress: 0,
				InitialBlockDownload: false,
				Detail: $"timed out talking to the node over Tor ({ex.Message})");
		}
		catch (Exception ex) when (ex is not ClearnetBlockedException)
		{
			// Surface the real reason (SOCKS failure, 401, malformed reply) instead of a friendly lie.
			return new NodeProbeResult(
				Ok: false,
				Chain: "unreachable",
				Blocks: -1,
				Headers: -1,
				VerificationProgress: 0,
				InitialBlockDownload: false,
				Detail: $"{ex.GetType().Name}: {ex.Message}");
		}
	}
}
