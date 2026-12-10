using System;
using System.Net;
using System.Net.Sockets;

namespace Wasabi.Port.Policy;

public enum RpcTransportDecision
{
	/// <summary>.onion endpoint: upstream already routes it through the SOCKS5 proxy.</summary>
	AllowedViaTor,

	/// <summary>
	/// Clearnet host or IP literal. Upstream would connect DIRECTLY (leak). The mobile build
	/// must force this client through the guarded SOCKS5 factory instead.
	/// </summary>
	MustForceViaTor,

	/// <summary>Rejected outright: loopback/onion-service-hostname-less local node is not a mobile deployment.</summary>
	Rejected,
}

/// <summary>
/// Transport policy for the Bitcoin Core RPC client.
/// <para>
/// This closes a real upstream clearnet leak. In <c>WalletWasabi.Client/Global.cs</c> the RPC
/// client is only switched onto the Tor transport when the endpoint host ends in <c>.onion</c>:
/// </para>
/// <code>
/// // Use Tor only if the address ends with .onion. Especially, do not use Tor for loopback.
/// if (bitcoinRpcUri.DnsSafeHost.EndsWith(".onion", StringComparison.OrdinalIgnoreCase))
/// {
///     internalRpcClient.HttpClient = ExternalSourcesHttpClientFactory.CreateClient("long-live-rpc-connection");
/// }
/// </code>
/// <para>
/// For a clearnet RPC host or an IP literal, <c>internalRpcClient.HttpClient</c> stays at
/// NBitcoin's default handler and the wallet talks to the node over the user's real IP address.
/// On Android every RPC endpoint must be forced onto the Tor transport.
/// </para>
/// </summary>
public static class BitcoinRpcTransportPolicy
{
	public static RpcTransportDecision Decide(Uri rpcUri, out string reason)
	{
		ArgumentNullException.ThrowIfNull(rpcUri);

		if (rpcUri.Scheme is not ("http" or "https"))
		{
			reason = $"Unsupported RPC scheme '{rpcUri.Scheme}'. Only http/https over Tor are allowed.";
			return RpcTransportDecision.Rejected;
		}

		string host = rpcUri.DnsSafeHost;

		if (host.EndsWith(".onion", StringComparison.OrdinalIgnoreCase))
		{
			reason = "Onion RPC endpoint: proxied through Tor SOCKS5 (same as upstream).";
			return RpcTransportDecision.AllowedViaTor;
		}

		if (IsLoopback(host))
		{
			reason =
				"Loopback RPC endpoint rejected: it would imply an on-device Bitcoin Core instance, " +
				"which does not exist on Android, and it cannot be reached through Tor.";
			return RpcTransportDecision.Rejected;
		}

		reason =
			"Clearnet RPC endpoint: upstream leaves NBitcoin's default handler in place for non-.onion hosts, " +
			"which connects directly and exposes the user's IP. The mobile build must assign the guarded " +
			"SOCKS5 HttpClient unconditionally.";
		return RpcTransportDecision.MustForceViaTor;
	}

	/// <summary>
	/// True when upstream would leave this endpoint on a direct (non-Tor) handler.
	/// Used by the privacy diagnostics screen to flag leaks.
	/// </summary>
	public static bool IsDirectClearnetUnderUpstreamLogic(Uri rpcUri)
		=> !rpcUri.DnsSafeHost.EndsWith(".onion", StringComparison.OrdinalIgnoreCase) && !IsLoopback(rpcUri.DnsSafeHost);

	private static bool IsLoopback(string host)
	{
		if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		return IPAddress.TryParse(host, out IPAddress? ip) && IPAddress.IsLoopback(ip);
	}
}
