using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.OS;
using Android.Util;
using Android.Widget;
using WalletWasabi.Models;
using Wasabi.Port.Policy;

namespace Wasabi.Android;

/// <summary>
/// Diagnostic entry screen for the Wasabi Android port.
/// <para>
/// It reports only facts this build can establish on the device: the genuine engine runs,
/// whether embedded Tor started and was verified, and whether the network gate behaves
/// correctly in whatever state Tor is in. Nothing is simulated.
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

		var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
		layout.SetPadding(48, 72, 48, 48);

		var title = new TextView(this) { TextSize = 24f };
		title.Text = "Wasabi Wallet — Android port";
		layout.AddView(title);

		var subtitle = new TextView(this) { TextSize = 13f };
		subtitle.Text = "Genuine Wasabi engine. All traffic goes through embedded Tor.";
		layout.AddView(subtitle);

		_torStateLabel = new TextView(this) { TextSize = 18f };
		_torStateLabel.SetPadding(0, 40, 0, 24);
		layout.AddView(_torStateLabel);

		var runButton = new Button(this);
		runButton.Text = "Start Tor and run diagnostics";
		runButton.Click += (_, _) => RunDiagnostics();
		layout.AddView(runButton);

		_details = new TextView(this) { TextSize = 12f };
		_details.SetPadding(0, 32, 0, 0);
		layout.AddView(_details);

		var scroll = new ScrollView(this);
		scroll.AddView(layout);
		SetContentView(scroll);

		RenderTorState();
		RunDiagnostics();
	}

	private void RunDiagnostics()
	{
		_details.Text = "Starting…";

		_ = Task.Run(async () =>
		{
			var report = new StringBuilder();

			// 1. Genuine engine, offline: create a wallet and recover it from its mnemonic.
			EngineSelfTest.Result wallet = EngineSelfTest.RunOfflineWalletTest();
			report.AppendLine("── Engine (offline, no network) ──");
			report.AppendLine(EngineSelfTest.Format(wallet.Lines));
			Log.Info(LogTag, EngineSelfTest.ToMarker(wallet));

			// 2. Embedded Tor: spawn libtor.so, wait for SOCKS5, verify the exit really is Tor.
			TorStartResult tor;
			try
			{
				using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
				tor = await _tor.StartAsync(cts.Token).ConfigureAwait(false);
			}
			catch (System.OperationCanceledException)
			{
				tor = new TorStartResult(false, _tor.Gate.State, null, "cancelled", _tor.TorBinaryPath);
			}

			report.AppendLine("── Embedded Tor ──");
			report.AppendLine($"gate state        : {tor.State}");
			report.AppendLine($"libtor.so         : {tor.BinaryPath ?? "(not packaged)"}");
			report.AppendLine($"tor pid           : {_tor.TorPid}");
			report.AppendLine($"exit ip           : {tor.ExitIp ?? "(not verified)"}");
			report.AppendLine($"detail            : {tor.Detail}");
			report.AppendLine($"data directory    : {_tor.DataDirectory}");

			Log.Info(LogTag, tor.Ok
				? $"WASABI_TOR OK | SOCKS5 up and exit verified as Tor ({tor.ExitIp})"
				: $"WASABI_TOR FAIL | {tor.Detail}");

			// 3. Policy behaves correctly for whatever state Tor ended up in.
			bool gateOpen = _tor.Gate.State == TorGateState.Connected;
			bool policyOk;
			string policyDetail;

			try
			{
				using HttpClient client = FailClosedHttpClientFactory
					.Create(TorMode.Enabled, _tor.SocksProxyUri, _tor.Gate)
					.CreateClient("policy-probe");

				policyOk = gateOpen;
				policyDetail = gateOpen
					? "transport allowed — Tor is connected and verified"
					: "DEFECT: transport was created while Tor was unavailable";
			}
			catch (ClearnetBlockedException ex)
			{
				policyOk = !gateOpen;
				policyDetail = gateOpen
					? "DEFECT: transport refused while Tor was connected"
					: "refused as required: " + ex.Message;
			}

			report.AppendLine("── Network policy ──");
			report.AppendLine($"clearnet transport : {(gateOpen ? "unreachable by construction (SOCKS5 only)" : "refused (fail-closed)")}");
			report.AppendLine(policyDetail);
			report.AppendLine($"socks5 endpoint    : {_tor.SocksProxyUri}");

			Log.Info(LogTag, policyOk
				? "WASABI_POLICY OK | gate state and transport creation agree"
				: "WASABI_POLICY FAIL | gate state and transport creation disagree");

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
		(string headline, string detail) = _tor.Gate.State switch
		{
			TorGateState.Connected => ("Tor: connected", "Networking permitted through the Tor transport."),
			TorGateState.NotStarted => ("Tor: not started", "No network activity has occurred."),
			TorGateState.Starting => ("Tor: starting", "Launching the embedded Tor binary…"),
			TorGateState.Bootstrapping => ("Tor: bootstrapping", "Building a circuit…"),
			TorGateState.Reconnecting => ("Tor: reconnecting", "Circuit lost; rebuilding…"),
			_ => ("Tor connection unavailable",
				"All network activity has been paused to protect your privacy."),
		};

		_torStateLabel.Text = headline + "\n" + detail;
	}
}
