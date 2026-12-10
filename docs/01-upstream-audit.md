# Upstream Audit — WalletWasabi → Android port

**Phase 1 deliverable.** Everything below was produced by cloning and inspecting the real
repository in this sandbox, not from memory.

## 1. Provenance of the inspected source

| Item | Value |
|---|---|
| Repository | `https://github.com/WalletWasabi/WalletWasabi` |
| Commit inspected | `0d5de0c87ca34299c945641a76444274d3ef81f3` |
| Commit date | 2026-12-09 20:56:06 +0000 |
| Commit subject | `[UI improvement] Coinjoin button that allows for coinjoin dialog (#14883)` |
| Clone size on disk | 358 MB (shallow, `--shallow-submodules`) |
| Tracked files checked out | 1 736 |
| License | MIT (`LICENSE.md`), `NOTICE.md` present |

Clone command actually used:

```bash
git clone --depth 1 --recurse-submodules --shallow-submodules \
    https://github.com/WalletWasabi/WalletWasabi.git
```

## 2. Repository structure (complete)

```
WalletWasabi.slnx                       # new-format solution file
Directory.Build.props                   # TargetFramework net11.0, LangVersion 15, TreatWarningsAsErrors
Directory.Packages.props                # central package versions (see §3)
global.json                             # requires .NET SDK 11.0.100 (rollForward latestFeature)
WalletWasabi/                           # ← THE ENGINE (505 .cs files). Plain Microsoft.NET.Sdk
WalletWasabi.Client/                    # app orchestration layer (16 .cs): Bootstrap.cs, Global.cs, Config.cs
WalletWasabi.Fluent/                    # Avalonia desktop/mobile UI (592 .cs, 210 .axaml)
WalletWasabi.Fluent.Desktop/            # desktop entry point (Avalonia.Desktop), per-RID binaries
WalletWasabi.Fluent.Generators/         # Roslyn source generators for the UI
WalletWasabi.Daemon/                    # headless RPC daemon
WalletWasabi.Coordinator/               # reference WabiSabi coordinator (server side)
WalletWasabi.Tests/                     # unit tests
WalletWasabi.IntegrationTests/          # integration tests
WalletWasabi.Documentation/             # docs
WalletWasabi.WindowsInstaller/          # WiX installer
Contrib/, tests/, ui-ww.png, flake.nix   # misc
```

### 2.1 Immediate architectural finding

`WalletWasabi/WalletWasabi.csproj` uses the **plain `Microsoft.NET.Sdk`** — no UI framework,
no Avalonia, no desktop target. Verified by grep:

```
engine refs to Avalonia       : 0
engine refs to WalletWasabi.Fluent : 0
files touching Win32 Registry : 0
```

This is the single most important fact for the port: **the wallet engine is already
UI-agnostic and can be retargeted**, while the desktop application layer is what does not
travel to Android. The engine/UI split is clean.

## 3. Dependency inventory (from `Directory.Packages.props`)

| Package | Version | Android relevance |
|---|---|---|
| `NBitcoin` | 10.0.23 | Bitcoin protocol, keys, transactions, PSBT. Managed code, **reusable**. |
| `WabiSabi` | 1.3.1 | CoinJoin protocol + anonymous credentials. Managed code, **reusable**. |
| `Microsoft.Data.Sqlite` | 11.0.0 | Block-filter + transaction storage. Resolves to `SQLitePCLRaw bundle_e_sqlite3` (**unencrypted**). |
| `Microsoft.Extensions.Http` | 11.0.0 | `IHttpClientFactory`. Reusable. |
| `NNostr.Client` | 0.0.55 | Nostr: coordinator discoverability + release announcements. Reusable. |
| `System.Linq.Async` | 7.0.1 | Async LINQ. Reusable. |
| `Microsoft.Win32.SystemEvents` | 11.0.0 | Referenced by the engine (no direct registry use found). Needs verification on Android. |
| `Avalonia` / `Avalonia.Desktop` / `Avalonia.Skia` / `Avalonia.Themes.Fluent` | 11.3.23 | Desktop UI. `Avalonia.Desktop` is **not** used on Android. |
| `Avalonia.Android` | 11.3.23 | **Pinned upstream but no Android project exists** — the mobile head is not implemented upstream. |
| `Avalonia.iOS`, `Xamarin.AndroidX.AppCompat`, `Xamarin.AndroidX.Lifecycle.ViewModel` | — | Pinned only; unused. Evidence that mobile was *considered* upstream, not delivered. |
| `SkiaSharp` (+ Linux/iOS/WebAssembly native assets) | 3.119.4 | **No `SkiaSharp.NativeAssets.Android` pin** → must be added for an Android Skia render. |
| `NScheme` | 0.0.1 | Scheme scripting layer used by `WalletWasabi.Client/Bootstrap.cs`. |

