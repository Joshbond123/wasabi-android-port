using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Wasabi.Port.Policy;

/// <summary>
/// Explicit SOCKS5 client used for every attempt to leave the device.
/// <para>
/// Why this exists instead of upstream's <c>WebProxy("socks5://…")</c>: on the Android/CoreCLR
/// runtime that configuration was observed speaking <c>CONNECT host:port HTTP/1.1</c> to the
/// Tor SOCKS port (tor logs it as "Socks version 67", i.e. ASCII 'C'), so no traffic could ever
/// pass. Implementing the handshake directly also makes the two properties that matter
/// provable:
/// </para>
/// <list type="bullet">
///   <item>Destination hostnames are sent to the proxy as domains (ATYP=0x03), so <b>DNS
///         resolution happens inside Tor</b> and never through the device resolver.</item>
///   <item>There is no code path that opens a TCP connection to a destination other than the
///         local SOCKS endpoint — <see cref="SocketsHttpHandler.ConnectCallback"/> is the only
///         connect primitive, and it always tunnels.</item>
/// </list>
/// </summary>
public static class Socks5Transport
{
	/// <summary>No-auth greeting: version 5, one method, "no authentication required".</summary>
	public static readonly byte[] Greeting = [0x05, 0x01, 0x00];

	/// <summary>
	/// Opens a TCP tunnel to <paramref name="destinationHost"/>:<paramref name="destinationPort"/>
	/// through the SOCKS5 proxy at <paramref name="proxyUri"/>.
	/// </summary>
	public static async Task<Socket> ConnectAsync(Uri proxyUri, string destinationHost, int destinationPort, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(proxyUri);
		ArgumentException.ThrowIfNullOrWhiteSpace(destinationHost);

		if (proxyUri.Scheme != "socks5")
		{
			throw new ArgumentException("The proxy URI must use the socks5 scheme.", nameof(proxyUri));
		}

		var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
		try
		{
			await socket.ConnectAsync(proxyUri.Host, proxyUri.Port, cancellationToken).ConfigureAwait(false);

			using var stream = new NetworkStream(socket, ownsSocket: false);

			// 1. Method negotiation.
			await stream.WriteAsync(Greeting, cancellationToken).ConfigureAwait(false);
			byte[] methodReply = new byte[2];
			await stream.ReadExactlyAsync(methodReply, cancellationToken).ConfigureAwait(false);
			if (methodReply[0] != 0x05 || methodReply[1] != 0x00)
			{
				throw new IOException($"SOCKS5 method negotiation failed (version {methodReply[0]}, method {methodReply[1]}).");
			}

			// 2. CONNECT request with a domain-name destination (remote DNS).
			byte[] request = BuildConnectRequest(destinationHost, destinationPort, out bool isIpLiteral);
			await stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);

			// 3. Reply: version, status, reserved, address type, address, port.
			byte[] reply = new byte[4];
			await stream.ReadExactlyAsync(reply, cancellationToken).ConfigureAwait(false);
			if (reply[0] != 0x05)
			{
				throw new IOException($"SOCKS5 reply had unexpected version {reply[0]}.");
			}

			if (reply[1] != 0x00)
			{
				throw new IOException($"SOCKS5 CONNECT rejected with status 0x{reply[1]:X2}.");
			}

			int addressBytes = reply[3] switch
			{
				0x01 => 4,
				0x04 => 16,
				0x03 => await ReadSingleByteAsync(stream, cancellationToken).ConfigureAwait(false),
				_ => throw new IOException($"SOCKS5 reply had unknown address type {reply[3]}."),
			};

			byte[] discard = new byte[addressBytes + 2];
			await stream.ReadExactlyAsync(discard, cancellationToken).ConfigureAwait(false);

			_ = isIpLiteral;
			return socket;
		}
		catch
		{
			socket.Dispose();
			throw;
		}
	}

	/// <summary>
	/// Builds the SOCKS5 CONNECT request. Hostnames go as ATYP=0x03 so the proxy resolves them.
	/// </summary>
	public static byte[] BuildConnectRequest(string host, int port, out bool isIpLiteral)
	{
		var request = new List<byte> { 0x05, 0x01, 0x00 };
		isIpLiteral = false;

		if (IPAddress.TryParse(host, out IPAddress? ip))
		{
			isIpLiteral = true;
			if (ip.AddressFamily == AddressFamily.InterNetwork)
			{
				request.Add(0x01);
				request.AddRange(ip.GetAddressBytes());
			}
			else
			{
				request.Add(0x04);
				request.AddRange(ip.GetAddressBytes());
			}
		}
		else
		{
			byte[] hostBytes = Encoding.ASCII.GetBytes(host);
			if (hostBytes.Length is 0 or > 255)
			{
				throw new ArgumentException("Hostname length must be 1-255 bytes for SOCKS5.", nameof(host));
			}

			request.Add(0x03);
			request.Add((byte)hostBytes.Length);
			request.AddRange(hostBytes);
		}

		request.Add((byte)(port >> 8));
		request.Add((byte)(port & 0xFF));
		return request.ToArray();
	}

	private static async Task<int> ReadSingleByteAsync(NetworkStream stream, CancellationToken cancellationToken)
	{
		byte[] one = new byte[1];
		await stream.ReadExactlyAsync(one, cancellationToken).ConfigureAwait(false);
		return one[0];
	}
}

