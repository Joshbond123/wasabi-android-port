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
| Installable APK | ✅ **per-ABI APKs, 57–61 MB each** — `armeabi-v7a`, `arm64-v8a`, `x86_64`; debug-signed, launcher icon, minSdk 24 |
| Permission surface | ✅ on device: `INTERNET`, `ACCESS_NETWORK_STATE` only |
| Embedded Tor (`libtor.so`) | ✅ **built from torproject.org sources in CI, bootstraps on device, exit verified as Tor** |
| Bitcoin node | ✅ **BYO Bitcoin Core over Tor** — proven against a real regtest node published as an onion service |
| obfs4 pluggable transport | ✅ **built from source, executes on device** (`WASABI_PT OK`); needs your bridge lines to stop looking like Tor |
| Wallet money path (create/recover, addresses, coins, sign, broadcast, confirm) | ✅ **16/16 assertions** against a real regtest node over Tor — `WASABI_WALLET OK` |
| 17 screens | ✅ **built and rendered on device** — `WASABI_SCREENS OK / all 17 screens rendered from live state` |
| Tor foreground service + notification | ✅ on-device `WASABI_SERVICE OK`, notification id `4711` |
| CoinJoin | ❌ not started — and every CoinJoin screen says exactly that |


On-device evidence from the emulator run (Android 12, x86_64), captured by CI:

```
WASABI_SELFTEST OK | wallet create+recover OK (tb1qesrsec75ku4gvwj2l0kx3yc6n8xwsawv0tr9va)
WASABI_SCREENS OK | all 17 screens rendered from live state
WASABI_PT OK      | obfs4 transport executed from nativeLibraryDir (pid 2177)
WASABI_TOR OK     | SOCKS5 up and exit verified as Tor (104.244.73.193)
WASABI_SERVICE OK | tor running, exit verified as Tor (104.244.73.193)
WASABI_POLICY OK  | gate open and transport created
```

Get the APK: [v0.5.2-smaller](https://github.com/Joshbond123/wasabi-android-port/releases/tag/v0.5.2-smaller)

- **`WasabiAndroid-0.5.2-armeabi-v7a.apk`** (58.9 MB) — 32-bit ARM phones, which is what rejected
  the earlier arm64-only build.
- `WasabiAndroid-0.5.2-arm64-v8a.apk` (57.6 MB) — 64-bit phones.
- `WasabiAndroid-0.5.2-x86_64.apk` (60.8 MB) — emulators.

One APK per ABI, each under 90 MB: the universal build was 176.8 MB because the managed assembly
store (`libassembly-store.so`) is ~41 MB *per ABI* and was duplicated three times. No trimming or
linking was used to get the size down — the engine is untouched.

Both are debug-signed (v1 + v2 verified on the published bytes); never use them with real funds.
The unsigned intermediates the build also emits were deleted from the release — Android rejects
them with "App not installed".

**Money actually moves, through genuine upstream code.** Against a regtest node published as a
v3 onion service: wallet created and encrypted at rest, mnemonic shown once, recovered to the
same fingerprint and address, funds discovered by a coin scan, payment + change signed with
`KeyManager.GetSecrets`, broadcast, seen in the mempool, confirmed in a block, balance dropping by
exactly amount + fee, and an unpayable amount refused. Zero real Bitcoin. Details:
[`docs/04-feature-status.md`](docs/04-feature-status.md).

**Tor is real and is the only way out.** The app compiles Tor 0.4.9.18 from official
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

Reality as of `v0.5.0-wallet`, so nobody has to guess:

- **Sending needs a node.** The wallet talks to *your* Bitcoin Core node over Tor. The emulator
  self-test prints `WASABI_NODE SKIP | no Bitcoin node configured on this device` for exactly
  that reason. Send/receive is proven in CI against a real regtest node, not on a phone with no
  backend configured.
- **Sync is a coin scan, not BIP158 filter sync.** `scantxoutset` finds the coins belonging to
  your keys; there is no per-transaction history screen yet, and confirmation lookups need
  `txindex=1` on the node.
- **P2WPKH only** in the money path so far. Taproot/segwit-v1 address scanning is not wired.
- **CoinJoin is not started.** No coordinator, no scheduler, no progress UI. The screens say so
  instead of showing a spinner that never finishes.
- **Multiple wallets, backups, coin control UI**: not built.
- **Debug-key signed.** The release-signed APK is outstanding; treat every build here as
  testnet/signet-only. Never put real funds on it.
- **Bridges make Tor harder to classify; they never make Tor usage undetectable**, and a public
  bridge list you obtained over clearnet is a burned list.
- **No physical-device run yet.** Everything was verified on an API 31 emulator plus Linux CI.
  The arm64 APK installs but has not been exercised on real phone hardware.

## License

Upstream Wasabi Wallet is MIT-licensed; its copyright notices are preserved and its source is
fetched unmodified. Derivative content in this repository is MIT as well.
