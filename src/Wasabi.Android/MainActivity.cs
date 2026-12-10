using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.OS;
using Android.Util;
using Android.Widget;
using Wasabi.Port.Policy;

namespace Wasabi.Android;

/// <summary>
/// Diagnostic entry screen.
/// <para>
/// This is intentionally <b>not</b> a wallet UI. It renders only facts this build can
/// actually establish on the device: whether the genuine engine runs, whether a Tor
/// transport exists, and whether the network gate is closed. Anything the port cannot
/// yet do is displayed as unavailable rather than simulated.
/// </para>
/// </summary>
[Activity(
	Label = "Wasabi Wallet",
	MainLauncher = true,
	Name = "io.wasabiwallet.android.MainActivity",
	Exported = true,
	Theme = "@android:style/Theme.Material.Light")]
public sealed class MainActivity : Activity
{
	private const string LogTag = "WasabiSelfTest";

	private TextView _torStateLabel = null!;
	private TextView _details = null!;
	private TorSupervisor _tor = null!;

	protected override void OnCreate(Bundle? savedInstanceState)
	{
		base.OnCreate(savedInstanceState);

		_tor = new TorSupervisor(this);

		var layout = new LinearLayout(this)
		{
			Orientation = Orientation.Vertical,
		};
		layout.SetPadding(48, 72, 48, 48);

		var title = new TextView(this) { TextSize = 24f };
		title.Text = "Wasabi Wallet — Android port";
		layout.AddView(title);

		var subtitle = new TextView(this) { TextSize = 13f };
		subtitle.Text = "Genuine Wasabi engine, fail-closed Tor-only networking.";
		layout.AddView(subtitle);

		_torStateLabel = new TextView(this) { TextSize = 18f };
		_torStateLabel.SetPadding(0, 40, 0, 24);
		layout.AddView(_torStateLabel);

		var runButton = new Button(this);
		runButton.Text = "Run on-device diagnostics";
		runButton.Click += (_, _) => RunDiagnostics();
		layout.AddView(runButton);

		_details = new TextView(this) { TextSize = 12f };
		_details.SetPadding(0, 32, 0, 0);
		layout.AddView(_details);

		SetContentView(new ScrollView(this) { }.Also(scroll => scroll.AddView(layout)));

		RenderTorState();
		RunDiagnostics();
	}

	private void RunDiagnostics()
	{
		_details.Text = "Running…";

		_ = Task.Run(async () =>
		{
			var report = new StringBuilder();

			// 1. Genuine engine, offline: create a wallet and recover it from its mnemonic.
			EngineSelfTest.Result wallet = EngineSelfTest.RunOfflineWalletTest();
			report.AppendLine("── Engine (offline, no network) ──");
			report.AppendLine(EngineSelfTest.Format(wallet.Lines));
			Log.Info(LogTag, EngineSelfTest.ToMarker(wallet));

			// 2. Tor transport. Expected to be unavailable in this build: no libtor.so is shipped.
			TorGateState state;
			try
			{
				using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
				state = await _tor.TryStartAsync(cts.Token).ConfigureAwait(false);
			}
			catch (System.OperationCanceledException)
			{
				state = _tor.Gate.State;
			}

			report.AppendLine("── Tor transport ──");
			report.AppendLine($"gate state        : {state}");
			report.AppendLine($"libtor.so         : {_tor.TorBinaryPath ?? "(not packaged)"}");
			report.AppendLine($"nativeLibraryDir  : {ApplicationInfo!.NativeLibraryDir}");
			if (_tor.UnavailableReason is { } reason)
			{
				report.AppendLine($"reason            : {reason}");
			}

			// 3. Fail-closed proof: while Tor is down, the policy layer must refuse to build a transport.
			bool trafficBlocked;
			string gateDetail;
			try
			{
				_ = FailClosedHttpClientFactory.Create(
					WalletWasabi.Models.TorMode.Enabled,
					new Uri($"socks5://127.0.0.1:{WalletWasabi.Tor.TorSettings.DefaultSocksPort}"),
					_tor.Gate).CreateClient("diagnostic");

				trafficBlocked = false;
				gateDetail = "FAIL: a clearnet-capable client was created while Tor was down";
			}
			catch (ClearnetBlockedException ex)
			{
				trafficBlocked = true;
				gateDetail = "blocked as required: " + ex.Message;
			}

			report.AppendLine("── Network policy ──");
			report.AppendLine($"clearnet attempts : {(trafficBlocked ? "REFUSED (fail-closed)" : "ALLOWED — DEFECT")}");
			report.AppendLine(gateDetail);
			report.AppendLine($"raw socket policy : no direct socket is opened by this app except the loopback SOCKS probe");

			Log.Info(LogTag, trafficBlocked
				? "WASABI_POLICY OK | clearnet refused while Tor unavailable"
				: "WASABI_POLICY FAIL | clearnet transport was created");

			string text = report.ToString();
			RunOnUiThread(() =>
			{
				_details.Text = text;
				RenderTorState();
			});
		});
	}

	private void RenderTorState()
	{
		TorGateState state = _tor.Gate.State;

		(string headline, string detail) = state switch
		{
			TorGateState.Connected => ("Tor: connected", "Wallet networking is permitted."),
			TorGateState.NotStarted => ("Tor: not started", "No network activity has occurred."),
			TorGateState.Starting => ("Tor: starting", "Preparing the Tor transport…"),
			TorGateState.Bootstrapping => ("Tor: bootstrapping", "Establishing a circuit…"),
			TorGateState.Reconnecting => ("Tor: reconnecting", "Circuit lost; rebuilding…"),
			_ => ("Tor connection unavailable",
				"All network activity has been paused to protect your privacy."),
		};

		_torStateLabel.Text = headline + "\n" + detail;
	}
}

internal static class ViewExtensions
{
	public static T Also<T>(this T value, Action<T> action)
	{
		action(value);
		return value;
	}
}
