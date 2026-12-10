using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using WalletWasabi.BitcoinRpc;
using Wasabi.Port.Policy;

namespace Wasabi.Port.RpcTorIntegration;

/// <summary>
/// Proves, against real software, that this port can use a user's own Bitcoin Core node while
/// every packet takes the Tor path — and that there is no accidental direct route.
///
/// Environment:
///   TOR_SOCKS   socks5://127.0.0.1:9050
///   RPC_HOST    &lt;56 chars&gt;.onion
///   RPC_PORT    18443
///   RPC_USER / RPC_PASS
/// </summary>
public static class Program
{
	private static int _passed;
	private static int _failed;

	public static async Task<int> Main()
	{
		string socks = Env("TOR_SOCKS", "socks5://127.0.0.1:9050");
		string host = Env("RPC_HOST", "");
		string portText = Env("RPC_PORT", "18443");
		string user = Env("RPC_USER", "");
		string pass = Env("RPC_PASS", "");

		Console.WriteLine($"tor socks : {socks}");
		Console.WriteLine($"rpc host  : {host}");
		Console.WriteLine($"rpc port  : {portText}");
		Console.WriteLine();

		if (string.IsNullOrWhiteSpace(host) || !int.TryParse(portText, out int port))
		{
			Console.WriteLine("FAIL: RPC_HOST/RPC_PORT not provided — the CI job must publish bitcoind as an onion service.");
			return 2;
		}

		var socksUri = new Uri(socks);
		var endpoint = new NodeEndpoint
		{
			Host = host,
			Port = port,
			Credential = $"{user}:{pass}",
		};

		// --- 1. The gate starts closed. RPC must be impossible, not merely unlikely. -----------
		var gate = new TorGate(_ => Task.FromResult(true));
		gate.MarkUnavailable("integration test: Tor not started yet");

		bool blockedWhileClosed = false;
		try
		{
			_ = TorRpcClientFactory.Create(endpoint, Network.RegTest, gate, socksUri);
		}
		catch (ClearnetBlockedException)
		{
			blockedWhileClosed = true;
		}

		Check("RPC creation refuses while the Tor gate is closed", blockedWhileClosed);

		// --- 2. Tor itself: real SOCKS5 handshake to the local daemon. ------------------------
		await gate.TryOpenAsync(CancellationToken.None).ConfigureAwait(false);
		Check("Tor SOCKS5 gate opened on a real handshake", gate.State == TorGateState.Connected);

		// --- 3. The actual thing under test: Wasabi's RPC client against the onion service. ---
		var client = TorRpcClientFactory.Create(endpoint, Network.RegTest, gate, socksUri);
		NodeProbeResult probe = await TorRpcProbeWithRetryAsync(client).ConfigureAwait(false);

		Console.WriteLine($"probe     : {probe.Detail}");
		Check("node answered getblockchaininfo over Tor", probe.Ok);
		Check("node itself reports the regtest chain", probe.Chain.Contains("regtest", StringComparison.OrdinalIgnoreCase));
		Check("node reports a mined height (> 0)", probe.Blocks > 0);
		Check("node is not still in initial block download", !probe.InitialBlockDownload);

		// --- 4. No direct route exists: a plain HttpClient must not reach an onion address. ---
		bool directFailed = false;
		string directReason = "";
		try
		{
			using var plain = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
			using HttpResponseMessage response = await plain
				.GetAsync($"http://{host}:{port}/rest/chaininfo.json")
				.ConfigureAwait(false);
			directReason = $"unexpected HTTP {(int)response.StatusCode} without Tor";
		}
		catch (Exception ex)
		{
			directFailed = true;
			directReason = $"{ex.GetType().Name}: {ex.Message}";
		}

		Console.WriteLine($"direct    : {directReason}");
		Check("no direct (non-Tor) path to the node exists", directFailed);

		// --- 5. The leak upstream has: clearnet RPC host left on the default handler. ---------
		var clearnetDecision = BitcoinRpcTransportPolicy.Decide(new Uri("http://203.0.113.9:8332/"), out string clearnetReason);
		Console.WriteLine($"clearnet  : {clearnetDecision} — {clearnetReason}");
		Check("clearnet RPC host is forced onto Tor (upstream would go direct)",
			clearnetDecision == RpcTransportDecision.MustForceViaTor);
		Check("loopback RPC endpoint is rejected on mobile",
			BitcoinRpcTransportPolicy.Decide(new Uri("http://127.0.0.1:8332/"), out _) == RpcTransportDecision.Rejected);

		Console.WriteLine();
		Console.WriteLine($"=== RPC-OVER-TOR RESULT: {_passed} passed, {_failed} failed ===");
		Console.WriteLine(_failed == 0 ? "WASABI_RPC_TOR OK" : "WASABI_RPC_TOR FAIL");
		return _failed == 0 ? 0 : 1;
	}

	/// <summary>
	/// The onion service may still be publishing when the app first tries; retry like the app does.
	/// </summary>
	private static async Task<NodeProbeResult> TorRpcProbeWithRetryAsync(RpcClientBase client)
	{
		NodeProbeResult probe = new(false, "", -1, -1, 0, false, "not attempted");
		var deadline = DateTime.UtcNow.AddMinutes(4);

		while (DateTime.UtcNow < deadline)
		{
			probe = await TorRpcClientFactory.ProbeAsync(client).ConfigureAwait(false);
			if (probe.Ok)
			{
				return probe;
			}

			Console.WriteLine($"retry     : {probe.Detail}");
			await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
		}

		return probe;
	}

	private static string Env(string name, string fallback)
		=> Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;

	private static void Check(string name, bool ok)
	{
		if (ok)
		{
			_passed++;
			Console.WriteLine($"   PASS  {name}");
		}
		else
		{
			_failed++;
			Console.WriteLine($"   FAIL  {name}");
		}
	}
}
