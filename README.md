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
| Genuine engine **runs on Android** (wallet create + recover, offline) | ✅ **asserted on an emulator in CI** — `WASABI_SELFTEST OK` |
| Fail-closed Tor-only policy layer | ✅ **51/51** assertions in CI **+ on-device** `WASABI_POLICY OK` |
| Installable APK | ✅ **built and installed on device** — arm64 + x86_64, debug-signed |
| Permission surface | ✅ on device: `INTERNET`, `ACCESS_NETWORK_STATE` only |
| Embedded Tor (`libtor.so`) | ✅ **built from torproject.org sources in CI, bootstraps on device, exit verified as Tor** |
| Bitcoin node | ✅ **BYO Bitcoin Core over Tor** — proven against a real regtest node published as an onion service |
| obfs4 pluggable transport | ✅ **built from source, executes on device** (`WASABI_PT OK`); needs your bridge lines to stop looking like Tor |
| Wallet UI (17 screens), sync, send/receive, CoinJoin | ❌ not built yet |


On-device evidence from the emulator run (Android 12, x86_64), captured by CI:

```
WASABI_SELFTEST OK | wallet create+recover OK (tb1q38du2fgqna8hx6jt682xw7t5chw7smsw0qpzap)
WASABI_PT OK      | obfs4 transport executed from nativeLibraryDir (pid 2146)
WASABI_TOR OK     | SOCKS5 up and exit verified as Tor (185.220.101.13)
WASABI_POLICY OK  | gate state and transport creation agree
```

Get the APK: [v0.4.0-node-pt](https://github.com/Joshbond123/wasabi-android-port/releases/tag/v0.4.0-node-pt)
(`arm64` for phones, `x86_64` for emulators, debug key — never use with real funds).

**Tor is real and is the only way out.** The app compiles Tor 0.4.8.25 from official
torproject.org tarballs (static OpenSSL 3.0.16 + libevent 2.1.12, NDK r30, API 26) for both
ABIs in CI, ships it as `lib/<abi>/libtor.so`, spawns it with `posix_spawn`, and keeps the
network gate **closed** until `check.torproject.org` confirms the exit really is a Tor exit.
Outbound TCP happens only through an explicit SOCKS5 CONNECT callback that sends hostnames as
`ATYP=0x03`, so DNS resolves inside Tor. Details and the four defects this took:
[`docs/05-embedded-tor.md`](docs/05-embedded-tor.md).

Your own Bitcoin Core node is the only backend, reached only through Tor, with the upstream
`.onion`-only leak closed — [`docs/06-anonymity-boundary.md`](docs/06-anonymity-boundary.md),
which also states plainly what obfs4 hides from an ISP and what it does not.

## What the APK actually does

1. Reuses the real engine offline: BIP39 mnemonic → BIP32 derivation via Wasabi's
   `KeyManager` → TestNet P2WPKH address, then recovers the wallet from the same mnemonic and
   asserts the fingerprint **and** address match (deterministic-recovery property).
2. Starts the real Tor daemon from `nativeLibraryDir/libtor.so`, waits for a genuine SOCKS5
   handshake, then for a verified Tor exit — and fails closed at every step.
3. Attempts, on purpose, to build an HTTP transport while the gate is closed and asserts that
   the policy layer **refuses**. Result is logged as `WASABI_POLICY OK`.
4. Shows the real state on screen — never a fake "connected".

## Layout

```
src/Wasabi.Port.Policy/     fail-closed layer (TorGate, FailClosedHttpClientFactory,
                            BitcoinRpcTransportPolicy, AndroidTorBinaryProvisioner)
src/Wasabi.Android/         Android head (net11.0-android): Activity, Tor supervisor, self-test
tests/policy-harness/       51-assertion suite (incl. live SOCKS5 wire-format tests), run in CI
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
