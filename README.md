# Wasabi Wallet → Android port

An Android port of the **genuine** [Wasabi Wallet](https://github.com/WalletWasabi/WalletWasabi)
engine (pinned commit `0d5de0c8`, 2026-12-09), with a fail-closed, Tor-only networking policy.

This is **not** a Wasabi-inspired rewrite. The wallet engine, NBitcoin, WabiSabi and the Tor
control stack are cloned from upstream and referenced by project — never vendored, never
re-implemented, never mocked.

## Status (read this before believing anything else)

| | |
|---|---|
| Genuine engine builds from source | ✅ verified, 0 warnings |
| Genuine engine **runs on Android** (wallet create + recover, offline) | ✅ asserted on an emulator in CI |
| Fail-closed Tor-only policy layer | ✅ 39/39 assertions + on-device assertion |
| Installable APK | ✅ built in CI (debug-signed, arm64 + x86_64) |
| Embedded Tor (`libtor.so`) | ❌ **not shipped** — gate stays closed, app makes zero network calls |
| Wallet UI (17 screens), sync, send/receive, CoinJoin | ❌ not built yet |
| Bitcoin backend | ❌ undecided — the engine requires Bitcoin Core RPC (see `docs/02` §7) |

The app deliberately ships **without** a Tor binary. The consequence is not a broken build:
it is the required fail-closed behaviour. With no verified Tor transport, the gate never
opens and the app refuses to create any HTTP or RPC transport. The APK proves the wallet
engine is genuine and portable, and that the privacy gate holds — nothing more, and it says
so on screen.

## What the APK actually does

1. Reuses the real engine offline: BIP39 mnemonic → BIP32 derivation via Wasabi's
   `KeyManager` → TestNet P2WPKH address, then recovers the wallet from the same mnemonic and
   asserts the fingerprint **and** address match (deterministic-recovery property).
2. Starts the Android Tor supervisor, which validates `nativeLibraryDir/libtor.so` and fails
   closed when it is absent.
3. Attempts, on purpose, to build an HTTP transport while Tor is down and asserts that the
   policy layer **refuses**. Result is logged as `WASABI_POLICY OK`.
4. Shows the real state on screen — never a fake "connected".

## Layout

```
src/Wasabi.Port.Policy/     fail-closed layer (TorGate, FailClosedHttpClientFactory,
                            BitcoinRpcTransportPolicy, AndroidTorBinaryProvisioner)
src/Wasabi.Android/         Android head (net11.0-android): Activity, Tor supervisor, self-test
tests/policy-harness/       39-assertion suite run against the genuine engine
scripts/fetch-upstream.sh   clones the pinned upstream commit into external/
docs/                       upstream audit, port architecture, verification report, feature matrix
.github/workflows/android.yml  builds arm64 + x86_64 APKs, then installs and asserts on an emulator
```

## Two real upstream clearnet leaks this port closes

Both live in `WalletWasabi.Client/Global.cs` and are genuine upstream defects, not
Android-specific:

1. **Line ~340** — `TorMode.Disabled` selects a *direct* `HttpClientFactory`. Removed: the
   mobile build refuses to construct an unproxied transport under any Tor mode.
2. **Lines ~317-338** — the Bitcoin Core RPC client is put on the Tor transport **only when
   the host ends in `.onion`**. A clearnet hostname or IP literal is contacted over the
   user's real IP. Removed: every RPC endpoint is forced through the guarded SOCKS5 client.

Both are covered by executable assertions (`tests/policy-harness`) and by an on-device check.

## Build

CI does this on every push; locally:

```bash
./scripts/fetch-upstream.sh                       # genuine engine at the pinned commit
dotnet workload install android                    # needs .NET SDK 11.0.x
dotnet build src/Wasabi.Android/Wasabi.Android.csproj -c Debug -p:RuntimeIdentifier=android-arm64
```

## Honest limitations

- No `libtor.so`: a statically linked `tor` for `aarch64-linux-android` (plus `libobfs4proxy.so`
  / snowflake for bridges) still has to be cross-compiled. Until then, zero network capability is
  the correct and intended behaviour.
- No UI beyond the diagnostics screen; no sync, no CoinJoin, no coordinator.
- Wasabi's engine requires a trusted Bitcoin Core node over RPC. Until that product decision is
  taken (`docs/02` §7), a mobile build cannot show a balance regardless of UI quality.
- Bridges make Tor harder to classify; they never make Tor usage undetectable.

## License

Upstream Wasabi Wallet is MIT-licensed; its copyright notices are preserved and its source is
fetched unmodified. Derivative content in this repository is MIT as well.
