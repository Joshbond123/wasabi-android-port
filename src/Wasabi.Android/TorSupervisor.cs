using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using WalletWasabi.Tor;
using Wasabi.Port.Policy;

namespace Wasabi.Android;

public sealed record TransportProbeResult(bool Ok, string Detail);

public sealed record TorStartResult(
	bool Ok,
	TorGateState State,
	string? ExitIp,
	string Detail,
	string? BinaryPath);

/// <summary>
/// Owns the embedded Tor lifecycle on Android.
/// <para>
/// Upstream Wasabi starts tor with <c>System.Diagnostics.Process</c>. That API is not usable on
/// Android, and Android 10+ additionally forbids <c>execve</c> outside <c>nativeLibraryDir</c>.
/// So the binary is shipped as <c>jniLibs/&lt;abi&gt;/libtor.so</c> and spawned with libc
/// <c>posix_spawn</c> (falling back to <c>system()</c>). Everything else — the SOCKS5 port
/// convention (37150), the readiness handshake, the data directory layout — follows upstream
/// <c>TorSettings</c> / <c>TorProcessManager</c>.
/// </para>
/// <para>
/// Fail-closed rule: the network gate is opened only after a successful SOCKS5 handshake
/// <b>and</b> a live check that the exit node really is Tor. If the exit check fails, the gate
/// is closed again immediately.
/// </para>
/// </summary>
public sealed class TorSupervisor
{
	/// <summary>Real Tor Project endpoint that reports whether the caller is using Tor.</summary>
	private const string TorCheckUrl = "https://check.torproject.org/api/ip";

	private readonly string _nativeLibraryDir;
	private readonly string _filesDir;
	private readonly string _cacheDir;

	public TorSupervisor(Context context)
	{
		ArgumentNullException.ThrowIfNull(context);

		_nativeLibraryDir = context.ApplicationInfo!.NativeLibraryDir ?? string.Empty;
		_filesDir = context.FilesDir!.AbsolutePath;
		_cacheDir = context.CacheDir!.AbsolutePath;

		Gate = new TorGate(ProbeSocksAsync);

		// Resolved here as well as in StartAsync: the settings screen probes the transport before
		// tor is ever started, and a null path there would report "not packaged" for an APK that
		// does ship it.
		TransportBinaryPath = ResolveTransportBinary();
	}

	public TorGate Gate { get; }

	public Uri SocksProxyUri { get; } = new($"socks5://127.0.0.1:{TorSettings.DefaultSocksPort}");

	public string? TorBinaryPath { get; private set; }

	public int TorPid { get; private set; }

	/// <summary>Exit that was verified as Tor, kept for the service and later screens.</summary>
	public string? LastExitIp { get; private set; }

	public string DataDirectory => System.IO.Path.Combine(_filesDir, "tordata2");

	/// <summary>
	/// Bridges/pluggable transport for the next start. Default is plain Tor; a configured obfs4
	/// bridge changes what the ISP sees, not whether the app is Tor-only.
	/// </summary>
	public BridgeOptions Bridges { get; set; } = BridgeOptions.Direct;

	/// <summary>Path to the bundled obfs4 transport, if the build shipped one.</summary>
	public string? TransportBinaryPath { get; private set; }

	/// <summary>
	/// True when the obfs4 transport binary exists in <c>nativeLibraryDir</c>. Existing is not the
	/// same as working: <see cref="ProbeTransportAsync"/> actually executes it.
	/// </summary>
	public bool HasTransport => !string.IsNullOrEmpty(TransportBinaryPath) && System.IO.File.Exists(TransportBinaryPath);