/// <summary>
/// Tor-only HTTP transport. Combines the <see cref="TorGate"/> (may we talk?) with an explicit
/// SOCKS5 tunnel (how do we talk?). Both conditions are enforced per request, so a lost Tor
/// circuit blocks new connections instead of silently going direct.
/// </summary>
public sealed class Socks5HttpClientFactory : IHttpClientFactory
{
	private readonly TorGate _gate;
	private readonly Uri _proxyUri;

	public Socks5HttpClientFactory(TorGate gate, Uri proxyUri)
	{
		_gate = gate ?? throw new ArgumentNullException(nameof(gate));
		if (proxyUri is null || proxyUri.Scheme != "socks5")
		{
			throw new ArgumentException("The proxy URI must use the socks5 scheme.", nameof(proxyUri));
		}

		_proxyUri = proxyUri;
	}

	public Uri ProxyUri => _proxyUri;

	public HttpClient CreateClient(string name)
	{
		_gate.EnsureTrafficAllowed();

		var handler = new SocketsHttpHandler
		{
			// No proxy configuration object at all: the only way out is ConnectCallback below.
			UseProxy = false,
			UseCookies = false,
			AllowAutoRedirect = true,
			AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
			PooledConnectionIdleTimeout = TimeSpan.FromSeconds(40),
			ConnectCallback = async (context, cancellationToken) =>
			{
				_gate.EnsureTrafficAllowed();
				string host = context.DnsEndPoint.Host;
				int port = context.DnsEndPoint.Port;
				Socket socket = await Socks5Transport.ConnectAsync(_proxyUri, host, port, cancellationToken).ConfigureAwait(false);
				return new NetworkStream(socket, ownsSocket: true);
			},
		};

		return new HttpClient(new GateHandler(_gate) { InnerHandler = handler }, disposeHandler: true);
	}

	private sealed class GateHandler(TorGate gate) : DelegatingHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			gate.EnsureTrafficAllowed();
			return base.SendAsync(request, cancellationToken);
		}
	}

	/// <summary>Android replacement for <c>Global.BuildHttpClientFactory()</c>, fail-closed.</summary>
	public static Socks5HttpClientFactory Create(WalletWasabi.Models.TorMode torMode, Uri socksProxyUri, TorGate gate)
	{
		if (torMode == WalletWasabi.Models.TorMode.Disabled)
		{
			throw new ClearnetBlockedException(
				"TorMode.Disabled is not supported in the Android build: the application never uses clearnet.");
		}

		if (torMode != WalletWasabi.Models.TorMode.Enabled)
		{
			throw new ClearnetBlockedException(
				$"TorMode.{torMode} is not supported in the Android build: the app must own and supervise its own Tor instance.");
		}

		return new Socks5HttpClientFactory(gate, socksProxyUri);
	}
}
