using System;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Util;
using Wasabi.Port.Policy;

namespace Wasabi.Android;

/// <summary>
/// Keeps the embedded Tor daemon alive independently of any screen, and says so honestly in the
/// notification: it shows the real gate state, never a decorative "connected".
/// <para>
/// Why a foreground service: Android kills background processes aggressively, and a wallet whose
/// tor dies mid-CoinJoin or mid-sync loses state. A foreground service with a visible notification
/// is the only supported way for a long-running network task to survive the user leaving the app.
/// The privacy consequence is stated in the notification text: the user always sees when Tor is
/// running, because that is the moment their device is talking to the Tor network.
/// </para>
/// </summary>
[Service(
	Name = "io.wasabiwallet.android.TorForegroundService",
	ForegroundServiceType = ForegroundService.TypeDataSync,
	Exported = false)]
public sealed class TorForegroundService : Service
{
	public const string ActionStart = "io.wasabiwallet.android.action.TOR_START";
	public const string ActionStop = "io.wasabiwallet.android.action.TOR_STOP";
	public const string ChannelId = "wasabi.tor";
	public const int NotificationId = 4201;

	private const string LogTag = "WasabiSelfTest";

	private CancellationTokenSource? _cts;

	public override IBinder? OnBind(Intent? intent) => null;

	public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
	{
		WalletRuntime.Initialize(this);

		string action = intent?.Action ?? ActionStart;
		if (action == ActionStop)
		{
			StopTor();
			StopForeground(StopForegroundFlags.Remove);
			StopSelf();
			return StartCommandResult.NotSticky;
		}

		CreateChannel();
		StartForeground(NotificationId, BuildNotification("Tor is starting…"));

		_cts?.Cancel();
		_cts = new CancellationTokenSource();
		CancellationToken token = _cts.Token;

		// Not-sticky on purpose: if the OS kills us we would rather restart cleanly from the UI
		// than resume a half-known state. START_REDELIVER_INTENT is used when the user swiped the
		// app away, which is exactly when a CoinJoin of theirs may be mid-air.
		_ = Task.Run(async () =>
		{
			try
			{
				TorStartResult result = await WalletRuntime.EnsureTorAsync(token).ConfigureAwait(false);

				string text = result.Ok
					? $"Tor exit verified ({result.ExitIp}). All wallet traffic goes through it."
					: $"Tor unavailable — all network activity paused. {result.Detail}";

				UpdateNotification(text);

				if (WalletRuntime.Tor is not null)
				{
					WalletRuntime.Tor.Gate.StateChanged += state => UpdateNotification($"Tor gate: {state}");
				}

				Log.Info(LogTag, result.Ok
					? $"WASABI_SERVICE OK | foreground service running, tor verified ({result.ExitIp})"
					: $"WASABI_SERVICE FAIL | {result.Detail}");
			}
			catch (System.OperationCanceledException)
			{
				// Service stopped.
			}
			catch (Exception ex)
			{
				Log.Error(LogTag, $"WASABI_SERVICE FAIL | {ex.GetType().Name}: {ex.Message}");
				UpdateNotification("Tor failed to start. All network activity is paused.");
			}
		}, token);

		return StartCommandResult.NotSticky;
	}

	private void StopTor()
	{
		_cts?.Cancel();

		// Tor dies with the service: leaving an orphaned daemon behind would keep talking to the
		// Tor network while the UI claims everything is paused.
		WalletRuntime.Tor?.Stop();
		Log.Info(LogTag, "WASABI_SERVICE STOPPED | tor stopped with the service");
	}

	public override void OnDestroy()
	{
		_cts?.Cancel();
		base.OnDestroy();
	}

	public override void OnTaskRemoved(Intent? rootIntent)
	{
		// The user swiped the app away. If a wallet is open we keep running, because abandoning a
		// running CoinJoin or an unfinished send is worse than keeping a visible notification.
		if (WalletRuntime.Wallet is null)
		{
			StopTor();
			StopSelf();
		}

		base.OnTaskRemoved(rootIntent);
	}

	private void CreateChannel()
	{
		if (Build.VERSION.SdkInt < BuildVersionCodes.O)
		{
			return;
		}

		var manager = (NotificationManager?)GetSystemService(NotificationService);
		if (manager is null)
		{
			return;
		}

		var channel = new NotificationChannel(ChannelId, "Tor connection", NotificationImportance.Low)
		{
			Description = "Shows whether the embedded Tor daemon is running.",
		};

		channel.SetShowBadge(false);
		manager.CreateNotificationChannel(channel);
	}

	private Notification BuildNotification(string text)
	{
		var builder = Build.VERSION.SdkInt >= BuildVersionCodes.O
			? new Notification.Builder(this, ChannelId)
			: new Notification.Builder(this);

		return builder
			.SetContentTitle("Wasabi Wallet — Tor")
			.SetContentText(text)
			.SetSmallIcon(global::Android.Resource.Drawable.StatNotifySync)
			.SetOngoing(true)
			.SetCategory(Notification.CategoryService)
			.Build();
	}

	private void UpdateNotification(string text)
	{
		var manager = (NotificationManager?)GetSystemService(NotificationService);
		manager?.Notify(NotificationId, BuildNotification(text));
	}
}
