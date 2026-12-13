using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Collections.Concurrent;
using WalletWasabi.BitcoinRpc;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WalletWasabi.Models;
using WalletWasabi.Wallets;
using Wasabi.Port.Policy;

namespace Wasabi.Port.Policy.Harness;

/// <summary>
/// Executable verification suite for the fail-closed Tor policy of the Wasabi Android port.
/// Every assertion is run against the genuine upstream engine assembly.
/// </summary>
public static class Program
{
	private static int _passed;
	private static int _failed;
	private static readonly List<string> _failures = new();

    public static async Task<int> Main()
    {
        try
        {
            Console.WriteLine("=== Wasabi Android port — fail-closed policy verification ===");
		Console.WriteLine($"Engine assembly : {typeof(Wallet).Assembly.GetName().Name} v{typeof(Wallet).Assembly.GetName().Version}");
		Console.WriteLine($"Location        : {typeof(Wallet).Assembly.Location}");
		Console.WriteLine($"Runtime         : {Environment.Version} / {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}");
		Console.WriteLine();

		Section("A. Provenance — genuine engine is linked, not a reimplementation");
		Check("engine assembly is 'WalletWasabi'", typeof(Wallet).Assembly.GetName().Name == "WalletWasabi");
		Check("wallet engine type comes from WalletWasabi.Wallets", typeof(Wallet).FullName == "WalletWasabi.Wallets.Wallet");
		Check("WabiSabi protocol package is referenced by the engine",
			AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "WabiSabi")
			|| AssemblyReferences("WabiSabi"));
		Check("NBitcoin (Bitcoin protocol implementation) is referenced",
			AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "NBitcoin")
			|| AssemblyReferences("NBitcoin"));

		Section("B. Fail-closed gate — no traffic before Tor is verified");
		var closedGate = new TorGate(_ => Task.FromResult(true));
		Check("gate starts closed (NotStarted)", closedGate.State == TorGateState.NotStarted);
		Check("traffic blocked while closed", Throws<ClearnetBlockedException>(() => closedGate.EnsureTrafficAllowed()));
		Check("HTTP client creation blocked while closed",
			Throws<ClearnetBlockedException>(() => new FailClosedHttpClientFactory(closedGate, Socks()).CreateClient("alice-1")));

		Section("C. Gate opens only after a successful Tor readiness probe");
		var goodGate = new TorGate(_ => Task.FromResult(true));
		TorGateState opened = await goodGate.TryOpenAsync(CancellationToken.None);
		Check("probe success => Connected", opened == TorGateState.Connected);
		var factory = FailClosedHttpClientFactory.Create(TorMode.Enabled, Socks(), goodGate);
		Check("proxied client can be created once connected", factory.CreateClient("alice-1") is HttpClient);
		Check("traffic allowed once connected", !Throws<ClearnetBlockedException>(() => goodGate.EnsureTrafficAllowed()));

		Section("D. Failed probe keeps the network closed");
		var badGate = new TorGate(_ => Task.FromResult(false));
		TorGateState failed = await badGate.TryOpenAsync(CancellationToken.None);
		Check("probe failure => Unavailable", failed == TorGateState.Unavailable);
		Check("traffic blocked after failed probe", Throws<ClearnetBlockedException>(() => badGate.EnsureTrafficAllowed()));
		var throwingGate = new TorGate(_ => throw new IOException("tor process exited"));
		TorGateState threw = await throwingGate.TryOpenAsync(CancellationToken.None);
		Check("probe exception => Unavailable (no clearnet fallback)", threw == TorGateState.Unavailable);
		Check("no exception escapes as a silent success", Throws<ClearnetBlockedException>(() => throwingGate.EnsureTrafficAllowed()));

		Section("E. Network transitions re-close the gate (Wi-Fi -> mobile data, airplane mode)");
		var transitionGate = new TorGate(_ => Task.FromResult(true));
		await transitionGate.TryOpenAsync(CancellationToken.None);
		Check("connected before transition", transitionGate.State == TorGateState.Connected);
		transitionGate.MarkUnavailable("Android connectivity changed; circuit must be re-established.");
		Check("gate re-closed on transition", transitionGate.State == TorGateState.Unavailable);
		Check("traffic blocked during reconnect", Throws<ClearnetBlockedException>(() => transitionGate.EnsureTrafficAllowed()));
		TorGateState reconnected = await transitionGate.TryOpenAsync(CancellationToken.None);
		Check("reconnects back to Connected", reconnected == TorGateState.Connected);

