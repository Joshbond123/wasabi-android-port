using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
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
