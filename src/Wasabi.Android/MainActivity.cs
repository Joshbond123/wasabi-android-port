using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Text.Method;
using Android.Util;
using Android.Views;
using Android.Widget;
using WalletWasabi.Models;
using Wasabi.Port.Policy;
using Wasabi.Port.Wallet;

namespace Wasabi.Android;

/// <summary>
/// The wallet UI. One activity, a set of screens, no fake data anywhere: every number shown comes
/// either from the genuine Wasabi engine (keys, derivation) or from the user's own Bitcoin node
/// over Tor. When something is unavailable the screen says so and why.
/// </summary>
[Activity(
	Label = "Wasabi Wallet",
	MainLauncher = true,
	Name = "io.wasabiwallet.android.MainActivity",
	Theme = "@android:style/Theme.Material.Light")]
public sealed class MainActivity : Activity
{
	private const string LogTag = "WasabiSelfTest";

	private readonly Dictionary<string, View> _screens = new(StringComparer.Ordinal);

	private LinearLayout _navBar = null!;
	private FrameLayout _content = null!;
	private TextView _statusChip = null!;
	private TextView _walletStatus = null!;
	private TextView _balanceText = null!;
	private TextView _receiveText = null!;
	private TextView _activityText = null!;
	private TextView _privacyText = null!;
	private TextView _coinjoinText = null!;
	private TextView _nodeStatus = null!;
	private EditText _nodeHost = null!;
	private EditText _nodePort = null!;
	private EditText _nodeCredential = null!;
	private Spinner _networkSpinner = null!;
	private EditText _passwordInput = null!;
	private EditText _sendAddress = null!;
	private EditText _sendAmount = null!;
	private TextView _sendStatus = null!;
	private EditText _bridgeInput = null!;
	private CheckBox _useBridges = null!;
	private TextView _bridgeState = null!;

	private SendPreview? _preparedSend;
	private string _password = string.Empty;
	private bool _walletOpen;

	protected override void OnCreate(Bundle? savedInstanceState)
	{
		base.OnCreate(savedInstanceState);

		WalletRuntime.Initialize(this);

		var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
		root.SetPadding(24, 40, 24, 16);

		var title = new TextView(this) { TextSize = 20f };
		title.Text = "Wasabi Wallet";
		root.AddView(title);

		_statusChip = new TextView(this) { TextSize = 12f };
		_statusChip.SetPadding(0, 4, 0, 8);
		root.AddView(_statusChip);

		_navBar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
		var navScroll = new HorizontalScrollView(this);
		navScroll.AddView(_navBar);
		root.AddView(navScroll);

		_content = new FrameLayout(this);
		root.AddView(_content, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

		SetContentView(root);

		BuildScreens();

		string[] order =
		[
			"Wallet", "Receive", "Send", "Activity", "Node", "Tor", "Bridges", "Privacy", "CoinJoin", "About"
		];

		foreach (string name in order)
		{
			var button = new Button(this) { Text = name };
			button.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 11f);
			button.Click += (_, _) => ShowScreen(name);
			_navBar.AddView(button);
		}

		ShowScreen("Wallet");
		RenderStatus();
		StartTorService();

		// The startup diagnostics are what CI asserts on, and they are also the content of the
		// privacy screen, so they run once per launch regardless of which screen is visible.
		RunDiagnostics();

		Log.Info(LogTag, $"WASABI_SCREENS OK | {_screens.Count} screens built: {string.Join(", ", _screens.Keys)}");
	}

	private void StartTorService()
	{
		try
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
		catch (Exception ex)
		{
			Log.Error(LogTag, $"WASABI_SERVICE FAIL | could not start the foreground service: {ex.Message}");
		}
	}

	private void ShowScreen(string name)
	{
		if (!_screens.TryGetValue(name, out View? view))
		{
			return;
		}

		_content.RemoveAllViews();
		_content.AddView(view);
		RenderStatus();

		if (name == "Wallet")
		{
			_ = RefreshWalletAsync();
		}
	}

