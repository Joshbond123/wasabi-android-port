# 06 — The Bitcoin node, and what "anonymous" can honestly mean

Two decisions are recorded here because both were made on 2026-12-10 and both constrain
everything that follows.

## 1. Backend decision: your own Bitcoin Core node, over Tor

The engine needs Bitcoin Core RPC. Wasabi's own architecture assumes a node; the alternatives
(a remote third-party API, or a brand-new compact-filter client) either reintroduce a trusted
third party or require a component that has no upstream audit.

So: **BYO node, reached only through Tor.**

| | |
|---|---|
| Supported endpoints | `http(s)://<clearnet host>:<port>` and `http(s)://<56 chars>.onion:<port>` |
| Rejected on mobile | loopback / `localhost` (would imply an on-device node, and cannot be reached through Tor) |
| Credentials | `user:password` or a cookie value; never logged, never shown in diagnostics |
| Transport | the guarded SOCKS5 client, assigned **unconditionally** |

### The upstream leak this closes

`WalletWasabi.Client/Global.cs:329-333` only puts the RPC client on the Tor transport when the
host ends in `.onion`:

```csharp
// Use Tor only if the address ends with .onion. Especially, do not use Tor for loopback.
if (bitcoinRpcUri.DnsSafeHost.EndsWith(".onion", StringComparison.OrdinalIgnoreCase))
{
    internalRpcClient.HttpClient = ExternalSourcesHttpClientFactory.CreateClient("long-live-rpc-connection");
}
```

For a clearnet RPC host — very common, e.g. a VPS running bitcoind — NBitcoin's default handler
stays attached and the wallet connects to the node from the phone's real address. The node
operator then sees your home IP next to your wallet's requests, which is precisely the link a
privacy wallet exists to avoid.

`TorRpcClientFactory` assigns the guarded client whichever host you use, and refuses to build a
client at all while the Tor gate is closed.

### Proven, not asserted

CI job `rpc-over-tor` runs real software: bitcoind on regtest, **published as a real Tor onion
service**, reached by this port's RPC path through a real `tor` SOCKS5 port. From run
`48527431712`:

```
height = 101
onion = wohaq5wpdgqtq6foxhrbxnebo4xxolivrbii7qdfssiuxv6d6zxtzjid.onion
probe     : node reachable over Tor — chain Regtest, height 101/101, verification 100.0 %
   PASS  RPC creation refuses while the Tor gate is closed
   PASS  node answered getblockchaininfo over Tor
   PASS  node itself reports the regtest chain
   PASS  no direct (non-Tor) path to the node exists
   PASS  clearnet RPC host is forced onto Tor (upstream would go direct)
   PASS  loopback RPC endpoint is rejected on mobile
=== RPC-OVER-TOR RESULT: 9 passed, 0 failed ===
WASABI_RPC_TOR OK
```

The "no direct path" assertion is the interesting one: a plain `HttpClient` pointed at the onion
address fails with `Name or service not known`, because `.onion` names do not exist in DNS. There
is no fallback route for the wallet to take.

## 2. "So the ISP cannot see that the app uses Tor"

This is the part that needs care, because it is easy to promise more than any app can deliver.

### What is true

* **Plain Tor is recognisable.** A Tor client's first packets contain a TLS handshake with a
  distinctive set of ciphers and, more decisively, connect to IP addresses on the public list of
  Tor guards. A censor or ISP that looks can identify Tor with high confidence, and many networks
  block it outright.
* **obfs4 removes that specific signal.** The connection is wrapped in a stream that has no Tor
  handshake and no fixed header, to an **unlisted bridge** address. To a middlebox doing protocol
  detection, it does not look like Tor; it looks like nothing in particular.
* **Bridges are also how Tor gets through networks that block it.** That is their original
  purpose, and it works today for many censored users.

### What is not true, and this app will not claim it

* **"Fully anonymous" is not a property any app can grant.** Chain analysis, the counterparties
  you transact with, your node's logs, exchange KYC records, and the phone's own OS telemetry all
  sit outside this app. The port's job is to not *add* leaks; it cannot subtract the ones you
  bring.
