using System;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using Wasabi.Port.Policy;

namespace Wasabi.Android;

/// <summary>
/// The application shell: owns the session, starts the Tor foreground service, renders the 17
/// screens, and runs the on-device self-test that CI asserts on.
/// </summary>
[Activity(
	Label = "Wasabi Wallet",
	MainLauncher = true,
	Name = "io.wasabiwallet.android.MainActivity",
	Theme = "@android:style/Theme.Material.Light")]
public sealed class MainActivity : Activity
{
	private const string LogTag = "WasabiSelfTest";

	private WalletSession _session = null!;
	private ScreenHost _screens = null!;
	private TorSupervisor _tor = null!;
	private AlertDialog? _pauseDialog;

	protected override void OnCreate(Bundle? savedInstanceState)
	{
		base.OnCreate(savedInstanceState);
		Window?.SetFlags(WindowManagerFlags.Secure, WindowManagerFlags.Secure);

		// Android 13+ needs an explicit grant before a foreground service may post its notification.
		if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
		{
			RequestPermissions(["android.permission.POST_NOTIFICATIONS"], 1001);
		}

		_tor = TorForegroundService.GetOrCreateSupervisor(this);
		_session = new WalletSession(_tor, this);
		_screens = new ScreenHost(this, _session, Navigate, message => Log.Info(LogTag, message));

		_tor.Gate.StateChanged += OnGateChanged;
		StartTorService();
		Navigate(WalletScreen.Welcome);

		// Self-tests create temporary UI and exercise network probes; do not run them on normal launches.
		if (Intent?.GetBooleanExtra("io.wasabiwallet.android.RUN_SELFTEST", false) == true)
		{
			_ = Task.Run(RunSelfTestsAsync);
		}
	}

	private void StartTorService()
	{
		var intent = new Intent(this, typeof(TorForegroundService));
		intent.SetAction(TorForegroundService.ActionStart);

		if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
		{
			StartForegroundService(intent);
		}
		else
		{
			StartService(intent);
		}
	}

	private void Navigate(WalletScreen screen)
	{
		RunOnUiThread(() => SetContentView(_screens.Build(screen)));
	}

	private void OnGateChanged(TorGateState state)
	{
		// Fail-closed UX: when the gate is unavailable, the wallet says so and offers no way to
		// continue with networking. Nothing is queued, retried over clearnet, or silenced.
		if (state == TorGateState.Unavailable)
		{
			RunOnUiThread(() =>
			{
				if (_pauseDialog is { IsShowing: true })
				{
					return;
				}

				_pauseDialog = new AlertDialog.Builder(this)
					.SetTitle("Tor connection unavailable")
					.SetMessage("All network activity has been paused to protect your privacy. " +
						"The app will keep trying to reconnect; nothing is sent until a verified Tor circuit exists.")
					.SetPositiveButton("OK", (_, _) => { })
					.Show();
			});
		}
		else if (state == TorGateState.Connected)
		{
			RunOnUiThread(() =>
			{
				if (_pauseDialog is { IsShowing: true })
				{
					_pauseDialog.Dismiss();
				}
			});
		}
	}

