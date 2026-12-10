# Android Port Architecture

**Phase 2 deliverable** — decisions, seams, and the work that remains, all grounded in the
audit (`01-upstream-audit.md`). Items marked **[VERIFIED]** were executed in this sandbox;
items marked **[DESIGN]** are engineering decisions not yet built; nothing here is claimed to
run on a device.

## 1. Target architecture

```
┌──────────────────────────────────────────────────────────────────────┐
│ Wasabi.Android (net11.0-android, arm64-v8a)                          │
│                                                                      │
│  MainActivity / ForegroundService (Android lifecycle, notifications) │
│  UI: Avalonia.Android  OR  Compose/Maui shell                        │
│        │                                                             │
│        ▼                                                            │
│  WalletWasabi.Client  (verbatim upstream: Global, Bootstrap, Config, │
│                        StatusContainer, WalletManager wiring)         │
│        │                                                             │
│        ▼                                                            │
│  WalletWasabi        (verbatim upstream ENGINE: 505 files)           │
│   ├ Blockchain/  Wallets/  Crypto/  WabiSabi/  CoinJoin/  Storages/  │
│   ├ Tor/Control   (unchanged: cookie auth, bootstrap, bridges)       │
│   └ WebClients/   (unchanged OnionHttpClientFactory, SOCKS5)          │
│                                                                      │
│  Wasabi.Port.Policy  ← small new layer, all additive:                │
│   ├ TorGate                    fail-closed authority                 │
│   ├ FailClosedHttpClientFactory  replaces Global.BuildHttpClientFactory│
│   ├ BitcoinRpcTransportPolicy  closes the non-.onion RPC leak         │
│   └ AndroidTorBinaryProvisioner  libtor.so / W^X rules               │
│                                                                      │
│  Wasabi.Android.Tor                                                  │
│   ├ AndroidTorProcessManager : TorProcessManager (StartProcess hook)  │
│   └ jniLibs/arm64-v8a/libtor.so  (statically linked Tor)             │
└──────────────────────────────────────────────────────────────────────┘
```

Design rule: **no wallet, Bitcoin, crypto or WabiSabi logic is reimplemented.** New code is
confined to *hosting* and *policy*. The policy project references `WalletWasabi.csproj`
directly, so upstream API drift becomes a build error instead of a silent fork. **[VERIFIED]**

## 2. Blocker: Tor on Android

### 2.1 Why upstream's approach cannot be used

`TorProcessManager.StartProcess` does:

```csharp
new ProcessStartInfo {
    FileName = settings.TorBinaryFilePath,     // .../BundledApps/Binaries/linux-arm64/Tor/tor
    WorkingDirectory = settings.TorBinaryDir,
}
// + env LD_LIBRARY_PATH = settings.TorBinaryDir
```

On Android this fails three ways:

1. **W^X (Android 10 / API 29+)**: `execve()` on a file in the app's writable data directory is
   blocked by SELinux. Only `ApplicationInfo.nativeLibraryDir` is executable.
2. **Packaging**: only `jniLibs/<abi>/lib*.so` entries are extracted to `nativeLibraryDir`. A
   file named `tor` never appears there; it must be shipped as **`libtor.so`**.
3. **Loader**: `LD_LIBRARY_PATH` is not honoured for app-private paths the way desktop Linux
   does, so tor's `libevent`/`libssl`/`libcrypto` must be **statically linked** into the binary.

Also `BundledAppHelpers.GetBinaryFolder()` throws `NotSupportedException("Operating system is
not supported.")` for anything that is not Windows/Linux/OSX, and there is no `android-arm64`
binary folder upstream at all.

### 2.2 Options considered