		Section("F. Tor mode handling — the clearnet branch is removed, not patched");
		Check("TorMode.Disabled is rejected (upstream would use a direct handler)",
			Throws<ClearnetBlockedException>(() => FailClosedHttpClientFactory.Create(TorMode.Disabled, Socks(), goodGate)));
		Check("TorMode.EnabledOnlyRunning is rejected (app must own Tor on Android)",
			Throws<ClearnetBlockedException>(() => FailClosedHttpClientFactory.Create(TorMode.EnabledOnlyRunning, Socks(), goodGate)));
		Check("TorMode.Enabled is accepted", !Throws<ClearnetBlockedException>(() => FailClosedHttpClientFactory.Create(TorMode.Enabled, Socks(), goodGate)));
		Check("non-socks5 proxy URI is rejected", Throws<ArgumentException>(() => new FailClosedHttpClientFactory(goodGate, new Uri("http://127.0.0.1:9050"))));

		Section("G. SOCKS5 enforcement and CoinJoin identity isolation (upstream behaviour retained)");
		var inspectable = new InspectableOnionHttpClientFactory(Socks());
		using HttpClientHandler aliceHandler = inspectable.CreateProxiedHandler("alice-1");
		using HttpClientHandler bobHandler = inspectable.CreateProxiedHandler("bob-2");
		Check("handler is proxied (proxy is not null)", aliceHandler.Proxy is not null);
		var webProxy = aliceHandler.Proxy as WebProxy;
		Check("proxy scheme is socks5", webProxy?.Address?.Scheme == "socks5");
		Check("proxy address points at local Tor SOCKS port", webProxy?.Address?.Port == 37150);
		Check("alice credential identity is 'alice-1'", CredentialUser(webProxy) == "alice-1");
		Check("bob credential identity is 'bob-2'", CredentialUser(bobHandler.Proxy as WebProxy) == "bob-2");
		Check("alice and bob do not share SOCKS credentials (stream isolation)",
			CredentialUser(webProxy) != CredentialUser(bobHandler.Proxy as WebProxy));

		Section("H. Bitcoin RPC transport — upstream clearnet leak identified and closed");
		Check("onion RPC allowed via Tor",
			BitcoinRpcTransportPolicy.Decide(new Uri("http://abcdef.onion:8332"), out _) == RpcTransportDecision.AllowedViaTor);
		Check("clearnet RPC must be forced onto Tor (upstream would go direct)",
			BitcoinRpcTransportPolicy.Decide(new Uri("https://node.example.com:8332"), out _) == RpcTransportDecision.MustForceViaTor);
		Check("IP-literal RPC must be forced onto Tor",
			BitcoinRpcTransportPolicy.Decide(new Uri("http://203.0.113.9:8332"), out _) == RpcTransportDecision.MustForceViaTor);
		Check("loopback RPC rejected on Android",
			BitcoinRpcTransportPolicy.Decide(new Uri("http://127.0.0.1:8332"), out _) == RpcTransportDecision.Rejected);
		Check("upstream direct-connect logic is detectable for clearnet hosts",
			BitcoinRpcTransportPolicy.IsDirectClearnetUnderUpstreamLogic(new Uri("https://node.example.com:8332")));
		Check("upstream does not direct-connect onion hosts",
			!BitcoinRpcTransportPolicy.IsDirectClearnetUnderUpstreamLogic(new Uri("http://abcdef.onion:8332")));

