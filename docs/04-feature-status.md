# Feature status matrix

Mapping of the 20 required wallet functions to reality **as of this workspace**.
Legend:

- **ENGINE-READY** — implemented in the genuine upstream engine and reused verbatim; no Android-specific work *known* to be needed for the logic itself.
- **HOST-BLOCKED** — logic exists upstream, but the Android host (UI/service/Tor/backend) that would exercise it is not built.
- **BLOCKED-ARCH** — cannot work until the Bitcoin-backend decision is made (see `02-android-port-architecture.md` §7).
- **NOT BUILT** — no code exists in this port for it yet.

| # | Feature | Status | Notes |
|---|---|---|---|
| 1 | Create new Bitcoin wallet | **PROVEN on device** + regtest | Genuine `KeyManager.CreateNew`; file encrypted at rest by `SecureStore` |
| 2 | Recover existing wallet | **PROVEN on device** + regtest | upstream recovery; fingerprint and first address reproduce exactly |
| 3 | Generate addresses | **PROVEN on device** + regtest | `KeyManager.GetNextReceiveKey` → P2WPKH |
| 4 | Receive Bitcoin | **PROVEN** (regtest, node over Tor) | receive screen shows the live address; node finds the funding coin |
| 5 | Send Bitcoin | **PROVEN** (regtest, node over Tor) | `NodeWallet.BuildPaymentAsync`: genuine `TransactionFactory` + `KeyManager.GetSecrets` signing |
| 6 | Display balances | **PROVEN** (regtest, node over Tor) | sum of confirmed coins for our scripts; drops by amount+fee after a spend |
| 7 | Transaction history | NOT BUILT | node-scan mode yields coin state, not a per-tx feed; `AllTransactionStore` still unpopulated |
| 8 | Synchronize transactions | **PARTIAL — UTXO scan** | `scantxoutset` over our own scripts. **Not** BIP158 filter sync; needs a fully synced node (`txindex=1` for confirmations) |
| 9 | Estimate fees | ENGINE-READY | `FeeRateProviders` routed through the fail-closed factory; the test uses a fixed 2 sat/vB |
| 10 | Build & sign transactions | **PROVEN** (regtest, node over Tor) | `TransactionFactory` + NBitcoin signing; every input carries a witness |
| 11 | Broadcast transactions | **PROVEN** (regtest, node over Tor) | `sendrawtransaction` over the guarded transport; accepted, in mempool, then confirmed |
| 12 | Multiple wallets | HOST-BLOCKED | `WalletManager` upstream; per-wallet Keystore wrapping not written |
| 13 | Wallet backups | NOT BUILT | needs SAF export + `FLAG_SECURE`; cloud backup already excluded (`AllowBackup=false`) |
| 14 | Coin selection / coin control | NOT BUILT on device | `SmartCoinSelector` untouched; the money path currently spends the node's UTXO set |
| 15 | WabiSabi CoinJoin | NOT STARTED (on purpose) | genuine `WabiSabi` 1.3.1 + `CoinJoin` retained; every CoinJoin screen says "not started" |
| 16 | Automatic CoinJoin | NOT STARTED | same; no scheduler, no fake progress |
| 17 | Manual CoinJoin controls | NOT STARTED | no UI, no stub handler |
| 18 | CoinJoin progress monitoring | NOT STARTED | no status container wiring |
| 19 | Privacy-related settings | **PARTIAL** | 17 screens exist incl. Tor status and bridges (`BridgeOptions`); anonymity-score and coinjoin settings not built |
| 20 | Confirmation monitoring | **PROVEN** (regtest, node over Tor) | `WaitForConfirmationsAsync` via `getrawtransaction` (needs `txindex=1`) |

## Cross-cutting requirements

| Requirement | Status | Evidence |
|---|---|---|
| Genuine Wasabi engine reused (no substitute) | **MET** | engine builds unmodified; test group A asserts provenance |
| No fake CoinJoin / mock wallet / placeholder tx data | **MET (by absence)** | nothing was faked; nothing pretends to work |
| Genuine WabiSabi retained | **MET** | `WabiSabi` 1.3.1 + `WalletWasabi/CoinJoin` untouched |
| Zero clearnet fallback | **PARTIAL, tested at policy level** | `TorGate` + `FailClosedHttpClientFactory`; P2P node path still unguarded (`02 §3` table) |
| Upstream clearnet leaks closed | **MET at policy level** | `BitcoinRpcTransportPolicy` + 6 assertions |
| Embedded Tor (no Orbot) | **DESIGNED, not built** | `libtor.so` plan + `AndroidTorProcessManager` seam; no binary built — gate therefore stays closed on device (verified) |
| Pluggable transports (obfs4/snowflake) | **DESIGNED, not built** | upstream `Bridges` + `TorTransportPluginsDir` exist; binaries not built |
| Device-data minimisation | **MET (verified on device)** | no telemetry/identifier APIs in engine; on-device permission list is `INTERNET` + `ACCESS_NETWORK_STATE` only |
| Android Keystore for wallet keys | **DESIGNED, not built** | architecture §5 |
| Encrypted SQLite | **OPEN DECISION** | upstream uses unencrypted `bundle_e_sqlite3`; SQLCipher swap is a documented deviation |
| Foreground service / process-death recovery | **DESIGNED, not built** | architecture §6 |
| Test suite (wallet/Tor leak/CoinJoin/Android) | **PARTIAL** | 39 policy assertions pass; all device, leak, wallet and CoinJoin tests NOT run |
| Debug APK, installed and run on an emulator | **DONE** | `03-verification-report.md` §7; release-signed APK still outstanding |

