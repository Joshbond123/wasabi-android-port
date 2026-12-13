using System;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Util;
using Wasabi.Port.Policy;

namespace Wasabi.Android;

/// <summary>
/// Keeps Tor alive while the app is not in the foreground.
/// <para>
/// Android kills background processes whenever it likes, and a wallet that silently loses its Tor
/// circuit is a wallet that has stopped being private. A foreground service with a persistent
/// notification is the platform's sanctioned way to say "this is running and the user knows".
/// The service owns the <see cref="TorSupervisor"/>; activities observe its state.
/// </para>
/// <para>
/// The notification never claims a state we have not verified: it says "connecting" until the
/// exit check passes, and "paused" if the gate closes.
/// </para>
/// </summary>
[Service(Exported = false, ForegroundServiceType = global::Android.Content.PM.ForegroundService.TypeDataSync)]
public sealed class TorForegroundService : Service
{
	public const string ChannelId = "wasabi.tor";
	public const int NotificationId = 4711;
	public const string ActionStart = "io.wasabiwallet.android.action.START_TOR";
	public const string ActionStop = "io.wasabiwallet.android.action.STOP_TOR";

	private const string LogTag = "WasabiTorService";

	/// <summary>The running instance, so the UI can read the live gate instead of guessing.</summary>
	public static TorForegroundService? Instance { get; private set; }

	private static readonly object SupervisorLock = new();
	private static TorSupervisor? _sharedSupervisor;

	public static TorSupervisor? SharedTor => _sharedSupervisor;

	/// <summary>The activity and service must observe the same Tor process and gate.</summary>
	public static TorSupervisor GetOrCreateSupervisor(Context context)
	{
		lock (SupervisorLock)
		{
			return _sharedSupervisor ??= new TorSupervisor(context.ApplicationContext ?? context);
		}
	}

	private TorSupervisor? _supervisor;
	private CancellationTokenSource? _cts;

	public override void OnCreate()
	{
		base.OnCreate();
		Instance = this;
		CreateChannel();
	}

	public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
	{
		string? action = intent?.Action;

		if (action == ActionStop)
		{
			StopTor();
			StopForeground(StopForegroundFlags.Remove);
			StopSelf();
			return StartCommandResult.NotSticky;
		}

		StartForeground(NotificationId, BuildNotification("Tor: connecting…", "Verifying the Tor exit before any wallet traffic"));

		if (_supervisor is null)
		{
			_supervisor = GetOrCreateSupervisor(this);
			_supervisor.Bridges = BridgeSettingsStore.Load(this);
			_supervisor.Gate.StateChanged += OnGateStateChanged;
			_cts = new CancellationTokenSource();

			_ = Task.Run(async () =>
			{
			TorStartResult result = await _supervisor.StartAsync(_cts.Token).ConfigureAwait(false);
				Log.Info(LogTag, result.Ok
					? $"WASABI_SERVICE OK | tor running, exit verified as Tor ({result.ExitIp})"
					: $"WASABI_SERVICE FAIL | {result.Detail}");
			});
		}

		// Not sticky: if the process dies, restarting Tor without the user's screen is worse than
		// letting the app restart it deliberately on next launch.
		return StartCommandResult.NotSticky;
	}

	public override IBinder? OnBind(Intent? intent) => null;

	public override void OnDestroy()
	{
		StopTor();
		Instance = null;
		base.OnDestroy();
	}

	private void StopTor()
	{
		try
		{
			_cts?.Cancel();
		}
		catch (Exception)
		{
			// Cancellation races are not interesting.
		}

		if (_supervisor is not null)
		{
			_supervisor.Gate.StateChanged -= OnGateStateChanged;
			_supervisor.Stop();
		}
	}

	private void OnGateStateChanged(TorGateState state)
	{
		(string title, string text) = state switch
		{
			TorGateState.Connected => ("Tor: connected", "All wallet traffic goes through a verified Tor circuit"),
			TorGateState.Starting => ("Tor: connecting…", "Bootstrapping and verifying the exit node"),
			TorGateState.Unavailable => ("Tor: paused", "Tor connection unavailable. All network activity has been paused to protect your privacy."),
			_ => ("Tor: idle", "Tor is not running"),
		};

		using var manager = (NotificationManager?)GetSystemService(NotificationService);
		manager?.Notify(NotificationId, BuildNotification(title, text));
	}

	private void CreateChannel()
	{
		if (Build.VERSION.SdkInt < BuildVersionCodes.O)
		{
			return;
		}

		using var manager = (NotificationManager?)GetSystemService(NotificationService);
		var channel = new NotificationChannel(ChannelId, "Tor connection", NotificationImportance.Low)
		{
			Description = "Shows whether the embedded Tor client is connected.",
		};

		// No sound, no vibration, not shown on the lock screen: the notification is a status
		// indicator and a legal requirement for a foreground service, not an attention request.
		channel.SetSound(null, null);
		channel.EnableVibration(false);
		channel.SetShowBadge(false);
		channel.LockscreenVisibility = NotificationVisibility.Private;
		manager?.CreateNotificationChannel(channel);
	}

	private Notification? BuildNotification(string title, string text)
	{
		var builder = Build.VERSION.SdkInt >= BuildVersionCodes.O
			? new Notification.Builder(this, ChannelId)
			: new Notification.Builder(this);

		Intent open = new Intent(this, typeof(MainActivity));
		PendingIntent? pending = PendingIntent.GetActivity(this, 0, open, PendingIntentFlags.Immutable);

		return builder
			.SetContentTitle(title)
			.SetContentText(text)
			.SetSmallIcon(global::Android.Resource.Drawable.IcDialogInfo)
			.SetOngoing(true)
			.SetCategory(Notification.CategoryService)
			.SetVisibility(NotificationVisibility.Private)
			.SetContentIntent(pending)
			.Build();
	}
}