	/// <summary>
	/// On-device assertions. Each marker is something CI greps for; each one reflects work that
	/// actually happened on this device, not a compiled-in string.
	/// </summary>
	private async Task RunSelfTestsAsync()
	{
		// 1. Genuine engine, offline.
		EngineSelfTest.Result wallet = EngineSelfTest.RunOfflineWalletTest();
		Log.Info(LogTag, EngineSelfTest.ToMarker(wallet));

		// 2. All 17 screens must build without throwing, with real state behind them.
		var screenTest = new TaskCompletionSource<(int Built, string? Failure)>();
		RunOnUiThread(() =>
		{
			int built = 0;
			string? firstFailure = null;
			foreach (WalletScreen screen in Enum.GetValues<WalletScreen>())
			{
				try { _ = _screens.Build(screen); built++; }
				catch (Exception ex) { firstFailure ??= $"{screen}: {ex.GetType().Name}: {ex.Message}"; }
			}
			screenTest.TrySetResult((built, firstFailure));
		});
		(int built, string? firstFailure) = await screenTest.Task.ConfigureAwait(false);
		Log.Info(LogTag, firstFailure is null && built == 17
			? "WASABI_SCREENS OK | all 17 screens rendered from live state"
			: $"WASABI_SCREENS FAIL | {built}/17 built, first failure: {firstFailure}");

		// 3. Pluggable transport, then Tor itself.
		TransportProbeResult transport = await _tor.ProbeTransportAsync(CancellationToken.None).ConfigureAwait(false);
		Log.Info(LogTag, transport.Ok
			? $"WASABI_PT OK | {transport.Detail} | bridges: {_tor.Bridges.Describe()}"
			: $"WASABI_PT SKIP | {transport.Detail}");

		// The service owns the one Tor start. Starting a second daemon here competes for
		// the same SOCKS port and data directory; observe the service's gate instead.
		DateTime deadline = DateTime.UtcNow.AddMinutes(6);
		while (_tor.Gate.State != TorGateState.Connected && DateTime.UtcNow < deadline)
		{
			await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
		}
		bool sharedTor = ReferenceEquals(_tor, TorForegroundService.SharedTor);
		Log.Info(LogTag, sharedTor
			? "WASABI_SHARED_TOR OK | activity and foreground service use one supervisor"
			: "WASABI_SHARED_TOR FAIL | activity and service have different supervisors");
		Log.Info(LogTag, _tor.Gate.State == TorGateState.Connected
			? "WASABI_TOR OK | service Tor gate connected after verified exit"
			: $"WASABI_TOR FAIL | {_tor.Gate.LastError ?? "connection timed out"}");

		// 4. Node: prove the wallet refuses to build an RPC client while Tor is down, and report
		//    honestly when no node is configured (there is no default node, by design).
		NodeSettings node = NodeSettings.Load(this);
		if (!node.IsConfigured)
		{
			Log.Info(LogTag, "WASABI_NODE SKIP | no Bitcoin node configured on this device");
		}
		else
		{
			try
			{
				var client = TorRpcClientFactory.Create(
					node.ToEndpoint(NodeSettings.LoadCredential(this)),
					WalletSession.SelectedNetwork,
					_tor.Gate,
					_tor.SocksProxyUri);

				NodeProbeResult probe = await TorRpcClientFactory.ProbeAsync(client).ConfigureAwait(false);
				Log.Info(LogTag, probe.Ok
					? $"WASABI_NODE OK | {probe.Detail}"
					: $"WASABI_NODE FAIL | {probe.Detail}");
			}
			catch (Exception ex)
			{
				Log.Info(LogTag, $"WASABI_NODE FAIL | {ex.GetType().Name}: {ex.Message}");
			}
		}

		// 5. Fail-closed policy in whatever state Tor ended up in.
		bool gateOpen = _tor.Gate.State == TorGateState.Connected;
		bool policyOk;
		string policyDetail;

		try
		{
			using System.Net.Http.HttpClient client = Socks5HttpClientFactory
				.Create(WalletWasabi.Models.TorMode.Enabled, _tor.SocksProxyUri, _tor.Gate)
				.CreateClient("policy-probe");

			policyOk = gateOpen;
			policyDetail = gateOpen ? "gate open and transport created" : "gate closed";
		}
		catch (ClearnetBlockedException)
		{
			policyOk = !gateOpen;
			policyDetail = "clearnet refused while Tor unavailable";
		}

		Log.Info(LogTag, policyOk
			? $"WASABI_POLICY OK | {policyDetail}"
			: $"WASABI_POLICY FAIL | {policyDetail}");
	}

	protected override void OnDestroy()
	{
		_tor.Gate.StateChanged -= OnGateChanged;
		base.OnDestroy();
	}
}
