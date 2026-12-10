using Android.App;

// Permission surface: the minimum needed for a Tor-only Bitcoin wallet.
// No location, contacts, phone, SMS, Bluetooth, storage, or advertising-ID access.
[assembly: UsesPermission(Android.Manifest.Permission.Internet)]
[assembly: UsesPermission(Android.Manifest.Permission.AccessNetworkState)]

// The wallet must keep Tor alive while the user is elsewhere (a send in flight, a CoinJoin round).
// A foreground service is the only supported way to do that, and it is visible to the user by
// design: the notification states whether Tor is actually running.
[assembly: UsesPermission(Android.Manifest.Permission.ForegroundService)]
[assembly: UsesPermission(Android.Manifest.Permission.ForegroundServiceDataSync)]
[assembly: UsesPermission("android.permission.POST_NOTIFICATIONS")]

// Privacy hardening baked into the generated manifest:
//  - allowBackup=false          : wallet files never leave the device via cloud backup
//  - usesCleartextTraffic=false : the OS itself blocks cleartext HTTP
//
//  - icon/roundIcon     : the genuine upstream Wasabi artwork, generated from
//                         Contrib/Assets/WasabiLogo256.png by scripts/make-launcher-icon.py.
//                         Adaptive (API 26+), themed/monochrome (API 33+), and legacy bitmaps for
//                         older devices. v0.5.0 shipped with no icon attribute at all, so Android
//                         showed its generic placeholder.
[assembly: Application(
    AllowBackup = false,
    UsesCleartextTraffic = false,
    Label = "Wasabi Wallet",
    Icon = "@mipmap/ic_launcher",
    RoundIcon = "@mipmap/ic_launcher_round")]