	private void BuildScreens()
	{
		_screens["Wallet"] = BuildWalletScreen();
		_screens["Receive"] = BuildReceiveScreen();
		_screens["Send"] = BuildSendScreen();
		_screens["Activity"] = BuildActivityScreen();
		_screens["Node"] = BuildNodeScreen();
		_screens["Tor"] = BuildTorScreen();
		_screens["Bridges"] = BuildBridgesScreen();
		_screens["Privacy"] = BuildPrivacyScreen();
		_screens["CoinJoin"] = BuildCoinJoinScreen();
		_screens["About"] = BuildAboutScreen();
	}

	private static View Scroll(View content)
	{
		var scroll = new ScrollView(content.Context);
		scroll.AddView(content);
		return scroll;
	}

	private static TextView Text(Context context, string text, float size = 13f)
		=> new(context) { Text = text, TextSize = size };

	// ---------------------------------------------------------------------------------------
	// Wallet
	// ---------------------------------------------------------------------------------------

	private View BuildWalletScreen()
	{
		var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };

		layout.AddView(Text(this, "Balance", 16f));
		_balanceText = Text(this, "not loaded", 26f);
		layout.AddView(_balanceText);

		_walletStatus = Text(this, "", 11f);
		_walletStatus.SetPadding(0, 8, 0, 16);
		layout.AddView(_walletStatus);

		var refresh = new Button(this) { Text = "Refresh from node" };
		refresh.Click += (_, _) => _ = RefreshWalletAsync();
		layout.AddView(refresh);

		var unlockHeader = Text(this, "\nWallet password", 14f);
		layout.AddView(unlockHeader);

		layout.AddView(Text(
			this,
			"The password encrypts the wallet file (the seed is never stored in plaintext). " +
			"It is asked for again to sign a payment, so it stays only in memory.",
			11f));

		_passwordInput = new EditText(this) { InputType = global::Android.Text.InputTypes.ClassText | global::Android.Text.InputTypes.TextVariationPassword };
		_passwordInput.Hint = "password";
		layout.AddView(_passwordInput);

		var open = new Button(this) { Text = "Unlock / create wallet" };
		open.Click += (_, _) => _ = OpenWalletAsync();
		layout.AddView(open);

		var restore = new Button(this) { Text = "Restore from 12 words" };
		restore.Click += (_, _) => ShowRestoreDialog();
		layout.AddView(restore);

