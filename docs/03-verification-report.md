# Verification Report — what was actually executed

**Phase 10/13 partial.** This file exists to be unambiguous about the difference between
*verified*, *designed*, and *not done*. No claim in this repository is stronger than what is
written here.

## 1. Environment (measured, not assumed)

| Property | Value |
|---|---|
| Host | Debian GNU/Linux 13 (trixie), kernel 6.1.190, x86_64 |
| CPU | **2 vCPU** |
| RAM | **1 982 MB total, no swap** (~1.0–1.7 GB already consumed by sandbox infrastructure) |
| Disk | 21 GB free |
| `/dev/kvm` | **ABSENT** → no Android emulator can run (hardware acceleration unavailable) |
| Android SDK / NDK | **ABSENT**; no `sdkmanager`, `adb`, `gradle`, `aapt2`, `d8` |
| JDK | OpenJDK 21 (JRE) / `javac` 11 |
| .NET before setup | absent; installed SDK **11.0.101** via `dot.net/v1/dotnet-install.sh` |
| Network | GitHub + NuGet reachable |

## 2. Executed and passing

### 2.1 Upstream clone and audit — **DONE**

```
git clone --depth 1 --recurse-submodules --shallow-submodules ... → 358 MB, 1 736 files
HEAD = 0d5de0c87ca34299c945641a76444274d3ef81f3 (2026-12-09)
```
All structural facts in `01-upstream-audit.md` came from `grep`/`find`/`sed` over that tree.

### 2.2 Genuine engine compiles — **DONE (observed once, cold)**

```
$ dotnet build WalletWasabi/WalletWasabi.csproj -c Release
  WalletWasabi -> .../net11.0/WalletWasabi.dll
  Build succeeded. 0 Warning(s) 0 Error(s) Time Elapsed 00:51.57
```
Log: `logs/engine-build.log`. This is the genuine 505-file Wasabi engine, unmodified,
building clean under `TreatWarningsAsErrors=true`.

**Caveat, stated honestly:** a later *cold* rebuild (`--no-incremental`) exceeded a 600 s
timeout and `csc` was killed (exit 143) because the sandbox ran out of free memory. So the
sandbox is *marginal* for this workload: it succeeded when memory was free, then failed under
pressure. The compiled `WalletWasabi.dll` is present in the harness output directory and all
tests below run against it.

### 2.3 Fail-closed policy layer — **DONE, 39/39 assertions pass**

`port/Wasabi.Port.Policy` (4 files) + `port/policy-harness` (assertion suite) compile against
`WalletWasabi.csproj` and run green:

```
=== RESULT: 39 passed, 0 failed ===
```
Full output: `logs/policy-harness-output.txt`. Groups:

| Group | Assertions | What it proves |
|---|---|---|
| A. Provenance | 4 | The linked engine is assembly `WalletWasabi`, type `WalletWasabi.Wallets.Wallet`, and references `WabiSabi` + `NBitcoin`. It is the genuine engine, not a substitute. |
| B. Closed by default | 3 | Gate starts `NotStarted`; `EnsureTrafficAllowed()` and `CreateClient()` both throw `ClearnetBlockedException`. |
| C. Opens on real probe | 3 | Only a successful readiness probe → `Connected`, then a SOCKS5-proxied client can be created. |
| D. Probe failure | 4 | `false` or a thrown exception → `Unavailable`; nothing degrades to clearnet. |
| E. Network transition | 4 | `MarkUnavailable()` (Android connectivity callback) re-closes the gate mid-session; reconnect reopens it. |
| F. Tor modes | 4 | `TorMode.Disabled` and `EnabledOnlyRunning` rejected; only `Enabled` constructs a transport; non-`socks5://` URI rejected. |
| G. SOCKS5 + CoinJoin isolation | 6 | Upstream handler really has a `socks5://127.0.0.1:37150` proxy; per-identity credentials `alice-1` ≠ `bob-2` (stream isolation preserved). |
| H. Bitcoin RPC policy | 6 | Onion → allowed via Tor; clearnet/IP literal → *must be forced* via Tor (upstream would go direct); loopback rejected. |
| I. Android Tor binary rules | 5 | `libtor.so` resolution; missing binary reported; exec from app data dir refused (W^X); `nativeLibraryDir` accepted. |