* **obfs4 is not invisibility.** A determined adversary can still attack it: bridge addresses can
  be enumerated and blocked, active probing can test whether an endpoint behaves like obfs4,
  packet-size/timing classifiers can fingerprint it, and an adversary who sees both ends of a
  connection can correlate regardless of obfuscation. obfs4 raises the cost; it does not reach
  zero.
* **Nothing here hides that *a* connection exists.** Your ISP still sees encrypted traffic to
  *some* IP at *some* times, and the volume and timing of it.

For the record, this port has no way to hide that the app made a network connection at all. If
that is the threat model, no wallet on a stock Android phone meets it.

### Verified on a device

Run `48544187422`, emulator API 31:

```
WASABI_PT OK | obfs4 transport executed from nativeLibraryDir (pid 2146) | bridges: plain Tor
WASABI_TOR OK | SOCKS5 up and exit verified as Tor (185.220.101.13) [plain Tor ...]
```

That confirms the transport binary is packaged, is executable from the app sandbox (the Android
10+ restriction), and runs. A full bootstrap *through a bridge* additionally needs bridge lines
the user supplies; when they are configured, tor is launched with
`--UseBridges 1 --ClientTransportPlugin obfs4 exec … --Bridge …` and the same exit-verification
gate applies, so `WASABI_TOR OK` then means "bootstrapped over obfs4".

### What the app does, concretely

| Signal | Plain Tor | With obfs4 bridge |
|---|---|---|
| Tor handshake visible to ISP | yes | no |
| Destination is a known Tor guard | yes | no — unlisted bridge address |
| Connection identifiable as Tor by protocol inspection | yes | much harder (not impossible) |
| DNS lookups of wallet hosts visible | no (resolved inside Tor) | no |
| Direct connections to the node | never | never |

The transport is Tor Project's **lyrebird**, built from source in CI for each ABI and shipped as
`lib/<abi>/libLyrebird.so`. Bridges come from the user: `bridges.torproject.org`, or
`bridges@torproject.org` by email. The app does not ship a default bridge list, because a bundled
list is a list that is already burned.

### The honest UX consequence

The app says which mode it is in, on screen:

```
mode: plain Tor (connection is identifiable as Tor on the wire)
mode: obfs4 bridges (1 configured)
```

A user who needs the second has to fetch a bridge themselves. Pretending otherwise — shipping a
hardcoded "anonymous mode" that quietly falls back to plain Tor — would be exactly the kind of
fake feature this port refuses to build.

## 3. What is still missing here

* **Snowflake / webtunnel transports.** obfs4 is implemented; the others need their own Go
  binaries and, for Snowflake, WebRTC broker configuration. Not started.
* **Moat bridge fetching.** Pulling bridges from BridgeDB inside the app (over Tor itself) needs
  the moat protocol and a captcha-solver; out of scope for now, hence manual paste.
* **Foreground service and Tor lifecycle.** Implemented in this wave (`TorForegroundService`,
  channel `wasabi.tor`, id `4711`, verified on device as `WASABI_SERVICE OK`), but process-death
  recovery of an in-flight CoinJoin has no code yet, because there is no CoinJoin code to recover.
* **CoinJoin.** Not started. Nothing in the UI pretends otherwise.
* **Snowflake / webtunnel.** obfs4 only.

## 4. What your own node learns (and what it does not)

Running your own node on an onion service removes the third-party backend, but it is not zero
disclosure, and the port does not pretend it is:

| Who | Learns | Does not learn |
|---|---|---|
| Your ISP | that this device opens a long-lived Tor connection (plain Tor); with obfs4, that it holds *some* connection to a bridge | that it is Wasabi, that it is Bitcoin, or which addresses belong to you |
| Your node | the `scantxoutset` descriptor built from **your** scriptPubKeys, and the transactions you broadcast — you are the node's only client | nothing is sent to a third party: no bloom filters, no address queries, no third-party indexer |
| Tor exit nodes | nothing: RPC runs **inside** the onion service, there is no exit hop for wallet traffic | — |
| Anyone on the wire | — | your IP is not in the Bitcoin P2P or RPC traffic |

The trade-off, stated plainly: a node scan over an onion service has excellent network privacy and
a fully trusted self-hosted backend, but unlike BIP158 filter sync it reveals your address set to
that backend. That is acceptable when the backend is yours; it would not be if the node were
someone else's — which is why the app does not ship with one.