Two gaps to note: there is **no `android-*` RID** anywhere in the build, and **no
`SkiaSharp.NativeAssets.Android`**.

## 4. Component classification

### 4.1 Reusable without modification (the wallet itself)

- `WalletWasabi/Blockchain/**` — keys, HD derivation, addresses, coins, transaction building/validation.
- `WalletWasabi/Wallets/**` — wallet lifecycle, filter processing, coinjoin managers (alice/bob), CPFP.
- `WalletWasabi/Crypto/**` — cryptography (uses NBitcoin/WabiSabi).
- `WalletWasabi/WabiSabi/**`, `WalletWasabi/CoinJoin/**` — genuine WabiSabi client: input registration,
  credential issuance/verification, output registration, signing, blame rounds.
- `WalletWasabi/Storages/**` — wallet file + SQLite block-filter/transaction stores.
- `WalletWasabi/Tor/Control/**` — Tor control-protocol client (cookie auth, TAKEOWNERSHIP, bootstrap events).
- `WalletWasabi/WebClients/**` — `OnionHttpClientFactory` (SOCKS5 + per-identity credential isolation).
- `WalletWasabi/Blockchain/TransactionBroadcasting/**` — onion/clearnet broadcaster pairs.
- `WalletWasabi.Discoverability/**` — Nostr coordinator discovery with SOCKS proxy injection.

### 4.2 Requires Android adaptation

| Component | File(s) | Why it breaks on Android |
|---|---|---|
| Bundled Tor launcher | `Tor/TorProcessManager.cs`, `BundledApps/BundledAppHelpers.cs` | `Process.Start` of a bundled `tor` binary + `LD_LIBRARY_PATH`. Android 10+ forbids exec from app data dir (W^X); no `android-arm64` binary is shipped. |
| Binary folder resolution | `BundledAppHelpers.GetBinaryFolder` | Throws `NotSupportedException` for any platform that is not Windows/Linux/OSX — Android hits this. |
| HTTP factory selection | `Client/Global.cs:340-343` | Falls back to an **unproxied** `HttpClientFactory` when `TorMode.Disabled`. |
| Bitcoin RPC transport | `Client/Global.cs:317-338` | Proxies RPC **only** for `.onion` hosts; clearnet/IP RPC goes direct (see §6.1). |
| Data dir + paths | `EnvironmentHelpers`, `Global.DataDir` | Desktop paths (`~/.walletwasabi`); must move to `Context.FilesDir`, app-private. |
| Sleep/power inhibitors | `Helpers/PowerSaving/*`, `Services/SleepInhibitor.cs` | `systemd-inhibit` / `caffeinate` / Windows calls. Replace with Android foreground service + wakelock. |
| External process helpers | `Helpers/IoHelpers.cs` (`xdg-open`, `open`), `Fluent/Helpers/FileHelpers.cs`, `Fluent/CrashReport/CrashReporter.cs` | Spawn desktop OS processes. |
| Update flow | `Services/UpdateManager.cs`, `Services/ReleaseDownloader` | Desktop installer semantics; not applicable to an APK. |
| UI | `WalletWasabi.Fluent/**` (592 .cs / 210 .axaml) | Avalonia desktop idioms, windowing, desktop navigation chrome. |
| `Microsoft.Win32.SystemEvents` | engine package ref | Windows-first package; needs a replacement on Android. |

### 4.3 Fundamentally incompatible / product-level blockers

1. **The wallet has no Bitcoin backend of its own.** `Config.BitcoinRpcUri` +
   `BitcoinRpcCredentialString` are mandatory; block filters and blocks come from a
   **trusted Bitcoin Core node** over RPC (`IRPCClient.GetBlockFilterAsync`,
   `WalletWasabi/BitcoinRpc/*`). `BitcoinP2p/P2pBehavior.cs` + `P2pConnectionManager`
   exist for P2P block download, but there is no default remote-server mode like an SPV wallet.