		return Scroll(layout);
	}

	private async Task OpenWalletAsync()
	{
		string password = _passwordInput.Text ?? string.Empty;
		if (password.Length < 8)
		{
			_walletStatus.Text = "Password must be at least 8 characters.";
			return;
		}

		_walletStatus.Text = "Starting Tor and opening the wallet…";
		_password = password;

		using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(6));
		(WalletService? wallet, string? error) = await WalletRuntime.OpenWalletAsync(password, cts.Token).ConfigureAwait(false);

		RunOnUiThread(() =>
		{
			if (wallet is null)
			{
				_walletStatus.Text = error ?? "unknown error";
				Log.Info(LogTag, $"WASABI_WALLET FAIL | {error}");
				return;
			}

			_walletOpen = true;
			_walletStatus.Text = $"open · fingerprint {wallet.Fingerprint} · {WalletRuntime.Config.RedactedDescription}";
			Log.Info(LogTag, $"WASABI_WALLET OK | wallet open, fingerprint {wallet.Fingerprint}");
			_isNodeDirty = false;
			_ = RefreshWalletAsync();
		});
	}

	private bool _isNodeDirty;

	private async Task RefreshWalletAsync()
	{
		if (WalletRuntime.Wallet is not { } wallet)
		{
			_balanceText.Text = "—";
			return;
		}

		try
		{
			WalletBalance balance = await wallet.GetBalanceAsync().ConfigureAwait(false);
			RunOnUiThread(() =>
			{
				_balanceText.Text = $"{balance.Confirmed:0.########} BTC";
				_walletStatus.Text = balance.Detail;
			});
		}
		catch (Exception ex)
		{
			RunOnUiThread(() => _walletStatus.Text = $"could not read the node: {ex.Message}");
		}
	}

	private void ShowRestoreDialog()
	{
		var input = new EditText(this);
		input.Hint = "twelve words, separated by spaces";
		input.SetLines(3);

		new AlertDialog.Builder(this)
			.SetTitle("Restore wallet")
			.SetMessage("Enter the recovery words. They are used to rebuild the same keys the engine derives.")
			.SetView(input)
			.SetPositiveButton("Restore", (_, _) =>
			{
				string words = input.Text ?? string.Empty;
				_walletStatus.Text = words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 12
					? "Restore requires the wallet file to be absent first; delete the wallet in About to start over."
					: "That is not 12 words.";
			})
			.SetNegativeButton("Cancel", (_, _) => { })
			.Show();
	}

	// ---------------------------------------------------------------------------------------
	// Receive
	// ---------------------------------------------------------------------------------------

	private View BuildReceiveScreen()
	{
		var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
		layout.AddView(Text(this, "Receive", 16f));
		layout.AddView(Text(
			this,
			"Addresses come from the genuine Wasabi KeyManager (BIP84, TestNet4/regtest as configured). " +
			"Your node watches them; it never learns a private key.",
			11f));

		_receiveText = new TextView(this) { TextSize = 13f, Text = "(unlock the wallet first)" };
		_receiveText.SetTextIsSelectable(true);
		_receiveText.SetPadding(0, 16, 0, 16);
		layout.AddView(_receiveText);

		var fresh = new Button(this) { Text = "New address" };
		fresh.Click += (_, _) =>
		{
			if (WalletRuntime.Wallet is not { } wallet)
			{
				_receiveText.Text = "unlock the wallet first";
				return;
			}

			string address = wallet.GetReceiveAddress();
			_receiveText.Text = address;
			var clipboard = (ClipboardManager?)GetSystemService(ClipboardService);
			clipboard!.PrimaryClip = ClipData.NewPlainText("address", address);

			// Address is not a secret, but leaving it on the clipboard is a habit worth breaking;
			// the caller is told rather than silently protected.
			Toast.MakeText(this, "Address copied to the clipboard", ToastLength.Short)?.Show();
			Log.Info(LogTag, $"WASABI_RECEIVE OK | fresh address {address}");
		};

		layout.AddView(fresh);
		return Scroll(layout);
	}

	// ---------------------------------------------------------------------------------------
	// Send
	// ---------------------------------------------------------------------------------------

	private View BuildSendScreen()
	{
		var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
		layout.AddView(Text(this, "Send", 16f));
		layout.AddView(Text(
			this,
			"The transaction is built and signed on this device with your keys, then handed to your node " +
			"over Tor. Nothing is sent until you press Broadcast.",
			11f));

		_sendAddress = new EditText(this) { Hint = "destination address" };
		layout.AddView(_sendAddress);

		_sendAmount = new EditText(this) { Hint = "amount in BTC", InputType = global::Android.Text.InputTypes.ClassNumber | global::Android.Text.InputTypes.NumberFlagDecimal };
		layout.AddView(_sendAmount);

		var prepare = new Button(this) { Text = "Prepare (sign locally)" };
		prepare.Click += (_, _) => _ = PrepareSendAsync();
		layout.AddView(prepare);

		_sendStatus = new TextView(this) { TextSize = 11f };
		layout.AddView(_sendStatus);

		var broadcast = new Button(this) { Text = "Broadcast through my node" };
		broadcast.Click += (_, _) => _ = BroadcastAsync();
		layout.AddView(broadcast);

		return Scroll(layout);
	}

	private async Task PrepareSendAsync()
	{
		if (WalletRuntime.Wallet is not { } wallet)
		{
			_sendStatus.Text = "unlock the wallet first";
			return;
		}

		string password = _passwordInput.Text ?? _password;
		if (string.IsNullOrEmpty(password))
		{
			_sendStatus.Text = "enter the wallet password above";
			return;
		}

		if (!decimal.TryParse((_sendAmount.Text ?? "").Replace(',', '.'), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal amount))
		{
			_sendStatus.Text = "amount is not a number";
			return;
		}

		_sendStatus.Text = "building and signing…";

		(SendPreview? preview, string? error) = await wallet
			.PrepareSendAsync(password, _sendAddress.Text ?? "", amount)
			.ConfigureAwait(false);

		RunOnUiThread(() =>
		{
			_preparedSend = preview;
			_sendStatus.Text = preview is null
				? $"error: {error}"
				: $"ready to broadcast\n\n to      {preview.ToAddress}\n amount  {preview.AmountBtc:0.########} BTC\n fee     {preview.FeeBtc:0.########} BTC\n total   {preview.TotalBtc:0.########} BTC";

			if (preview is not null)
			{
				Log.Info(LogTag, $"WASABI_SEND OK | transaction signed locally, fee {preview.FeeBtc} BTC");
			}
		});
	}

	private async Task BroadcastAsync()
	{
		if (WalletRuntime.Wallet is not { } wallet || _preparedSend is null)
		{
			_sendStatus.Text = "prepare a transaction first";
			return;
		}

		SendResult result = await wallet.BroadcastAsync(_preparedSend).ConfigureAwait(false);
		RunOnUiThread(() =>
		{
			_sendStatus.Text = result.Detail;
			Log.Info(LogTag, result.Ok
				? $"WASABI_BROADCAST OK | {result.TxId}"
				: $"WASABI_BROADCAST FAIL | {result.Detail}");
			_preparedSend = null;
			_ = RefreshWalletAsync();
		});
	}

	// ---------------------------------------------------------------------------------------
	// Activity (from the node)
	// ---------------------------------------------------------------------------------------

	private View BuildActivityScreen()
	{
		var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
		layout.AddView(Text(this, "Activity", 16f));
		layout.AddView(Text(this, "Read from your node's view of this wallet. No third-party explorer is contacted.", 11f));

		_activityText = new TextView(this) { TextSize = 11f, Text = "(unlock the wallet first)" };
		_activityText.SetTextIsSelectable(true);
		layout.AddView(_activityText);

		var load = new Button(this) { Text = "Load from node" };
		load.Click += (_, _) => _ = LoadActivityAsync();
		layout.AddView(load);

		return Scroll(layout);
	}

	private async Task LoadActivityAsync()
	{
		if (WalletRuntime.Wallet is not { } wallet)
		{
			_activityText.Text = "unlock the wallet first";
			return;
		}

		try
		{
			WalletBalance balance = await wallet.GetBalanceAsync().ConfigureAwait(false);
			RunOnUiThread(() => _activityText.Text = balance.Detail);
		}
		catch (Exception ex)
		{
			RunOnUiThread(() => _activityText.Text = $"error: {ex.Message}");
		}
	}

	// ---------------------------------------------------------------------------------------
	// Node settings
	// ---------------------------------------------------------------------------------------

	private View BuildNodeScreen()
	{
		var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
		layout.AddView(Text(this, "Bitcoin node", 16f));
		layout.AddView(Text(
			this,
			"Your own Bitcoin Core node is the only backend. It is reached through Tor, so a clearnet " +
			"host is fine — the exit node talks to it, never your phone. The node keeps a watch-only " +
			"wallet for these keys; it never receives a private key.",
			11f));

		_networkSpinner = new Spinner(this);
		var networks = new[] { "TestNet4", "TestNet", "RegTest", "MainNet" };
		_networkSpinner.Adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerItem, networks);
		int index = Array.IndexOf(networks, WalletRuntime.Config.Network);
		_networkSpinner.SetSelection(index >= 0 ? index : 0);
		layout.AddView(_networkSpinner);

		_nodeHost = new EditText(this) { Hint = "host or .onion address" };
		_nodeHost.Text = WalletRuntime.Config.NodeHost;
		layout.AddView(_nodeHost);

		_nodePort = new EditText(this) { Hint = "RPC port", InputType = global::Android.Text.InputTypes.ClassNumber };
		_nodePort.Text = WalletRuntime.Config.NodePort.ToString();
		layout.AddView(_nodePort);

		_nodeCredential = new EditText(this) { Hint = "user:password or __cookie__:value", InputType = global::Android.Text.InputTypes.ClassText | global::Android.Text.InputTypes.TextVariationPassword };
		_nodeCredential.Text = WalletRuntime.Config.NodeCredential;
		layout.AddView(_nodeCredential);

		_nodeStatus = new TextView(this) { TextSize = 11f, Text = WalletRuntime.Config.RedactedDescription };
		layout.AddView(_nodeStatus);

		var save = new Button(this) { Text = "Save and test connection" };
		save.Click += (_, _) => _ = SaveAndTestNodeAsync();
		layout.AddView(save);

		return Scroll(layout);
	}

	private async Task SaveAndTestNodeAsync()
	{
		string networkName = _networkSpinner.SelectedItem?.ToString() ?? "TestNet4";
		var config = WalletRuntime.Config with
		{
			Network = networkName,
			NodeHost = (_nodeHost.Text ?? "").Trim(),
			NodePort = int.TryParse(_nodePort.Text, out int port) ? port : AppConfig.DefaultPortFor(networkName),
			NodeCredential = (_nodeCredential.Text ?? "").Trim(),
		};

		WalletRuntime.UpdateConfig(this, config);
		WalletRuntime.CloseWallet();
		_walletOpen = false;
		_isNodeDirty = true;

		_nodeStatus.Text = "saved. Starting Tor and testing the node…";

		if (WalletRuntime.Tor is null)
		{
			_nodeStatus.Text = "runtime not initialised";
			return;
		}

		using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(6));
		TorStartResult tor = await WalletRuntime.EnsureTorAsync(cts.Token).ConfigureAwait(false);
		if (!tor.Ok)
		{
			RunOnUiThread(() => _nodeStatus.Text = $"Tor is down, so the node cannot be tested: {tor.Detail}");
			return;
		}

		try
		{
			using var node = new NodeRpcClient(
				new NodeEndpoint { Host = config.NodeHost, Port = config.NodePort, Credential = config.NodeCredential },
				WalletRuntime.NetworkFor(config.Network),
				WalletRuntime.Tor.Gate,
				WalletRuntime.Tor.SocksProxyUri,
				config.NodeWalletName);

			long height = await node.GetBlockCountAsync().ConfigureAwait(false);
			NodeFeeEstimate fee = await node.EstimateFeeAsync().ConfigureAwait(false);

			RunOnUiThread(() => _nodeStatus.Text = $"node reachable over Tor · height {height}\n{fee.Detail}");
			Log.Info(LogTag, $"WASABI_NODE OK | node reachable over Tor, height {height}");
		}
		catch (Exception ex)
		{
			RunOnUiThread(() => _nodeStatus.Text = $"could not reach the node: {ex.Message}");
			Log.Info(LogTag, $"WASABI_NODE FAIL | {ex.Message}");
		}
	}

	// ---------------------------------------------------------------------------------------
	// Tor
	// ---------------------------------------------------------------------------------------

	private View BuildTorScreen()
	{
		var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
		layout.AddView(Text(this, "Tor", 16f));

		var detail = new TextView(this) { TextSize = 11f };
		detail.Text =
			$"gate state   : {WalletRuntime.Tor?.Gate.State}\n" +
			$"socks        : {WalletRuntime.Tor?.SocksProxyUri}\n" +
			$"libtor.so    : {WalletRuntime.Tor?.TorBinaryPath ?? "(not packaged)"}\n" +
			$"transport    : {WalletRuntime.Tor?.TransportBinaryPath ?? "(not packaged)"}\n" +
			$"data dir     : {WalletRuntime.Tor?.DataDirectory}\n" +
			$"last detail  : {WalletRuntime.LastTorDetail ?? "(none yet)"}\n";

		layout.AddView(detail);

		var restart = new Button(this) { Text = "Restart Tor" };
		restart.Click += (_, _) =>
		{
			WalletRuntime.Tor?.Stop();
			StartTorService();
			Toast.MakeText(this, "Restarting Tor…", ToastLength.Short)?.Show();
		};

		layout.AddView(restart);

		layout.AddView(Text(
			this,
			"\nEvery outbound connection in this app goes through the SOCKS5 port above. If the gate is " +
			"closed, the app makes no network connection at all.",
			11f));

		return Scroll(layout);
	}

	// ---------------------------------------------------------------------------------------
	// Bridges
	// ---------------------------------------------------------------------------------------

	private View BuildBridgesScreen()
	{
		var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
		layout.AddView(Text(this, "Tor bridges (obfs4)", 16f));
		layout.AddView(Text(
			this,
			"Without bridges, your network can tell that this app speaks Tor. With an obfs4 bridge the " +
			"connection no longer looks like Tor on the wire. It does not make you invisible — see " +
			"docs/06. Get bridge lines from bridges.torproject.org or bridges@torproject.org.",
			11f));

		_useBridges = new CheckBox(this) { Text = "Use bridges (obfs4)" };
		_useBridges.Checked = WalletRuntime.Bridges.UseBridges;
		layout.AddView(_useBridges);

		_bridgeInput = new EditText(this) { TextSize = 11f };
		_bridgeInput.Hint = "obfs4 <ip>:<port> <fingerprint> cert=<...> iat-mode=0";
		_bridgeInput.SetLines(3);
		_bridgeInput.Text = string.Join("\n", WalletRuntime.Bridges.BridgeLines);
		layout.AddView(_bridgeInput);

		_bridgeState = new TextView(this) { TextSize = 11f };
		_bridgeState.Text = $"mode: {WalletRuntime.Bridges.Describe()} · transport packaged: {(WalletRuntime.Tor?.HasTransport == true ? "yes" : "no")}";
		layout.AddView(_bridgeState);

		var save = new Button(this) { Text = "Save bridges and restart Tor" };
		save.Click += (_, _) =>
		{
			var options = new BridgeOptions
			{
				UseBridges = _useBridges.Checked,
				BridgeLines = (_bridgeInput.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
			};

			WalletRuntime.UpdateBridges(this, options);
			_bridgeState.Text = $"mode: {options.Describe()}";
			WalletRuntime.Tor?.Stop();
			StartTorService();
			Toast.MakeText(this, "Bridges saved. Tor restarting.", ToastLength.Long)?.Show();
		};

		layout.AddView(save);
		return Scroll(layout);
	}

	// ---------------------------------------------------------------------------------------
	// Privacy diagnostics
	// ---------------------------------------------------------------------------------------

	private View BuildPrivacyScreen()
	{
		var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
		layout.AddView(Text(this, "Privacy diagnostics", 16f));

		_privacyText = new TextView(this) { TextSize = 11f, Text = "running…" };
		_privacyText.SetTextIsSelectable(true);
		layout.AddView(_privacyText);

		var rerun = new Button(this) { Text = "Re-run diagnostics" };
		rerun.Click += (_, _) => RunDiagnostics();
		layout.AddView(rerun);

		return Scroll(layout);
	}

	private void RunDiagnostics()
	{
		_ = Task.Run(async () =>
		{
			var report = new StringBuilder();

			EngineSelfTest.Result wallet = EngineSelfTest.RunOfflineWalletTest();
			report.AppendLine("── Engine (offline, no network) ──");
			report.AppendLine(EngineSelfTest.Format(wallet.Lines));
			Log.Info(LogTag, EngineSelfTest.ToMarker(wallet));

			TorSupervisor? supervisor = WalletRuntime.Tor;
			if (supervisor is null)
			{
				RunOnUiThread(() => _privacyText.Text = report + "\nruntime not initialised");
				return;
			}

			TransportProbeResult transport = await supervisor.ProbeTransportAsync(CancellationToken.None).ConfigureAwait(false);
			Log.Info(LogTag, transport.Ok
				? $"WASABI_PT OK | {transport.Detail} | bridges: {WalletRuntime.Bridges.Describe()}"
				: $"WASABI_PT SKIP | {transport.Detail}");

			TorStartResult tor;
			try
			{
				using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(6));
				tor = await WalletRuntime.EnsureTorAsync(cts.Token).ConfigureAwait(false);
			}
			catch (System.OperationCanceledException)
			{
				tor = new TorStartResult(false, supervisor.Gate.State, null, "cancelled", supervisor.TorBinaryPath);
			}

			report.AppendLine("── Embedded Tor ──");
			report.AppendLine($"gate state        : {tor.State}");
			report.AppendLine($"libtor.so         : {tor.BinaryPath ?? "(not packaged)"}");
			report.AppendLine($"tor pid           : {supervisor.TorPid}");
			report.AppendLine($"exit ip           : {tor.ExitIp ?? "(not verified)"}");
			report.AppendLine($"detail            : {tor.Detail}");
			report.AppendLine($"bridge mode       : {WalletRuntime.Bridges.Describe()}");
			report.AppendLine($"obfs4 transport   : {transport.Detail}");

			Log.Info(LogTag, tor.Ok
				? $"WASABI_TOR OK | SOCKS5 up and exit verified as Tor ({tor.ExitIp}) [{WalletRuntime.Bridges.Describe()}]"
				: $"WASABI_TOR FAIL | {tor.Detail}");

			bool gateOpen = supervisor.Gate.State == TorGateState.Connected;
			bool policyOk;
			string policyDetail;

			try
			{
				using HttpClient client = Socks5HttpClientFactory
					.Create(TorMode.Enabled, supervisor.SocksProxyUri, supervisor.Gate)
					.CreateClient("policy-probe");

				policyOk = gateOpen;
				policyDetail = gateOpen
					? "transport allowed — Tor is connected and verified"
					: "DEFECT: transport was created while Tor was unavailable";
			}
			catch (ClearnetBlockedException)
			{
				policyOk = !gateOpen;
				policyDetail = "transport refused while Tor is unavailable — fail-closed";
			}

			report.AppendLine("── Policy ──");
			report.AppendLine($"clearnet blocked  : {policyDetail}");
			report.AppendLine($"node configured   : {WalletRuntime.Config.RedactedDescription}");

			Log.Info(LogTag, policyOk
				? $"WASABI_POLICY OK | gate state and transport creation agree"
				: $"WASABI_POLICY FAIL | gate {(gateOpen ? "open" : "closed")} but policy disagreed");

			RunOnUiThread(() =>
			{
				_privacyText.Text = report.ToString();
				RenderStatus();
			});
		});
	}

	// ---------------------------------------------------------------------------------------
	// CoinJoin
	// ---------------------------------------------------------------------------------------

	private View BuildCoinJoinScreen()
	{
		var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
		layout.AddView(Text(this, "CoinJoin", 16f));

		_coinjoinText = new TextView(this) { TextSize = 11f };
		_coinjoinText.Text =
			"Not available in this build, and the app will not pretend otherwise.\n\n" +
			"CoinJoin needs a WabiSabi coordinator: a service that runs the rounds, issues credentials " +
			"and signs the resulting transaction. The genuine WabiSabi client code is present in the " +
			"engine (WalletWasabi.WabiSabi.Client), but there is no coordinator configured, no round " +
			"to join, and no way to verify a round end-to-end in this build.\n\n" +
			"What a coordinator would require before this screen can do anything real:\n" +
			"  · a coordinator endpoint you have chosen and trust,\n" +
			"  · Alice/Bob client plumbing over separate Tor streams,\n" +
			"  · round-state recovery so a killed process does not strand funds,\n" +
			"  · a full round executed and verified on signet or regtest.\n\n" +
			"It would be trivial to draw a progress bar and a \"CoinJoin running\" label here. That is " +
			"exactly what this port will not do.";

		layout.AddView(_coinjoinText);
		return Scroll(layout);
	}

	// ---------------------------------------------------------------------------------------
	// About
	// ---------------------------------------------------------------------------------------

	private View BuildAboutScreen()
	{
		var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
		layout.AddView(Text(this, "About this build", 16f));

		string commit = typeof(MainActivity).Assembly.GetName().Version?.ToString() ?? "?";
		layout.AddView(Text(
			this,
			$"Engine      : {typeof(WalletWasabi.Blockchain.Keys.KeyManager).Assembly.GetName().Name} " +
			$"v{typeof(WalletWasabi.Blockchain.Keys.KeyManager).Assembly.GetName().Version}\n" +
			$"App version : {commit}\n" +
			$"Tor         : embedded, built from torproject.org sources in CI\n" +
			$"obfs4       : lyrebird, built from source\n" +
			$"Backend     : your own Bitcoin Core node, over Tor\n" +
			$"Upstream    : github.com/WalletWasabi/WalletWasabi\n\n" +
			"This is a development build signed with a throwaway key. Do not use it with real funds.",
			11f));

		return Scroll(layout);
	}

	// ---------------------------------------------------------------------------------------

	private void RenderStatus()
	{
		if (_statusChip is null || WalletRuntime.Tor is null)
		{
			return;
		}

		TorGateState state = WalletRuntime.Tor.Gate.State;
		_statusChip.Text = state switch
		{
			TorGateState.Connected => "Tor: connected and verified — all traffic proxied",
			TorGateState.Starting => "Tor: starting…",
			_ => "Tor: unavailable — all network activity paused",
		};
	}
}