| Option | Assessment |
|---|---|
| **A. Bundled statically-linked `tor` as `jniLibs/arm64-v8a/libtor.so`** | **Recommended.** Reuses 100 % of upstream `TorManager`/`TorControlClient`/bootstrap/bridge logic — only the process-launch path changes, via the `virtual StartProcess` seam. Tor's own man page and control protocol are unchanged. Requires a reproducible static tor build for `aarch64-linux-android` (Debian/torproject sources + NDK toolchain, `--disable-asciidoc --disable-html-manual --disable-system-torrc`, static OpenSSL/libevent). |
| B. **Arti (Rust Tor)** | Attractive long-term (Tor Project's supported direction, has `arti-client` + Android support), but there is **no C# binding** and no ABI for `TorControlClient`. Using it means writing an FFI/JNI bridge and abandoning upstream's control-port logic (bridges, `TAKEOWNERSHIP`, `STATUS_CLIENT` bootstrap). Higher risk, larger deviation, more code to audit. Revisit only if static tor builds become unavailable. |
| C. **Orbot / external SOCKS** | Explicitly excluded by the requirements (no user-installed Orbot, no manual proxy). Also cannot guarantee fail-closed semantics. |
| D. **VPNService-based Tor** | Requires `BIND_VPN_SERVICE`, a persistent VPN key icon, and captures *all* device traffic — a privacy and UX regression, and not "embedded Tor". Rejected. |

### 2.3 Adaptation code (the only change to Tor hosting)

```csharp
// Wasabi.Android.Tor/AndroidTorProcessManager.cs   [DESIGN — not compiled here]
public sealed class AndroidTorProcessManager(EventBus eventBus, string nativeLibraryDir, string filesDir)
    : TorProcessManager(eventBus)
{
    // Base ctor takes EventBus; StartProcess is virtual upstream — this is the intended seam.
    public override Process StartProcess(TorSettings settings, string arguments)
    {
        string binary = AndroidTorBinaryProvisioner.ValidateBinary(nativeLibraryDir, filesDir); // libtor.so
        var psi = new ProcessStartInfo {
            FileName  = binary,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow  = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = settings.TorDataDir,   // <= writable, unlike desktop's binary dir
        };
        // No LD_LIBRARY_PATH: statically linked.
        var process = new Process { StartInfo = psi };
        process.StartWithExceptionLogging();
        return process;
    }
}
```

Everything else (SOCKS5 `37150`, control `37151`, cookie auth, `TakeOwnershipAsync`,
`WaitForBootstrapAsync`, `Bridges`, `PluggableTransports`) is untouched upstream code.

### 2.4 Pluggable transports (obfs4 / snowflake)

Doable but a *second* packaging problem, and the honest limits must reach the UI:

- Tor launches PTs via `ClientTransportPlugin obfs4 exec /path/to/obfs4proxy`. Those binaries
  must also live in `nativeLibraryDir` (so `libobfs4proxy.so`), be statically linked, and be
  executable there. Snowflake ships as a Go binary (`snowflake-client`) built for
  `android/arm64` — same treatment, and it needs its own working directory + a way to reach
  the broker (through Tor or directly — a real leak surface to reason about).
- `TorSettings.TorTransportPluginsDir` already exists and upstream already diffs running
  bridges against requested bridges, so the *config plumbing* is free; the *binaries* are the work.
- Correct claim for the UI: bridges make Tor **harder to classify**, they do **not** make it
  undetectable. The strings must say exactly that (requirement 4 limitation).

## 3. Fail-closed networking (Phase 6) — implemented and tested

Two upstream behaviours must be removed, both in `WalletWasabi.Client/Global.cs`:

```csharp
// BEFORE (upstream), Global.cs:340-343
private HttpClientFactory BuildHttpClientFactory(HttpClientHandlerConfiguration? config = null) =>
    Config.UseTor != TorMode.Disabled
        ? new OnionHttpClientFactory(TorSettings.SocksEndpoint.ToUri("socks5"), config)
        : new HttpClientFactory(config);            // ← direct clearnet transport

// AFTER (mobile)
private HttpClientFactory BuildHttpClientFactory(HttpClientHandlerConfiguration? config = null) =>
    FailClosedHttpClientFactory.Create(Config.UseTor, TorSettings.SocksEndpoint.ToUri("socks5"), _torGate);
```

```csharp
// BEFORE (upstream), Global.cs:317-338 — RPC proxied only for .onion
internalRpcClient = new RPCClient(credentials, bitcoinRpcUri, Network);
if (bitcoinRpcUri.DnsSafeHost.EndsWith(".onion", StringComparison.OrdinalIgnoreCase))
    internalRpcClient.HttpClient = ExternalSourcesHttpClientFactory.CreateClient("long-live-rpc-connection");

// AFTER (mobile)
RpcTransportDecision decision = BitcoinRpcTransportPolicy.Decide(bitcoinRpcUri, out string reason);
if (decision == RpcTransportDecision.Rejected) { /* surface error in UI, do not connect */ }
internalRpcClient = new RPCClient(credentials, bitcoinRpcUri, Network);
internalRpcClient.HttpClient = ExternalSourcesHttpClientFactory.CreateClient("long-live-rpc-connection");
// unconditional: always the guarded SOCKS5 client, never NBitcoin's default handler
```

Additional enforcement points (the "audit for proxy bypass" requirement):

| Surface | Enforcement |
|---|---|
| HTTP (all 8 consumers) | `FailClosedHttpClientFactory` (gate + upstream SOCKS5 handler) **[VERIFIED]** |
| Bitcoin Core RPC | `BitcoinRpcTransportPolicy` + forced guarded client **[VERIFIED policy]** |
| NBitcoin P2P nodes (`P2pConnectionManager`) | Must be constructed with a SOCKS5-aware `NodeConnectionParameters` (`SocketFactory`/`Proxy`). **Not yet implemented** — this is the remaining bypass surface. |
| Nostr / WebSocket | Upstream injects `WebProxy` in `NostrExtensions.Create` **[VERIFIED upstream]** |
| DNS | All resolution happens remotely by Tor via SOCKS5 hostname tokens; no `Dns.GetHostAddresses` on forward lookups in the engine (`grep` clean). Must add a lint rule to keep it that way. |
| IPv6 | Loopback SOCKS listener only (`IPAddress.Loopback`); no raw sockets in engine. |
| Update checks | Disabled entirely in the Android build (no in-app APK self-update). |

Fail-closed state machine (`TorGate`, implemented): `NotStarted → Bootstrapping → Connected`,
with `Unavailable` on probe failure, probe exception, Tor process exit, **and every Android
connectivity callback**; `EnsureTrafficAllowed()` throws `ClearnetBlockedException` otherwise.
A Tor failure therefore cannot degrade into a direct connection at any layer that uses it.

Android wiring: `ConnectivityManager.NetworkCallback` → `TorGate.MarkUnavailable(...)` →
foreground service restarts `AndroidTorProcessManager` → `TryOpenAsync()` → gate reopens.
The "Tor connection unavailable. All network activity has been paused to protect your privacy."
string is shown whenever `State != Connected`.

## 4. UI (Phase 4)

| Option | Assessment |
|---|---|
| **Avalonia.Android head reusing `WalletWasabi.Fluent`** | Maximum reuse (592 .cs / 210 .axaml), and `Avalonia.Android` 11.3.23 is already pinned upstream. Risks: `Avalonia.Controls.TreeDataGrid` and desktop navigation/window idioms on touch; needs `SkiaSharp.NativeAssets.Android`; needs `Avalonia.Android` head + `MainActivity : AvaloniaMainActivity`; memory/time to compile the AXAML on a phone-class build. |
| Compose/MAUI shell driving `WalletWasabi.Client` | The engine is scriptable already: `Bootstrap.cs` exposes `Scheme` native functions (`generate-address`, `build-tx`, `broadcast-tx`, `wallet-transactions`, `fee-rate-estimations`, `tor-running?`, `tor-settings`, `start-wallet`). A native Android UI could drive that facade and skip Avalonia entirely, at the cost of rewriting 17 screens. |

**Recommendation:** try Avalonia.Android first (reuse), keep the `Scheme` facade as the
fallback contract, and prototype the two hardest screens (CoinJoin dashboard, coin control
list) before committing. Screen list required by the brief is 17 screens — none of that
exists yet in the mobile build.

## 5. Storage & key security (Phase 9)

- **Wallet file**: upstream already stores the keyset encrypted (`KeyManager` holds
  `BitcoinEncryptedSecretNoEC`; `WalletPolicy`/`GetMasterExtKey(password)` require the
  passphrase). **Do not change this crypto.** Mobile addition: wrap the wallet password with an
  **Android Keystore** AES-GCM key (`setUserAuthenticationRequired(false)` for normal unlock,
  optional biometric gate via `BiometricPrompt` → Keystore auth-bound key), so the password is
  never stored in plaintext and the recovery phrase is never written unencrypted.
- **SQLite**: the engine's stores (block filters, transactions) go through
  `Microsoft.Data.Sqlite` → `SQLitePCLRaw bundle_e_sqlite3`, i.e. **unencrypted** at rest.
  The brief asks for encrypted SQLite; the honest options are (a) accept it (filters are
  public chain data; transaction store is wallet-linked though), (b) swap in
  `SQLitePCLRaw.bundle_e_sqlcipher` — a genuine **provider substitution that must be documented
  as a deviation**, verified against `WalletWasabi.Tests` storage tests, or (c) keep filters
  unencrypted and encrypt only the transaction store file. This is an open decision.
- **Backups**: `AndroidManifest` `android:allowBackup="false"`,
  `android:fullBackupContent="@xml/backup_rules"` excluding the wallet dir, and
  `dataExtractionRules` for API 31+; wallet files stored in app-private internal storage only
  (`getFilesDir()`), never external.
- **Clipboard**: on Android 13+ use `ClipboardManager` with `EXTRA_IS_SENSITIVE`
  (`ClipDescription.EXTRA_IS_SENSITIVE`) for addresses; never put a recovery phrase on the
  clipboard, and flag `FLAG_SECURE` on seed/backup screens to block screenshots/recents preview.

## 6. Background execution (Phase 9)

- One **foreground service** (`android:foregroundServiceType="dataSync|specialUse"`, required
  from API 34) owning the Tor supervisor + wallet sync + CoinJoin session, with a persistent
  notification showing real Tor state and CoinJoin progress.
- `PARTIAL_WAKE_LOCK` only while a CoinJoin round is live; release on idle to protect battery.
- **Process death**: on restart, do not trust persisted CoinJoin state — re-run
  `TorGate.TryOpenAsync()`, then re-validate the round with the coordinator (WabiSabi
  `AliceClient`/`BobClient` re-registration) exactly as upstream does on reconnect. Never
  assume a round survived; never reuse stale credentials (upstream credentials are
  round-scoped, so this follows from not faking state).
- Be explicit in docs/UI: Android may kill the process at any time; the wallet data stays
  consistent because upstream writes wallet state atomically, but a CoinJoin round can be lost.

## 7. The open product decision (must be resolved before more code)

The engine requires a **Bitcoin Core RPC endpoint** and, for CoinJoin, a **coordinator**
(`01-upstream-audit.md` §4.3). Three honest paths:

1. **Bring-your-own-node**: ship the APK with a mandatory "Bitcoin node (Tor/onion RPC)" setup
   screen. Fully genuine Wasabi, no new networking code, but the user must run bitcoind.
   Smallest deviation, fastest to a working wallet.
2. **Remote-node provider mode**: a third-party node/serving layer. Requires trusting that
   provider (defeats part of the privacy model) and does not exist upstream — would be new code.
3. **New compact-filter backend (Neutrino-style over Tor)**: the only way to get a
   self-contained mobile wallet; a substantial new component (BIP157/158 client, peer
   management, DoS resistance) that is *not* part of Wasabi and must be audited separately.

Until this is chosen, "working APK with balance, history, send/receive and CoinJoin" cannot be
honestly promised — the UI can be built, but it would have nothing to sync against.

## 8. Build configuration **[DESIGN]**

```xml
<TargetFramework>net11.0-android</TargetFramework>
<SupportedOSPlatformVersion>26</SupportedOSPlatformVersion>   <!-- Android 8; 29+ if W^X helpers are assumed -->
<RuntimeIdentifiers>android-arm64</RuntimeIdentifiers>
<AndroidPackageFormat>apk</AndroidPackageFormat>
<ApplicationId>io.wasabiwallet.android</ApplicationId>
<ApplicationTitle>Wasabi Wallet</ApplicationTitle>
<AndroidManifest>Properties/AndroidManifest.xml</AndroidManifest>
<AndroidLinkMode>SdkOnly</AndroidLinkMode>   <!-- keep upstream code intact; no aggressive trimming -->
```
Manifest permissions (minimum set): `INTERNET`, `ACCESS_NETWORK_STATE`,
`FOREGROUND_SERVICE`, `FOREGROUND_SERVICE_DATA_SYNC`, `POST_NOTIFICATIONS`, optionally
`USE_BIOMETRIC`. **No** location, contacts, phone, SMS, Bluetooth, storage, or
`AD_ID` (and `tools:node="remove"` on any library that injects `AD_ID`).
Release signing via a keystore supplied out-of-band (`WW_ANDROID_KEYSTORE`, never committed);
`android:debuggable="false"`, `android:usesCleartextTraffic="false"`, and
`networkSecurityConfig` with no cleartext domains.