2. **CoinJoin needs a WabiSabi coordinator** (`Config.CoordinatorUri`). Upstream
   `WalletWasabi.Coordinator` is a server, not something a phone runs.
3. Consequence: an APK that "just works" for a normal user does not exist in this
   architecture. A mobile build must either (a) require the user to supply a remote
   bitcoind-RPC-over-Tor endpoint, or (b) add a new compact-filter backend — which would be
   a *new* networking component, not a port. This is the deepest open question of the whole
   project and must be decided by a human before UI work starts. See
   `02-android-port-architecture.md` §7.

## 5. Tor: exact current implementation

- Tor is a **bundled native binary per RID**: `WalletWasabi/BundledApps/Binaries/{win-x64,linux-x64,linux-arm64,osx64,osx-arm64}/Tor/`.
  No `android-arm64` folder exists.
- Lifecycle: `Global.StartTorProcessManagerAsync` → `new TorProcessManager(EventBus)` →
  `TorManager.StartAsync` → `TorProcessManager.StartProcess` (`Process.Start` with
  `FileName = TorSettings.TorBinaryFilePath`, `LD_LIBRARY_PATH = TorBinaryDir`) →
  cookie-auth control connection → `WaitForBootstrapAsync` (STATUS_CLIENT events, 30 s timeout).
- SOCKS5 default port `37150`, control `37151` (`TorSettings`).
- Readiness probe: raw SOCKS5 greeting `05 01 00` → expects `05 00`
  (`TorProcessManager.IsTorRunningAsync`) — a real handshake, not a flag.
- **Bridges already supported upstream**: `TorSettings.Bridges` (Tor man-page syntax,
  `Bridge [transport] IP:ORPort [fingerprint]`), applied via control port, compared against
  the running instance in `TorManager.cs:234-248`. There is also
  `TorSettings.TorTransportPluginsDir = <TorBinaryDir>/PluggableTransports`.
- `TorMode` has three values: `Disabled` (clearnet!), `Enabled` (app owns Tor),
  `EnabledOnlyRunning` (Whonix/Tails style).
- Good news for adapters: `TorProcessManager.StartProcess`, `IsTorRunningAsync`,
  `EnsureRunningAsync`, `WaitForBootstrapAsync` are all `virtual` → an
  `AndroidTorProcessManager` subclass is the intended extension seam.

## 6. Networking inventory (privacy audit, Phase 7 preview)

### 6.1 Confirmed clearnet leak in upstream

`WalletWasabi.Client/Global.cs` constructs the RPC client and only proxies onion hosts:

```csharp
internalRpcClient = new RPCClient(credentials, bitcoinRpcUri, Network);   // NBitcoin default handler

// Use Tor only if the address ends with .onion. Especially, do not use Tor for loopback.
if (bitcoinRpcUri.DnsSafeHost.EndsWith(".onion", StringComparison.OrdinalIgnoreCase))
{
    internalRpcClient.HttpClient = ExternalSourcesHttpClientFactory.CreateClient("long-live-rpc-connection");
}
```

For a clearnet hostname or an IP literal, the wallet **talks to the node over the user's real
IP**, outside Tor. This directly violates the "zero clearnet fallback" requirement and is
fixed on mobile by `port/Wasabi.Port.Policy/BitcoinRpcTransportPolicy.cs` (verified by test
group H). It is a genuine upstream issue, not an Android-specific one.

### 6.2 Single central HTTP chokepoint (already exists)

`Global.BuildHttpClientFactory()` produces **one** `ExternalSourcesHttpClientFactory` that
feeds *every* external HTTP user:

```
ExternalSourcesHttpClientFactory
 ├─ Bitcoin Core RPC            (long-live-rpc-connection)
 ├─ fee providers              FeeRateProviders.BlockAsync / MempoolSpaceAsync / BlockstreamAsync
 ├─ exchange rates             ExchangeRateProviders.FetcherFactory
 ├─ CPFP                      CpfpInfoUpdater
 ├─ transaction broadcast      ExternalTransactionBroadcaster (mempool.space)
 ├─ Tor network status         "long-live-torproject" → status.torproject.org/index.json
 └─ release downloader         ReleaseDownloader
```