	public async Task<TorStartResult> StartAsync(CancellationToken cancellationToken)
	{
		Gate.MarkStarting();

		// 1. The binary must exist in an executable location, or nothing else is attempted.
		try
		{
			TorBinaryPath = AndroidTorBinaryProvisioner.ValidateBinary(_nativeLibraryDir, _filesDir);
		}
		catch (Exception ex)
		{
			Gate.MarkUnavailable(ex.Message);
			return new TorStartResult(false, Gate.State, null, ex.Message, null);
		}

		// 1b. Optional pluggable transport. Missing binary is not fatal: Tor still works, it is
		//     just identifiable as Tor. A configured bridge without a transport is fatal instead,
		//     because tor would then fail to bootstrap and we prefer an explicit error.
		TransportBinaryPath = ResolveTransportBinary();
		if (Bridges.IsConfigured && !HasTransport)
		{
			const string missing = "obfs4 bridges are configured but no obfs4 transport binary is packaged in this APK.";
			Gate.MarkUnavailable(missing);
			return new TorStartResult(false, Gate.State, null, missing, TorBinaryPath);
		}

		// 2. Spawn tor.
		if (!TrySpawnTor(TorBinaryPath, out string spawnDetail))
		{
			Gate.MarkUnavailable(spawnDetail);
			return new TorStartResult(false, Gate.State, null, spawnDetail, TorBinaryPath);
		}

		// 3. Wait until tor is listening on the SOCKS5 port. Note: tor binds the port early,
		//    before it has a circuit, so a successful handshake is necessary but NOT sufficient.
		bool socksUp = await WaitForSocksAsync(cancellationToken).ConfigureAwait(false);
		if (!socksUp)
		{
			Gate.MarkUnavailable(Gate.LastError ?? "Tor SOCKS port did not become available in time.");
			return new TorStartResult(false, Gate.State, null, Gate.LastError ?? "SOCKS5 listener never appeared.", TorBinaryPath);
		}

		// 4. Bootstrap + exit verification. The application gate stays CLOSED during this, so no
		//    wallet traffic can occur before Tor is proven to work end to end. The verification
		//    client uses its own already-open gate purely to reach the Tor Project.
		(bool isTor, string exitIp, string detail) = await WaitForVerifiedExitAsync(cancellationToken).ConfigureAwait(false);
		if (!isTor)
		{
			Gate.MarkUnavailable($"Tor exit verification failed: {detail}");
			return new TorStartResult(false, Gate.State, exitIp, detail, TorBinaryPath);
		}

		LastExitIp = exitIp;

		// 5. Only now open the real gate.
		TorGateState opened = await Gate.TryOpenAsync(cancellationToken).ConfigureAwait(false);
		if (opened != TorGateState.Connected)
		{
			return new TorStartResult(false, opened, exitIp, "verified circuit but the SOCKS5 gate did not open", TorBinaryPath);
		}

		return new TorStartResult(true, opened, exitIp, $"exit verified as Tor ({exitIp})", TorBinaryPath);
	}

	/// <summary>
	/// Retries the Tor Project check until a circuit exists. Bootstrap takes 5-60 s on mobile.
	/// </summary>
	private async Task<(bool IsTor, string ExitIp, string Detail)> WaitForVerifiedExitAsync(CancellationToken cancellationToken)
	{
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(TimeSpan.FromSeconds(210));

		string lastDetail = "no attempt made";

		while (!timeout.IsCancellationRequested)
		{
			(bool isTor, string exitIp, string detail) = await VerifyExitIsTorAsync(timeout.Token).ConfigureAwait(false);
			if (isTor)
			{
				return (true, exitIp, detail);
			}

			lastDetail = detail;

			try
			{
				await Task.Delay(TimeSpan.FromSeconds(5), timeout.Token).ConfigureAwait(false);
			}
			catch (System.OperationCanceledException)
			{
				break;
			}
		}

		return (false, "", lastDetail);
	}

	private async Task<bool> WaitForSocksAsync(CancellationToken cancellationToken)
	{
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(TimeSpan.FromSeconds(120));

		while (!timeout.IsCancellationRequested)
		{
			try
			{
				if (await ProbeSocksAsync(timeout.Token).ConfigureAwait(false))
				{
					return true;
				}
			}
			catch (Exception)
			{
				// Not listening yet.
			}

			try
			{
				await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token).ConfigureAwait(false);
			}
			catch (System.OperationCanceledException)
			{
				break;
			}
		}

