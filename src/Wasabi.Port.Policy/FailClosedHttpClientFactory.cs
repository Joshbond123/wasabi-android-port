using System;
using System.Net;
using System.Net.Http;
using WalletWasabi.Models;
using WalletWasabi.WebClients.Wasabi;

namespace Wasabi.Port.Policy;

/// <summary>
/// Subclass of the genuine upstream <see cref="OnionHttpClientFactory"/> that exposes the
/// handler for verification. The SOCKS5 wiring (proxy URI, per-identity credentials,
/// handler lifetimes, alice/bob/satoshi isolation) is 100% upstream code — this class only
/// adds an inspection seam for the privacy-diagnostics screen and the test harness.
/// </summary>
public sealed class InspectableOnionHttpClientFactory : OnionHttpClientFactory
{
	public InspectableOnionHttpClientFactory(Uri proxyUri) : base(proxyUri)
	{
	}

	/// <summary>Creates the upstream SOCKS5-proxied handler for a given identity name.</summary>
	public HttpClientHandler CreateProxiedHandler(string identity) => CreateHttpClientHandler(identity);
}

/// <summary>
/// Mobile replacement for the factory that <c>WalletWasabi.Client/Global.cs</c> installs as
/// <c>ExternalSourcesHttpClientFactory</c>. That single factory feeds <b>every</b> external
/// request in Wasabi: Bitcoin Core RPC, fee providers, exchange rates, CPFP, block explorer
/// broadcast, Tor network status and update checks.
/// <para>
/// Upstream builds one of two factories:
/// <code>
/// Config.UseTor != TorMode.Disabled
///     ? new OnionHttpClientFactory(TorSettings.SocksEndpoint.ToUri("socks5"), config)
///     : new HttpClientFactory(config);   // &lt;-- direct clearnet handler
/// </code>
/// The second branch is a clearnet escape hatch. On Android it is removed entirely
/// (see <see cref="Create"/>) and additionally guarded per request by <see cref="TorGate"/>,
/// so a lost Tor circuit cannot silently degrade into direct connections.
/// </para>
/// </summary>
public sealed class FailClosedHttpClientFactory : IHttpClientFactory
{
	private readonly TorGate _gate;
	private readonly OnionHttpClientFactory _inner;

	public FailClosedHttpClientFactory(TorGate gate, Uri socksProxyUri)
	{
		_gate = gate ?? throw new ArgumentNullException(nameof(gate));
		if (socksProxyUri is null || socksProxyUri.Scheme != "socks5")
		{
			throw new ArgumentException("The proxy URI must be a socks5:// endpoint.", nameof(socksProxyUri));
		}

		SocksProxyUri = socksProxyUri;
		_inner = new OnionHttpClientFactory(socksProxyUri);
	}

	public Uri SocksProxyUri { get; }

	/// <summary>
	/// Creates a proxied client, or throws if Tor is not connected. Called for every
	/// request-issuing component, so a mid-session Tor failure blocks new traffic.
	/// </summary>
	public HttpClient CreateClient(string name)
	{
		_gate.EnsureTrafficAllowed();
		return _inner.CreateClient(name);
	}

	/// <summary>
	/// Android replacement for <c>Global.BuildHttpClientFactory()</c>.
	/// Refuses to construct a direct (unproxied) handler under any Tor mode.
	/// </summary>
	/// <param name="torMode">Value of <c>Config.UseTor</c>.</param>
	/// <param name="socksProxyUri">The local Tor SOCKS5 endpoint, e.g. <c>socks5://127.0.0.1:37150</c>.</param>
	/// <param name="gate">The application Tor gate.</param>
	public static FailClosedHttpClientFactory Create(TorMode torMode, Uri socksProxyUri, TorGate gate)
	{
		// TorMode.Disabled means "use clearnet instead" upstream. On Android the product
		// requirement is zero-clearnet, so this is a programming error, not a fallback.
		if (torMode == TorMode.Disabled)
		{
			throw new ClearnetBlockedException(
				"TorMode.Disabled is not supported in the Android build: the application never uses clearnet. " +
				"Refusing to construct a direct HTTP transport.");
		}

		// EnabledOnlyRunning assumes an externally managed Tor (Whonix/Tails). On Android
		// the app owns its Tor instance, so only TorMode.Enabled is valid.
		if (torMode != TorMode.Enabled)
		{
			throw new ClearnetBlockedException(
				$"TorMode.{torMode} is not supported in the Android build: the app must own and supervise its own Tor instance.");
		}

		return new FailClosedHttpClientFactory(gate, socksProxyUri);
	}
}