`grep "new HttpClient("` over engine/client/UI returns **zero** hits → no component bypasses the
factory. Requirement "centralised networking abstraction" is therefore *already satisfied
upstream*; the mobile build only has to make the factory's constructor fail closed (§ architecture doc).

### 6.3 Third-party destinations found (all must stay inside Tor)

| Destination | Purpose | File |
|---|---|---|
| `pricing.bitcoin.block.xyz` | fee rates | `FeeRateEstimation/FeeRateProviders.cs:30` |
| `mempool.space` (+ `/testnet4/`, `/signet/`) | fee rates, CPFP API, tx broadcast | `FeeRateProviders.cs:42`, `Wallets/CpfpInfoProvider.cs:63`, `TransactionBroadcasting/TransactionBroadcaster.cs:79-89` |
| `mempoolhqx4isw62xs7abwphsq7ldayuidyx2v2oethdhhj6mlo2r6ad.onion` | onion counterpart of mempool.space | same files |
| `status.torproject.org/index.json` | Tor network health | `Client/Global.cs:701` |
| Nostr relays | coordinator discovery + releases | `Discoverability/NostrExtensions.cs` (proxy injected via `Options.Proxy`) |
| `wasabiwallet.io`, `wasabiwallet.co` | docs/links | UI strings |

Note `("https://pricing.bitcoin.block.xyz", "https://pricing.bitcoin.block.xyz")` — Block has no
onion endpoint, so that provider is only reachable as **clearnet-over-Tor**.

### 6.4 Identity / privacy surface

- `WebClients/UserAgent.cs`: every request gets a **randomised** browser User-Agent from a
  baked list (including Android UA strings), and the coordinator client clears the UA header
  entirely (`CoordinatorHttpClientFactory.CreateClient` calls `DefaultRequestHeaders.UserAgent.Clear()`).
- **No analytics/telemetry/crash SDKs**: grep for `sentry|appcenter|applicationinsights|firebase|
  googleanalytics|mixpanel|amplitude` returns only two hits, both inside a *test fixture*
  (`TorStatusCheckerTests.cs`). Nothing ships in the product.
- **CoinJoin identity isolation already exists**: `OnionHttpClientFactory` uses
  `new NetworkCredential(name, name)` where `name` is the handler identity
  (`alice` 1.5 h, `bob` 40 s, `satoshi` ∞ — `CoordinatorHttpClientFactory.ResolveLifetimeByIdentity`).
  Distinct SOCKS credentials = distinct Tor streams via `IsolateSOCKSAuth`. Verified live in
  test group G of the harness.
- **No device identifiers are collected anywhere in the engine** (no IMEI/IMSI/ANDROID_ID/
  advertising-ID/MAC/location APIs — the codebase is desktop-first and has no Android API access at all).

## 7. Verified build result (this sandbox)

```
$ dotnet build WalletWasabi/WalletWasabi.csproj -c Release
  WalletWasabi -> .../net11.0/WalletWasabi.dll
  Build succeeded.  0 Warning(s)  0 Error(s)   Time: 00:51.57
```

With .NET SDK **11.0.101** (satisfies `global.json` 11.0.100 / rollForward latestFeature).
The genuine engine compiles clean on Linux x64 with `TreatWarningsAsErrors=true`. This proves
the engine is not entangled with Windows/desktop-only APIs at *compile* time.

Full solution/UI build was **not** attempted: `Avalonia.Desktop` + 210 AXAML files need far
more RAM than this sandbox has (see `03-verification-report.md`).

## 8. What this audit changes about the plan

1. Reuse is *higher* than expected: engine, WabiSabi, Tor control protocol, bridges, SOCKS
   isolation and the HTTP chokepoint all survive; the port is mostly a **hosting problem**,
   not a wallet-rewrite problem.
2. The work concentrates in four places: **Tor process hosting**, **UI**, **Android
   lifecycle/storage**, and the **missing Bitcoin backend** (the only true product blocker).
3. Two upstream clearnet/fallback behaviours must be closed, both in `Global.cs`
   (lines 317-343). Both are now covered by compiled, tested policy code.
