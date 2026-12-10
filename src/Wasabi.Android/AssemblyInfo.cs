using Android.App;

// Permission surface: the minimum needed for a Tor-only Bitcoin wallet.
// No location, contacts, phone, SMS, Bluetooth, storage, or advertising-ID access.
[assembly: UsesPermission(Android.Manifest.Permission.Internet)]
[assembly: UsesPermission(Android.Manifest.Permission.AccessNetworkState)]

// Privacy hardening baked into the generated manifest:
//  - allowBackup=false          : wallet files never leave the device via cloud backup
//  - usesCleartextTraffic=false : the OS itself blocks cleartext HTTP
[assembly: Application(AllowBackup = false, UsesCleartextTraffic = false, Label = "Wasabi Wallet")]
