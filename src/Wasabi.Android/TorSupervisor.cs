using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using WalletWasabi.Tor;
using Wasabi.Port.Policy;

namespace Wasabi.Android;

/// <summary>
/// Owns the Android Tor lifecycle for the port.
/// <para>
/// This is the mobile counterpart of upstream's <c>Global.StartTorProcessManagerAsync</c>.
/// It deliberately does <b>not</b> start Tor yet: launching Tor on Android requires a
/// statically linked <c>jniLibs/arm64-v8a/libtor.so</c>, which this build does not ship.
/// Consequently the gate stays closed and <b>no</b> network request of any kind is issued.
/// That is the required fail-closed behaviour, not a bug.
/// </para>
/// </summary>
public sealed class TorSupervisor
{
	private readonly string _nativeLibraryDir;
	private readonly string _filesDir;

	public TorSupervisor(Context context)
	{
		ArgumentNullException.ThrowIfNull(context);

		// nativeLibraryDir is the only location Android 10+ allows execve() from.
		_nativeLibraryDir = context.ApplicationInfo!.NativeLibraryDir ?? string.Empty;
		_filesDir = context.FilesDir!.AbsolutePath;

		Gate = new TorGate(ProbeSocksAsync);
	}

	/// <summary>The single authority on whether this app may touch the network.</summary>
	public TorGate Gate { get; }

	/// <summary>Result of checking for a packaged Tor binary; null when unavailable.</summary>
	public string? TorBinaryPath { get; private set; }

	/// <summary>Human-readable reason the Tor transport is not available.</summary>
	public string? UnavailableReason { get; private set; }

	/// <param name="cancellationToken">Cancellation for the readiness attempt.</param>
	public async Task<TorGateState> TryStartAsync(CancellationToken cancellationToken)
	{
		Gate.MarkStarting();

		try
		{
			TorBinaryPath = AndroidTorBinaryProvisioner.ValidateBinary(_nativeLibraryDir, _filesDir);
			UnavailableReason = null;
		}
		catch (Exception ex)
		{
			TorBinaryPath = null;
			UnavailableReason = ex.Message;
			Gate.MarkUnavailable(ex.Message);
			return Gate.State;
		}

		// A real SOCKS5 handshake decides whether Tor is up — never a cached flag.
		return await Gate.TryOpenAsync(cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Genuine SOCKS5 greeting against the local Tor proxy, mirroring
	/// <c>TorProcessManager.IsTorRunningAsync</c> (no-auth offer <c>05 01 00</c>, expect <c>05 00</c>).
	/// </summary>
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

	/// <summary>Called from the Android connectivity callback: any network change closes the gate.</summary>
	public void OnConnectivityChanged(string reason) => Gate.MarkUnavailable(reason);
}