## Tor (updated 2026-12-10, release `v0.3.0-tor-0.4.9`)

| Item | State | Evidence |
|---|---|---|
| Tor compiled from official sources per ABI | **DONE** | `scripts/build-tor-android.sh`, CI matrix job `tor` |
| `libtor.so` packaged in the APK | **DONE** | `lib/arm64-v8a/libtor.so` (6.3 MB), `lib/x86_64/libtor.so` (6.7 MB) |
| Tor spawned by the app (`posix_spawn`) | **DONE** | tor's own log at `files/tordata2/tor.log` inside the app sandbox |
| Bootstrap reaches 100% | **DONE** | `Bootstrapped 100% (done)` on an API 31 emulator |
| Exit verified as a real Tor exit | **DONE** | `WASABI_TOR OK | ... verified as Tor (171.25.193.25)` |
| Gate closed until verification completes | **DONE** | code path in `TorSupervisor.StartAsync` + policy assertions |
| DNS resolved inside Tor (no device resolver) | **DONE** | SOCKS5 `ATYP=0x03`, asserted against a live fake proxy |
| Zero clearnet fallback | **DONE** | no proxy object, `UseProxy=false`, `ConnectCallback` is the only egress |
| Pluggable transports (obfs4/Snowflake/bridges) | **obfs4 DONE**; Snowflake/webtunnel not started | `WASABI_PT OK` |
| Tor lifecycle bound to a foreground service | **DONE** | `TorForegroundService`, channel `wasabi.tor`, id `4711`; `WASABI_SERVICE OK` |
| `Tor 0.4.9.18` reports Libevent 2.1.12, OpenSSL 3.0.16 | **DONE** | on-device log line |

## Node + pluggable transport (2026-12-10, release `v0.4.0-node-pt`)

| Item | State | Evidence |
|---|---|---|
| Bitcoin backend | **DECIDED: BYO Bitcoin Core node over Tor** | `docs/06` §1 |
| RPC client forced onto Tor for every host | **DONE** | `TorRpcClientFactory`, closes `Global.cs:329` leak |
| RPC proven against a real node | **DONE** | CI job `rpc-over-tor`: regtest node as an onion service, 9/9 |
| Loopback / non-http RPC rejected | **DONE** | harness assertions |
| obfs4 transport built from source per ABI | **DONE** | `scripts/build-lyrebird-android.sh`, CI job `pluggable-transport` |
| Transport packaged + executable on device | **DONE** | `WASABI_PT OK` on emulator |
| Bridge settings UI + private persistence | **DONE** | `BridgeOptions`, `BridgeSettingsStore` |
| Bootstrap through a real public bridge | **NOT PROVEN** — needs user-supplied bridge lines | see `docs/06` §2 |
| Snowflake / webtunnel | NOT STARTED | |
| Wallet file, addresses, coin scan, signing, broadcast, confirmation | **DONE** | CI job `Real Bitcoin Core node over real Tor`: **16/16**, `WASABI_WALLET OK` |
| Tor bound to a foreground service | **DONE** | on-device `WASABI_SERVICE OK`; system posts notification `4711` |

## Wallet money path (2026-12-10, release `v0.5.0-wallet`)

`src/Wasabi.Port.Policy/NodeWallet.cs` — the money path, with upstream code doing the work:

| Step | Real call |
|---|---|
| create / recover | `KeyManager.CreateNew` / `KeyManager.Recover`, file encrypted by `SecureStore` |
| addresses | `KeyManager.GetNextReceiveKey` → NBitcoin `P2wpkhScript` |
| coins | node `scantxoutset` over our scriptPubKeys, parsed with `Script.FromHex` |
| sign | `KeyManager.GetSecrets(password, scripts)` → `BitcoinSecret` → `TransactionBuilder` |
| broadcast | node `sendrawtransaction`, then mempool and block-confirmation assertions |

Evidence: `tests/wallet-regtest-it` against a regtest node published as a v3 onion service —
`=== WALLET RESULT: 16 passed, 0 failed ===`, `WASABI_WALLET OK`. No real Bitcoin involved.

Limits stated rather than hidden: P2WPKH only, no per-tx history, no BIP158 filter sync, coin
selection is the node's UTXO set rather than `SmartCoinSelector`, and the on-device self-test
still reports `WASABI_NODE SKIP` because no node is configured on the emulator.

## Packaging (2026-12-10, release `v0.5.1-installable`)

| Item | State |
|---|---|
| ABIs shipped in one APK | `armeabi-v7a`, `arm64-v8a`, `x86_64` — asserted by a CI gate, not by hope |
| minSdk | 24 (was 26); tor/OpenSSL/libevent cross-compiled for the same level |
| Launcher icon | generated from upstream `WasabiLogo256.png`: legacy + adaptive + monochrome |
| Signature | debug key (v1 + v2), no private key in the repo |
| What broke in v0.5.0 | arm64-only APK: .NET 9+ defaults `RuntimeIdentifiers` to `android-arm64;android-x64`, so 32-bit phones rejected the install |