		Section("I. Android Tor binary provisioning — W^X constraints encoded");
		string tmp = Path.Combine(Path.GetTempPath(), "ww-abi-" + Guid.NewGuid().ToString("n"));
		string nativeLibDir = Path.Combine(tmp, "lib", "arm64");
		string filesDir = Path.Combine(tmp, "files");
		Directory.CreateDirectory(nativeLibDir);
		Directory.CreateDirectory(filesDir);
		try
		{
			Check("binary path resolves to libtor.so in nativeLibraryDir",
				AndroidTorBinaryProvisioner.ResolveBinaryPath(nativeLibDir).EndsWith("libtor.so", StringComparison.Ordinal));
			Check("missing binary is reported, not silently ignored",
				Throws<FileNotFoundException>(() => AndroidTorBinaryProvisioner.ValidateBinary(nativeLibDir, filesDir)));
			File.WriteAllText(Path.Combine(nativeLibDir, "libtor.so"), "stub");
			Check("packaged binary in nativeLibraryDir validates",
				!Throws<FileNotFoundException>(() => AndroidTorBinaryProvisioner.ValidateBinary(nativeLibDir, filesDir)));
			Check("in-data-dir binary is refused (Android 10+ W^X)",
				!AndroidTorBinaryProvisioner.IsExecutableLocation(Path.Combine(filesDir, "tor"), filesDir));
			Check("nativeLibraryDir binary is accepted as executable location",
				AndroidTorBinaryProvisioner.IsExecutableLocation(Path.Combine(nativeLibDir, "libtor.so"), filesDir));
		}
		finally
		{
			try { Directory.Delete(tmp, recursive: true); } catch { /* best effort */ }
		}

		Section("J. SOCKS5 transport — explicit handshake, remote DNS, no direct path");
		byte[] request = Socks5Transport.BuildConnectRequest("check.torproject.org", 443, out bool ipLiteral);
		Check("hostname is sent as ATYP=0x03 (proxy resolves, no device DNS)", request[3] == 0x03 && !ipLiteral);
		Check("hostname length byte is correct", request[4] == "check.torproject.org".Length);
		Check("hostname bytes match", Encoding.ASCII.GetString(request, 5, request[4]) == "check.torproject.org");
		Check("port is big-endian 443", request[^2] == 0x01 && request[^1] == 0xBB);
		byte[] ipRequest = Socks5Transport.BuildConnectRequest("203.0.113.9", 8332, out bool ipLiteral2);
		Check("IP literal uses ATYP=0x01", ipRequest[3] == 0x01 && ipLiteral2);

