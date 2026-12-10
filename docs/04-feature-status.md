# Feature status matrix

Mapping of the 20 required wallet functions to reality **as of this workspace**.
Legend:

- **ENGINE-READY** — implemented in the genuine upstream engine and reused verbatim; no Android-specific work *known* to be needed for the logic itself.
- **HOST-BLOCKED** — logic exists upstream, but the Android host (UI/service/Tor/backend) that would exercise it is not built.
- **BLOCKED-ARCH** — cannot work until the Bitcoin-backend decision is made (see `02-android-port-architecture.md` §7).
- **NOT BUILT** — no code exists in this port for it yet.

| # | Feature | Status | Notes |
|---|---|---|---|
| 1 | Create new Bitcoin wallet | **PROVEN on device** (offline) | `WalletGenerator`/`KeyManager` upstream; needs `MainActivity` + storage paths + UI. |
| 2 | Recover existing wallet | **PROVEN on device** (mnemonic round-trip) | Upstream recovery (12/24-word, extkey, descriptors) reused; needs UI + Keystore-backed passphrase. |
| 3 | Generate addresses | **PROVEN on device** | `Wallet.KeyManager.GetNextReceiveKey`; exposed via `Bootstrap.cs` `generate-address`. |
| 4 | Receive Bitcoin | HOST-BLOCKED | Address generation works; needs QR/receive screen (skia/QRackers → Android). |
| 5 | Send Bitcoin | BLOCKED-ARCH | `TransactionFactory` + `build-tx` exist; broadcast needs a node/backend via Tor. |
| 6 | Display balances | BLOCKED-ARCH | Wallet balance is computed locally, but coins come from filter sync → needs backend. |
| 7 | Transaction history | BLOCKED-ARCH | `AllTransactionStore`/SQLite ready; populated only by sync. |
| 8 | Synchronize transactions | BLOCKED-ARCH | Requires Bitcoin Core RPC (or a new CF backend). `SyncRequester`/`WalletFilterProcessor` reused. |
| 9 | Estimate fees | ENGINE-READY | `FeeRateProviders` (block.xyz / mempool.space, onion where available) — routed through the fail-closed factory. |
| 10 | Build & sign transactions | ENGINE-READY | `TransactionFactory` + NBitcoin signing, unmodified. |
| 11 | Broadcast transactions | BLOCKED-ARCH + Tor | `TransactionBroadcaster` onion/clearnet pairs exist; needs gate-open Tor + node. |
| 12 | Multiple wallets | HOST-BLOCKED | `WalletManager` upstream; needs UI + per-wallet Keystore wrapping. |
| 13 | Wallet backups | NOT BUILT | Upstream has file-based backup; Android needs SAF export + `FLAG_SECURE` + no-cloud-backup rules. |
| 14 | Coin selection / coin control | ENGINE-READY | `SmartCoinSelector`/`ChangelessTransactionCoinSelector` unmodified; needs UI. |
| 15 | WabiSabi CoinJoin | BLOCKED-ARCH + HOST | Genuine `WabiSabi`/`CoinJoin` client kept; needs coordinator + long-lived foreground session. |
| 16 | Automatic CoinJoin | BLOCKED-ARCH + HOST | `AutoCoinJoin` logic upstream; Android background restrictions untested. |
| 17 | Manual CoinJoin controls | HOST-BLOCKED | Upstream `CoinJoinManager` command path exists; needs UI. |
| 18 | CoinJoin progress monitoring | HOST-BLOCKED | Upstream `StatusContainer`/event bus exists; needs service + notification. |
| 19 | Privacy-related settings | NOT BUILT | Upstream `PersistentConfig` exists; mobile settings screens/Tor-bridge screen not written. |
| 20 | Confirmation monitoring | BLOCKED-ARCH | Needs sync → backend. |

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
| Pluggable transports (obfs4/Snowflake/bridges) | NOT STARTED | see `docs/02` §5 |
| Tor lifecycle bound to a foreground service | NOT STARTED | next wave |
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
| Wallet screens, sync, send/receive against the node | NOT STARTED | next |