### 2.4 Telemetry / device-identifier audit of upstream — **DONE (static)**

- Analytics/crash SDK grep (`sentry|appcenter|applicationinsights|firebase|googleanalytics|mixpanel|amplitude`):
  only 2 hits, both in a **test fixture** → no telemetry SDK ships in Wasabi.
- No IMEI/IMSI/ANDROID_ID/advertising-ID/MAC/location API usage exists in the engine — it is a
  desktop codebase with no Android API surface at all.

## 3. Attempted and NOT completed

### 3.1 .NET Android workload — **NOT COMPLETED**

```
$ dotnet workload install android --skip-sign-check
```
The `android` workload exists for SDK 11.0.101 and the command was accepted, but it had not
finished after ~12 minutes; the sandbox went to **0 MB available memory** and ordinary
commands began timing out, so the install was stopped. Android SDK/NDK setup (multi-GB,
requires `InstallAndroidDependencies`) was never reached.

### 3.2 APK build — **NOT DONE. No APK exists in this repository.**

Reasons, in order of severity:

1. **No Android toolchain**: no workload packs, no Android SDK/NDK/build-tools, no `aapt2`/`d8`.
2. **Insufficient RAM**: roughly 1 GB usable and no swap. A .NET Android build of an Avalonia
   app (592 C# + 210 AXAML on top of the engine) needs several GB; this sandbox could not
   reliably *recompile the engine alone* under memory pressure (§2.2 caveat).
3. **No executable Android application head exists yet**: upstream has no Android project
   (`Directory.Packages.props` pins `Avalonia.Android`, but no `.csproj` uses it). Writing that
   head — `MainActivity`, foreground service, manifest, resource packaging, 17 screens, and a
   statically-linked `arm64-v8a/libtor.so` that must be cross-compiled with the NDK — is
   multi-week work, not a build-flag change. Nothing of it has been written here except the
   policy layer.

### 3.3 On-device verification — **IMPOSSIBLE HERE**

`/dev/kvm` is absent, so no ARM64 emulator can boot; no physical device is attached. Every
device-level requirement in the brief (install APK, verify Tor bootstrap on device, capture
traffic, run a CoinJoin round on testnet, process-death recovery, airplane-mode transitions)
is **unverified** and will remain so until this runs on real hardware.

## 4. Claims explicitly NOT made

- ❌ No APK (debug or release) was produced.
- ❌ Tor was never bootstrapped; no `.onion` connection was made from this workspace.
- ❌ No Bitcoin wallet was created, recovered, synced, funded or spent.
- ❌ No CoinJoin round was executed against any coordinator.
- ❌ No leak test (packet capture, IPv4/IPv6/DNS) was performed — that needs a device plus
  `tcpdump`/`PCAPdroid`.
- ❌ The UI described in §4 of the architecture doc is a **plan**, not code.
- ❌ No claim that obfs4/snowflake make Tor usage undetectable; bridges only make classification harder.

## 5. What a real completion run requires

| Requirement | Detail |
|---|---|
| Build host | Linux x64/arm64, **≥ 16 GB RAM** (32 GB comfortable), 60 GB free disk |
| Toolchain | .NET SDK 11.0.100+ (matches `global.json`), `dotnet workload install android`, Android SDK 35-ish + build-tools + platform-tools, NDK r27+ for the static tor build, JDK 17 |
| Tor binary | reproducible static build of tor 0.4.8.x for `aarch64-linux-android` shipped as `jniLibs/arm64-v8a/libtor.so` (plus `libobfs4proxy.so` / snowflake if bridges are required) |
| Device | at least one ARM64 physical device **and** a `google_apis` ARM64 AVD (KVM host), Android 11/13/14/15 |
| Backend | a testnet4/signet Bitcoin Core node reachable over an onion service (the engine requires RPC — see architecture §7) and a WabiSabi coordinator test instance |
| Test assets | testnet coins, `PCAPdroid` or `tcpdump` on-device, `mitmproxy`/`Wireshark` on a controlled AP |

## 6. Reproducing everything that *was* done

```bash
# 1. toolchain
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 11.0 --install-dir ~/.tooling/dotnet
export PATH=$HOME/.tooling/dotnet:$PATH

# 2. genuine upstream
git clone --depth 1 https://github.com/WalletWasabi/WalletWasabi.git ~/work/WalletWasabi
cd ~/work/WalletWasabi && dotnet build WalletWasabi/WalletWasabi.csproj -c Release

# 3. policy layer + verification suite (39 assertions)
cd ~/wasabi-android/port/policy-harness
dotnet build -c Release -m:1 && dotnet run -c Release --no-build
```

## 7. CI run on GitHub Actions — EXECUTED, PASSING

The blockers in §3 were environment limitations, not project limitations. The same tree was
built and tested on a GitHub-hosted `ubuntu-latest` runner (4 vCPU / 16 GB), where the Android
toolchain and KVM are available.

| Step | Result |
|---|---|
| .NET SDK 11.0.101 install | success |
| `dotnet workload install android` | success |
| Genuine upstream clone at pinned commit `0d5de0c8` | success |
| `InstallAndroidDependencies` (SDK/NDK/licenses) | success |
| Build Debug APK for `android-arm64` and `android-x64` | **success** |
| Install APK on Android 12 x86_64 emulator (`adb install`) | **success** |
| Launch `io.wasabiwallet.android.MainActivity` | **success** |
| On-device wallet create + recover assertion | **PASS** — `WASABI_SELFTEST OK` |
| On-device fail-closed assertion | **PASS** — `WASABI_POLICY OK` |
| Permission surface on device | `INTERNET`, `ACCESS_NETWORK_STATE` only |

Raw on-device output (`evidence/on-device-selftest.log`):

```
WASABI_SELFTEST OK | wallet create+recover OK (tb1qdavzkqhpd3w6x7ka0lnnn6eyd6s4zyj233h9mm)
WASABI_POLICY OK | clearnet refused while Tor unavailable
```

The address is derived by unmodified upstream `KeyManager` code on the device, and the
recovery round-trip proves deterministic re-derivation (BIP84 testnet path `84'/1'/0'/0/0`,
master fingerprint `2563d025`).

Three real build defects were found and fixed in this loop (all recorded in git history):

1. `RunAOTCompilation=false` is rejected by the .NET 11 **CoreCLR** Android runtime (XA1044).
2. `System.OperationCanceledException` is ambiguous against `Android.OS.OperationCanceledException`.
3. Debug builds default to **fast deployment**, so the APK contains no managed assemblies and a
   plain `adb install` dies with `Failed to load System.Private.CoreLib.dll`. Fixed with
   `EmbedAssembliesIntoApk=true`.

### Still NOT verified in CI

- ~~Tor bootstrap on device~~ — **done** in `v0.3.0-tor-0.4.9` (see §7.1).
- Sync, balance, send/receive, CoinJoin, background/process-death recovery, leak capture.
- Release signing with a real key (the published APKs use the throwaway debug key).
- Untrimmed debug APKs are ~46-50 MB because the engine is deliberately not trimmed.

### 7.1 Tor milestone — runs after the APK milestone

| Run | Tor built | APKs | Emulator gate | Defect found |
|---|---|---|---|---|
| `48503335800` | ❌ | — | — | tor `configure`: "could not find a properly named toolchain" → `--disable-tool-name-check` |
| `48503678173` | ✅ compiled | — | — | `cp: cannot create 'out/libtor.so'` — relative output path after `cd` |
| `48504020463` | ✅ | ❌ | — | `CS0118` — the libc `system()` P/Invoke was named `System`, colliding with the namespace |
| `48504629981` | ✅ | ✅ | ❌ `WASABI_TOR FAIL` | tor binds SOCKS before it has a circuit, so the gate opened during bootstrap |
| `48505703653` | ✅ | ✅ | ❌ `WASABI_TOR FAIL` | **the real bug**: `.NET WebProxy("socks5://")` sent an HTTP CONNECT to the SOCKS port (tor: "Socks version 67" = ASCII `C`) → replaced with an explicit SOCKS5 `ConnectCallback` |
| `48507439639` | ✅ | ❌ | — | harness `ProjectReference` was `../src/…`, so the suite had never linked the real projects |
| `48508046180` | ✅ | ❌ | — | collection expression inside an async lambda → `CS8030/CS8031` |
| `48508668855` | ✅ 0.4.8.25 | ✅ | ✅ **`WASABI_TOR OK` (204.8.96.167)** | — (51/51 assertions) |
| `48510045274` | ✅ 0.4.9.18 | ✅ | ✅ **`WASABI_TOR OK` (171.25.193.25)** | none — upgrade for the descriptor-protocol warning |

Tor binaries are compiled from torproject.org tarballs inside CI; nothing prebuilt is vendored.

### 7.2 BYO node over Tor + pluggable transport — run `48544187422` (all jobs green)

| Job | Result |
|---|---|
| Build libtor.so (arm64-v8a, x86_64) | ✅ |
| Build lyrebird obfs4 (arm64-v8a, x86_64) | ✅ |
| Build APKs | ✅ policy suite **61 passed, 0 failed** |
| Real Bitcoin Core node over real Tor | ✅ **9 passed** — bitcoind regtest at height 101 published as an onion service, read as `chain Regtest, height 101/101, verification 100.0%` |
| Install + run on Android emulator | ✅ `WASABI_PT OK`, `WASABI_TOR OK`, `WASABI_POLICY OK` |

Defects found and fixed on the way to that run:

| Symptom | Real cause |
|---|---|
| CI job hung forever | the harness used `HttpListener`, which matches on the Host header and never surfaced a request addressed to a SOCKS-tunnelled name; replaced with a bare `TcpListener` + bounded waits |
| `getbestblockhash` never answered (assertions for remote DNS and credentials still passed) | the fake SOCKS5 proxy pumped only one direction, so the reply never reached the client |
| `exit code 134` in the node-over-Tor job | `HttpClient.Timeout` surfaced as `TaskCanceledException`, which `ProbeAsync` re-threw as if the caller had cancelled; now a retryable result, with a 45 s RPC timeout |
| `android/amd64 requires external (cgo) linking` | Go's `GOOS=android` mandates cgo; a `CGO_ENABLED=0` `GOOS=linux` static binary is the correct build for Android |
| `WASABI_PT SKIP | no obfs4 transport packaged` while the APK listing showed `lib/x86_64/libLyrebird.so` | the path was resolved only inside `StartAsync`, but the settings screen probes first — fixed in the constructor |
| tor refused to start on the CI runner | hidden-service directory permissions (0700) and a SocksPort collision with the runner image's own tor (9050 → 19050) |

### 7.3 Wallet money path — run `48572601318` (all six jobs green)

| Job | Result |
|---|---|
| Build libtor.so (arm64-v8a, x86_64) | ✅ |
| Build lyrebird obfs4 (arm64-v8a, x86_64) | ✅ |
| Build APKs | ✅ policy suite 61/61 |
| Real Bitcoin Core node over real Tor | ✅ **16/16** — `WASABI_WALLET OK` |
| Install + run on Android emulator | ✅ `WASABI_SELFTEST`, `WASABI_SCREENS`, `WASABI_PT`, `WASABI_TOR`, `WASABI_SERVICE`, `WASABI_POLICY` |

Wallet assertions (regtest node published as an onion service; no real Bitcoin):

```
PASS  wallet file is created and encrypted at rest
PASS  the mnemonic is returned exactly once
PASS  receive address is a bcrt1 address
PASS  recovery reproduces the master fingerprint
PASS  recovery reproduces the same first receive address
PASS  a wrong wallet password is rejected
PASS  node discovered the funds we received
PASS  utxo discovery reports exactly one confirmed coin
PASS  every input carries a signature witness
PASS  transaction is payment + change
PASS  node accepted the transaction
PASS  transaction is in the node's mempool
PASS  transaction confirmed in a block
PASS  balance dropped by the sent amount plus fee
PASS  an unpayable amount is refused
```

Defects found on the way. Each one was diagnosed, not worked around:

| Symptom | Real cause | Fix |
|---|---|---|
| `InvalidOperationException: None of the coins belong to this wallet's keys` | `scantxoutset` returns **hex**, and `new Script(string)` parses *assembly* text, so every coin looked foreign | `Script.FromHex(...)` |
| `InvalidCastException: NBitcoin.Key → NBitcoin.ISecret` | in this NBitcoin, `Key` does not implement `ISecret`, so `AddKeys` rejected it | wrap in `BitcoinSecret(key, network)` |
| mempool rejected: `mandatory-script-verify-flag-failed (Witness program hash mismatch)` (earlier run) | signing keys were hand-derived with `master.Derive(FullKeyPath)` instead of `KeyManager.GetSecrets` | use `KeyManager.GetSecrets(password, scripts)`, and refuse to sign when it returns nothing |
| `FAIL transaction confirmed in a block` while the balance check *did* pass | `getrawtransaction` cannot see a mined tx without `txindex`; the tx really was confirmed | enable `-txindex=1` on the test node (documented as a node requirement) |
| fee rejected: `min relay fee not met, 1 < 113` | `new FeeRate(Money)` is **sat/kB**, so `Satoshis(2)` meant 2 sat/kB | `Money.Satoshis(satPerByte * 1000)` |

### 7.4 Packaging: why a real phone refused the APK — run `48581561779` (all nine jobs green)

Reported from a physical device: *"App not installed as app isn't compatible with your phone."*
The installer message covers ABI mismatch, minSdk and missing features, so it was diagnosed
rather than guessed at, by parsing the published APK:

```
lib/            only lib/arm64-v8a   <- the defect
minSdk          26
icon attribute  (absent)             <- second defect: Android drew its placeholder
```

The cause is a .NET default: since .NET 9 the Android SDK sets `RuntimeIdentifiers` to
`android-arm64;android-x64`, and this project never overrode it. A device with a 32-bit ARM
userland — most Android Go phones and many entry-level Tecno/Infinix/itel models — has no
matching native code, so installation is refused before any code runs.

| Change | Why |
|---|---|
| `RuntimeIdentifiers=android-arm;android-arm64;android-x64`, one universal APK | installs on every phone, tablet and emulator |
| tor / OpenSSL / libevent built for `armeabi-v7a` (`armv7a-linux-androideabi24-clang`, openssl `android-arm`) | the 32-bit device needs its own Tor binary, not a copy |
| `SupportedOSPlatformVersion` 26 → 24 | .NET 11 Android's floor; covers Android 7.0+ |
| CI gate: fail if `armeabi-v7a`, `arm64-v8a`, `x86_64` or the launcher icon is missing | the class of bug cannot ship silently again |
| icon from upstream `WasabiLogo256.png` via `scripts/make-launcher-icon.py` | legacy + adaptive (API 26+) + monochrome (API 33+); 218 KB of generated PNGs, no hand-drawn art |

Verified from the published bytes: three ABIs with 14 native libs each (including `libtor.so`),
`minSdk 24`, `icon @mipmap/ic_launcher`, `roundIcon @mipmap/ic_launcher_round`, v1 + v2
signatures, 176,772,667 B, sha256 `c2b0272…50fad2`.

Not yet proven: that the app *runs* on a 32-bit ARM device. It installs and the code path is
identical, but until a 32-bit phone is tested, "installs on 32-bit" is the claim, not "works on
32-bit".

### 7.5 Size: 176.8 MB → 57–61 MB — run `48757672773` (all nine jobs green)

Measured first, in the published APK:

```
lib/arm64-v8a/libassembly-store.so    126.0 MB uncompressed / 41.1 MB stored
lib/armeabi-v7a/libassembly-store.so  122.6 MB uncompressed / 43.3 MB stored
lib/x86_64/libassembly-store.so       119.1 MB uncompressed / 43.2 MB stored
```

Three copies of the same managed assemblies — ~123 MB of the 176.8 MB universal APK was pure
duplication. Building one APK per ABI removes it:

| APK | Size |
|---|---|
| armeabi-v7a | 58,883,489 B |
| arm64-v8a | 57,609,605 B |
| x86_64 | 60,837,211 B |

The 90 MB budget is now a CI gate: a step fails the build if an APK exceeds it, carries more than
one ABI, lacks that ABI's `libtor.so`, or lacks the launcher icon. Trimming/linking was rejected:
it would have saved more and altered the engine, which is not negotiable.