		return false;
	}

	/// <summary>
	/// One HTTPS GET to the Tor Project, through the app's own fail-closed SOCKS5 factory.
	/// Proves end-to-end: proxy reachable, circuit built, remote DNS, and the exit really is Tor.
	/// </summary>
	private async Task<(bool IsTor, string ExitIp, string Detail)> VerifyExitIsTorAsync(CancellationToken cancellationToken)
	{
		try
		{
			// Dedicated gate for the verification request only; the application gate stays closed
			// until Tor is proven, so no wallet traffic can leak during bootstrap.
			var verificationGate = new TorGate(_ => Task.FromResult(true));
			_ = await verificationGate.TryOpenAsync(cancellationToken).ConfigureAwait(false);

			using HttpClient client = Socks5HttpClientFactory
				.Create(WalletWasabi.Models.TorMode.Enabled, SocksProxyUri, verificationGate)
				.CreateClient("tor-exit-check");

			client.Timeout = TimeSpan.FromSeconds(60);
			client.DefaultRequestHeaders.UserAgent.Clear();

			string json = await client.GetStringAsync(TorCheckUrl, cancellationToken).ConfigureAwait(false);

			using JsonDocument document = JsonDocument.Parse(json);
			JsonElement root = document.RootElement;

			bool isTor = root.TryGetProperty("IsTor", out JsonElement torElement) && torElement.ValueKind == JsonValueKind.True;
			string ip = root.TryGetProperty("IP", out JsonElement ipElement) ? ipElement.GetString() ?? "" : "";

			return (isTor, ip, isTor ? "Tor Project confirms IsTor=true" : "Tor Project reports IsTor=false; refusing to enable networking");
		}
		catch (Exception ex)
		{
			return (false, "", $"{ex.GetType().Name}: {ex.Message}");
		}
	}

	/// <summary>
	/// Genuine SOCKS5 greeting against the local Tor proxy, mirroring
	/// <c>TorProcessManager.IsTorRunningAsync</c> (offer no-auth <c>05 01 00</c>, expect <c>05 00</c>).
	/// </summary>
	/// <summary>
	/// Stops the daemon. Called when the foreground service ends: an orphaned tor would keep
	/// talking to the Tor network while the UI claims network activity is paused.
	/// </summary>
	public void Stop()
	{
		if (TorPid > 0)
		{
			try
			{
				_ = Kill(TorPid, 15); // SIGTERM
			}
			catch (Exception)
			{
				// Already gone.
			}

			TorPid = 0;
		}

		Gate.MarkUnavailable("tor stopped by the foreground service");
	}

	[DllImport("libc", SetLastError = true)]
	private static extern int Kill(int pid, int signal);

	/// <summary>
	/// The transport must live in <c>nativeLibraryDir</c>, because Android 10+ refuses to exec a
	/// file anywhere else and that directory is populated only from <c>jniLibs/&lt;abi&gt;/lib*.so</c>.
	/// </summary>
	private string? ResolveTransportBinary()
	{
		const string fileName = "libLyrebird.so";
		string candidate = System.IO.Path.Combine(_nativeLibraryDir, fileName);
		return System.IO.File.Exists(candidate) ? candidate : null;
	}

	/// <summary>
	/// Executes the transport binary once to prove it can actually run on this device/ABI. A
	/// packaged-but-unexecutable binary is a very common Android failure (wrong ABI, missing exec
	/// bit, blocked path), and it would otherwise only surface after a user configures a bridge.
	/// </summary>
	public Task<TransportProbeResult> ProbeTransportAsync(CancellationToken cancellationToken)
		=> Task.Run(
			() =>
			{
				if (!HasTransport)
				{
					return new TransportProbeResult(false, "no obfs4 transport packaged in this APK");
				}

				try
				{
					// No arguments: a PT binary reads its configuration from environment/stdin and
					// exits. We care only that execve succeeded on the packaged path.
					string[] args = [TransportBinaryPath!];
					int status = PosixSpawn(out int pid, TransportBinaryPath!, args, _cacheDir);
					if (status == 0 && pid > 0)
					{
						return new TransportProbeResult(
							true,
							$"obfs4 transport executed from nativeLibraryDir (pid {pid})");
					}

					return new TransportProbeResult(false, $"posix_spawn of the transport returned {status}");
				}
				catch (Exception ex)
				{
					return new TransportProbeResult(false, $"{ex.GetType().Name}: {ex.Message}");
				}
			},
			cancellationToken);

	private static async Task<bool> ProbeSocksAsync(CancellationToken cancellationToken)
	{
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(TimeSpan.FromSeconds(3));

		using var tcp = new TcpClient(AddressFamily.InterNetwork);
		await tcp.ConnectAsync(IPAddress.Loopback, TorSettings.DefaultSocksPort, timeout.Token).ConfigureAwait(false);

		NetworkStream stream = tcp.GetStream();
		await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, timeout.Token).ConfigureAwait(false);

		byte[] response = new byte[2];
		await stream.ReadExactlyAsync(response, timeout.Token).ConfigureAwait(false);

		return response[0] == 0x05 && response[1] == 0x00;
	}

	private bool TrySpawnTor(string binaryPath, out string detail)
	{
		System.IO.Directory.CreateDirectory(DataDirectory);

		string[] args =
		[
			binaryPath,
			"--SocksPort", TorSettings.DefaultSocksPort.ToString(),
			"--DataDirectory", DataDirectory,
			"--ClientOnly", "1",
			"--AvoidDiskWrites", "0",
			"--SafeLogging", "1",
			"--Log", "notice stdout",
			"--Log", $"notice file {System.IO.Path.Combine(DataDirectory, "tor.log")}",
		];

		if (Bridges.IsConfigured)
		{
			// tor launches the transport as a "managed proxy" and speaks the PT protocol to it.
			var withBridges = new List<string>(args)
			{
				"--UseBridges", "1",
				"--ClientTransportPlugin", $"obfs4 exec {TransportBinaryPath}",
			};

			foreach (string line in Bridges.BridgeLines)
			{
				withBridges.Add("--Bridge");
				withBridges.Add(line);
			}

			args = withBridges.ToArray();
		}

		// 1st attempt: posix_spawn (no shell involved).
		try
		{
			int status = PosixSpawn(out int pid, binaryPath, args, _cacheDir);
			if (status == 0 && pid > 0)
			{
				TorPid = pid;
				detail = $"tor spawned via posix_spawn (pid {pid})";
				return true;
			}

			detail = $"posix_spawn returned {status}";
		}
		catch (Exception ex)
		{
			detail = $"posix_spawn threw {ex.GetType().Name}: {ex.Message}";
		}

		// 2nd attempt: shell background launch.
		try
		{
			string command = $"\"{binaryPath}\" --SocksPort {TorSettings.DefaultSocksPort} " +
				$"--DataDirectory \"{DataDirectory}\" --ClientOnly 1 --AvoidDiskWrites 0 " +
				"--SafeLogging 1 --Log \"notice stdout\" > /dev/null 2>&1 &";

			int rc = LibcSystem(command);
			if (rc == 0)
			{
				TorPid = -1;
				detail = $"tor launched via system() (shell); earlier posix_spawn failure: {detail}";
				return true;
			}

			detail += $"; system() returned {rc}";
			return false;
		}
		catch (Exception ex)
		{
			detail += $"; system() threw {ex.GetType().Name}: {ex.Message}";
			return false;
		}
	}

	private static int PosixSpawn(out int pid, string path, string[] argv, string tmpDir)
	{
		var allocated = new List<IntPtr>();
		try
		{
			IntPtr[] ToArray(string[] items)
			{
				var pointers = new List<IntPtr>(items.Length + 1);
				foreach (string item in items)
				{
					IntPtr pointer = Marshal.StringToHGlobalAnsi(item);
					allocated.Add(pointer);
					pointers.Add(pointer);
				}

				pointers.Add(IntPtr.Zero);
				return pointers.ToArray();
			}

			IntPtr[] argvPointers = ToArray(argv);
			IntPtr[] envPointers = ToArray(
			[
				"PATH=/system/bin:/system/xbin",
				$"HOME={tmpDir}",
				$"TMPDIR={tmpDir}",
			]);

			return posix_spawn(out pid, path, IntPtr.Zero, IntPtr.Zero, argvPointers, envPointers);
		}
		finally
		{
			foreach (IntPtr pointer in allocated)
			{
				Marshal.FreeHGlobal(pointer);
			}
		}
	}

	[DllImport("libc", SetLastError = true)]
	private static extern int posix_spawn(out int pid, string path, IntPtr fileActions, IntPtr attrp, IntPtr[] argv, IntPtr[] envp);

	// Named LibcSystem: the CLR symbol "System" collides with the System namespace.
	[DllImport("libc", SetLastError = true, EntryPoint = "system")]
	private static extern int LibcSystem(string command);

	public void OnConnectivityChanged(string reason) => Gate.MarkUnavailable(reason);
}