		// Live handshake against a fake SOCKS5 server: proves the wire format and the reply handling.
		var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		int proxyPort = ((IPEndPoint)listener.LocalEndpoint).Port;
		Task<(byte[] Greeting, byte[] Request)> serverTask = Task.Run(async () =>
		{
			using TcpClient accepted = await listener.AcceptTcpClientAsync();
			NetworkStream stream = accepted.GetStream();
			byte[] greeting = new byte[3];
			await stream.ReadExactlyAsync(greeting);
			await stream.WriteAsync(new byte[] { 0x05, 0x00 });
			byte[] head = new byte[4];
			await stream.ReadExactlyAsync(head);
			int length = head[3] switch { 0x01 => 4, 0x04 => 16, _ => 0 };
			byte[] extra = Array.Empty<byte>();
			if (head[3] == 0x03)
			{
				byte[] lengthByte = new byte[1];
				await stream.ReadExactlyAsync(lengthByte);
				length = lengthByte[0];
				extra = lengthByte;
			}
			byte[] rest = new byte[length + 2];
			await stream.ReadExactlyAsync(rest);
			await stream.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 });
			byte[] sentRequest = new byte[head.Length + extra.Length + rest.Length];
			Array.Copy(head, 0, sentRequest, 0, head.Length);
			Array.Copy(extra, 0, sentRequest, head.Length, extra.Length);
			Array.Copy(rest, 0, sentRequest, head.Length + extra.Length, rest.Length);
			return (greeting, sentRequest);
		});

		var proxyUri = new Uri($"socks5://127.0.0.1:{proxyPort}");
		using (Socket tunnel = await Socks5Transport.ConnectAsync(proxyUri, "example.com", 80, CancellationToken.None))
		{
			Check("tunnel established through the fake SOCKS5 proxy", tunnel.Connected);
		}
		(byte[] seenGreeting, byte[] seenRequest) = await serverTask;
		Check("client offered exactly 05 01 00", seenGreeting.SequenceEqual(new byte[] { 0x05, 0x01, 0x00 }));
		Check("CONNECT carried the hostname (remote DNS)", seenRequest[3] == 0x03 && Encoding.ASCII.GetString(seenRequest, 5, seenRequest[4]) == "example.com");
		listener.Stop();

		// Rejected CONNECT must throw, never fall back.
		var rejectListener = new TcpListener(IPAddress.Loopback, 0);
		rejectListener.Start();
		int rejectPort = ((IPEndPoint)rejectListener.LocalEndpoint).Port;
		_ = Task.Run(async () =>
		{
			using TcpClient accepted = await rejectListener.AcceptTcpClientAsync();
			NetworkStream stream = accepted.GetStream();
			byte[] greeting = new byte[3];
			await stream.ReadExactlyAsync(greeting);
			await stream.WriteAsync(new byte[] { 0x05, 0x00 });
			byte[] buffer = new byte[64];
			await stream.ReadAsync(buffer);
			await stream.WriteAsync(new byte[] { 0x05, 0x05, 0x00, 0x01, 0, 0, 0, 0, 0, 0 });
		});
		bool rejectedThrew = false;
		try
		{
			using Socket _ = await Socks5Transport.ConnectAsync(new Uri($"socks5://127.0.0.1:{rejectPort}"), "blocked.example", 443, CancellationToken.None);
		}
		catch (IOException)
		{
			rejectedThrew = true;
		}
		Check("rejected CONNECT throws instead of falling back", rejectedThrew);
		rejectListener.Stop();

		Check("SOCKS5 factory rejects TorMode.Disabled",
			Throws<ClearnetBlockedException>(() => Socks5HttpClientFactory.Create(TorMode.Disabled, Socks(), goodGate)));
		Check("SOCKS5 factory refuses to build a client while the gate is closed",
			Throws<ClearnetBlockedException>(() => new Socks5HttpClientFactory(closedGate, Socks()).CreateClient("x")));
		Check("SOCKS5 factory builds a client when Tor is connected",
			!Throws<ClearnetBlockedException>(() => Socks5HttpClientFactory.Create(TorMode.Enabled, Socks(), goodGate).CreateClient("x")));

		var closingGate = new TorGate(_ => Task.FromResult(true));
		await closingGate.TryOpenAsync(CancellationToken.None);
		using (HttpClient heldClient = new Socks5HttpClientFactory(closingGate, Socks()).CreateClient("held"))
		{
			closingGate.MarkUnavailable("test: Tor disconnected");
			bool refused = false;
			try { await heldClient.GetAsync("https://example.invalid/"); }
			catch (ClearnetBlockedException) { refused = true; }
			Check("an existing client refuses requests after Tor gate closes", refused);
		}

		Section("K. Bitcoin Core RPC over Tor — BYO node, no direct path");

		// Policy: upstream only Tor-ifies .onion hosts; on mobile every host must be forced.
		Check("clearnet RPC host is forced onto Tor", BitcoinRpcTransportPolicy.Decide(new Uri("http://node.example:8332/"), out _) == RpcTransportDecision.MustForceViaTor);
		Check("onion RPC host is allowed via Tor", BitcoinRpcTransportPolicy.Decide(new Uri("http://abcd.onion:8332/"), out _) == RpcTransportDecision.AllowedViaTor);
		Check("loopback RPC host is rejected on mobile", BitcoinRpcTransportPolicy.Decide(new Uri("http://127.0.0.1:8332/"), out _) == RpcTransportDecision.Rejected);
		Check("non-http RPC scheme is rejected", BitcoinRpcTransportPolicy.Decide(new Uri("tcp://node.example:8332/"), out _) == RpcTransportDecision.Rejected);
		Check("upstream-style direct clearnet detection is correct", BitcoinRpcTransportPolicy.IsDirectClearnetUnderUpstreamLogic(new Uri("http://node.example:8332/")));

		// End to end: a fake bitcoind behind a fake SOCKS5 proxy, using the REAL NBitcoin
		// RPCClient through the REAL guarded transport. Proves auth headers, JSON-RPC framing and
		// remote DNS. A bare TcpListener serves the node: HttpListener matches on the Host header
		// and would reject a request addressed to "node.invalid".
		const string expectedHash = "0f9188f13cb7b2c71f2a335e3a4fc328bf5beb436012afca590b1a11466e2206";

		int httpPort = FreeTcpPort();
		var nodeListener = new TcpListener(IPAddress.Loopback, httpPort);
		nodeListener.Start();
		var seenAuth = new ConcurrentQueue<string>();
		Task nodeTask = Task.Run(async () =>
		{
			using TcpClient nodeClient = await nodeListener.AcceptTcpClientAsync();
			NetworkStream stream = nodeClient.GetStream();

			var head = new List<byte>();
			byte[] one = new byte[1];
			while (head.Count < 8192 && await stream.ReadAsync(one) == 1)
			{
				head.Add(one[0]);
				int n = head.Count;
				if (n >= 4 && head[n - 1] == (byte)'\n' && head[n - 2] == (byte)'\r' &&
					head[n - 3] == (byte)'\n' && head[n - 4] == (byte)'\r')
				{
					break;
				}
			}

			string text = Encoding.ASCII.GetString(head.ToArray());
			foreach (string line in text.Split("\r\n"))
			{
				if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
				{
					seenAuth.Enqueue(line["Authorization:".Length..].Trim());
				}
			}

			// Bitcoin Core echoes the request id; NBitcoin rejects a reply with a different one,
			// so read the body and mirror it rather than inventing an id.
			int contentLength = 0;
			foreach (string line in text.Split("\r\n"))
			{
				if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
					int.TryParse(line["Content-Length:".Length..].Trim(), out int parsed))
				{
					contentLength = parsed;
				}
			}

			// Some HTTP stacks hold the body back until the server says "continue".
			if (text.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
			{
				await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"));
				await stream.FlushAsync();
			}

			string body = "";
			if (contentLength > 0)
			{
				byte[] bodyBytes = new byte[contentLength];
				int read = 0;
				while (read < contentLength)
				{
					int n = await stream.ReadAsync(bodyBytes.AsMemory(read, contentLength - read));
					if (n <= 0)
					{
						break;
					}

					read += n;
				}

				body = Encoding.UTF8.GetString(bodyBytes, 0, read);
			}

			var idMatch = System.Text.RegularExpressions.Regex.Match(body, "\\\"id\\\"\\s*:\\s*(\\d+)");
			string id = idMatch.Success ? idMatch.Groups[1].Value : "1";

			byte[] payload = Encoding.UTF8.GetBytes("{\"result\":\"" + expectedHash + "\",\"error\":null,\"id\":" + id + "}");
			string responseHead =
				"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
				payload.Length + "\r\nConnection: close\r\n\r\n";
			await stream.WriteAsync(Encoding.ASCII.GetBytes(responseHead));
			await stream.WriteAsync(payload);
			await stream.FlushAsync();
		});

		int socksPort = FreeTcpPort();
		var socksListener = new TcpListener(IPAddress.Loopback, socksPort);
		socksListener.Start();
		var seenConnectHost = new ConcurrentQueue<string>();
		Task proxyTask = Task.Run(async () =>
		{
			using TcpClient client = await socksListener.AcceptTcpClientAsync();
			NetworkStream fromApp = client.GetStream();
			byte[] greeting = new byte[3];
			await fromApp.ReadExactlyAsync(greeting);
			await fromApp.WriteAsync(new byte[] { 0x05, 0x00 });
			byte[] connHead = new byte[4];
			await fromApp.ReadExactlyAsync(connHead);
			int length = connHead[3] switch { 0x01 => 4, 0x04 => 16, _ => 0 };
			string requestedHost = "";
			if (connHead[3] == 0x03)
			{
				byte[] lengthByte = new byte[1];
				await fromApp.ReadExactlyAsync(lengthByte);
				length = lengthByte[0];
				byte[] name = new byte[length];
				await fromApp.ReadExactlyAsync(name);
				requestedHost = Encoding.ASCII.GetString(name);
			}
			else
			{
				byte[] addr = new byte[length];
				await fromApp.ReadExactlyAsync(addr);
			}
			byte[] portBytes = new byte[2];
			await fromApp.ReadExactlyAsync(portBytes);
			seenConnectHost.Enqueue(requestedHost);
			await fromApp.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 });

			// Tunnel to the fake node, exactly as tor would after resolving the name itself, and
			// pump BOTH directions — a one-way tunnel looks like a hang to the client.
			using var toNode = new TcpClient();
			await toNode.ConnectAsync(IPAddress.Loopback, httpPort);
			NetworkStream nodeStream = toNode.GetStream();
			Task up = fromApp.CopyToAsync(nodeStream);
			Task down = nodeStream.CopyToAsync(fromApp);
			await Task.WhenAny(up, down);
		});

		var rpcGate = new TorGate(_ => Task.FromResult(true));
		_ = await rpcGate.TryOpenAsync(CancellationToken.None);
		var rpcEndpoint = new NodeEndpoint { Host = "node.invalid", Port = 8332, Credential = "alice:s3cret" };
		var rpcClient = TorRpcClientFactory.Create(rpcEndpoint, NBitcoin.Network.RegTest, rpcGate, new Uri($"socks5://127.0.0.1:{socksPort}"));

		bool rpcWorked = false;
		string rpcHash = "";
		try
		{
			Task<NBitcoin.uint256> call = rpcClient.GetBestBlockHashAsync();
			Task finished = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(30)));
			if (finished == call && !call.IsFaulted)
			{
				rpcHash = call.Result.ToString();
				rpcWorked = true;
			}
			else if (call.IsFaulted)
			{
				Console.WriteLine($"       rpc error: {call.Exception?.GetBaseException().GetType().Name}: {call.Exception?.GetBaseException().Message}");
			}
		}
		catch (Exception ex)
		{
			Console.WriteLine($"       rpc error: {ex.GetType().Name}: {ex.Message}");
		}

		await Task.WhenAny(nodeTask, Task.Delay(TimeSpan.FromSeconds(10)));
		Check("getbestblockhash answered through the SOCKS5 tunnel", rpcWorked && rpcHash == expectedHash);
		Check("SOCKS5 CONNECT carried the hostname, not an IP (remote DNS)",
			seenConnectHost.TryPeek(out string? connectedHost) && connectedHost == "node.invalid");
		string expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:s3cret"));
		Check("RPC sent HTTP Basic credentials the node expects",
			seenAuth.TryPeek(out string? auth) && auth == expectedAuth);
		Check("credential never appears in the redacted endpoint description",
			!rpcEndpoint.Describe().Contains("s3cret", StringComparison.Ordinal));

		// Gate closed => no RPC client at all.
		var closedRpcGate = new TorGate(_ => Task.FromResult(false));
		closedRpcGate.MarkUnavailable("tor down");
		Check("RPC refuses to exist while Tor is down",
			Throws<ClearnetBlockedException>(() => TorRpcClientFactory.Create(rpcEndpoint, NBitcoin.Network.RegTest, closedRpcGate, new Uri("socks5://127.0.0.1:1"))));

		await Task.WhenAny(proxyTask, Task.Delay(TimeSpan.FromSeconds(5)));
		socksListener.Stop();
		nodeListener.Stop();

		Console.WriteLine();
		Console.WriteLine($"=== RESULT: {_passed} passed, {_failed} failed ===");
		if (_failed > 0)
		{
			foreach (string failure in _failures)
			{
				Console.WriteLine("  FAILED: " + failure);
			}

			return 1;
		}

    Console.WriteLine("All fail-closed policy assertions passed against the genuine WalletWasabi engine.");
    return 0;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"UNHANDLED EXCEPTION: {ex}");
        Console.WriteLine($"STACK TRACE: {ex.StackTrace}");
        Console.WriteLine($"INNER EXCEPTION: {ex.InnerException}");
        return 2;
    }
}

	private static Uri Socks() => new("socks5://127.0.0.1:37150");

	private static string? CredentialUser(WebProxy? proxy)
		=> proxy?.Credentials is NetworkCredential credential ? credential.UserName : null;

	private static bool AssemblyReferences(string simpleName)
	{
		try
		{
			return typeof(Wallet).Assembly.GetReferencedAssemblies().Any(a => a.Name == simpleName);
		}
		catch
		{
			return false;
		}
	}

	private static void Section(string title) => Console.WriteLine("-- " + title);

	private static int FreeTcpPort()
	{
		var probe = new TcpListener(IPAddress.Loopback, 0);
		probe.Start();
		int port = ((IPEndPoint)probe.LocalEndpoint).Port;
		probe.Stop();
		return port;
	}

	private static void Check(string what, bool condition)
	{
		if (condition)
		{
			_passed++;
			Console.WriteLine($"   PASS  {what}");
		}
		else
		{
			_failed++;
			_failures.Add(what);
			Console.WriteLine($"   FAIL  {what}");
		}
	}

	private static bool Throws<T>(Action action) where T : Exception
	{
		try
		{
			action();
			return false;
		}
		catch (T)
		{
			return true;
		}
		catch
		{
			return false;
		}
	}
}
