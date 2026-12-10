# 05 — Embedded Tor: how it was built, what broke, what is proven

Status: **working and verified on a device** — CI run `48510045274`, release `v0.3.0-tor-0.4.9`.
Owner: this port. Upstream Wasabi is unchanged.

---

## 1. The requirement, restated precisely

The port must start Tor itself, on the device, with no Orbot, no VPN, no manual SOCKS
configuration, and must not send a single wallet byte until Tor has a working circuit. If Tor is
not working, everything stops.

That rules out three tempting shortcuts:

| Shortcut | Why it is refused |
|---|---|
| Orbot installed alongside | The user must install and babysit a second app; the original Orbot `libtor.so` is also arm64-only and third-party-built. |
| System-wide VPN service | Needs `VpnService` permission and profile; it is not the app owning its Tor. |
| Ship a prebuilt `libtor.so` from somewhere | Wrong provenance. A wallet is only as trustworthy as its least-audited binary. |

So the port compiles Tor from the official tarballs, for each Android ABI, inside CI.

## 2. What is actually in the APK

`lib/<abi>/libtor.so` — ELF PIE, one per ABI, ~6.3 MB (arm64-v8a) / ~6.7 MB (x86_64):

```
ELF 64-bit LSB pie executable, ARM aarch64 / x86-64, dynamically linked,
interpreter /system/bin/linker64, for Android 26, built by NDK r30, stripped
```

Built by `scripts/build-tor-android.sh` from:

* `https://dist.torproject.org/tor-0.4.9.18.tar.gz`
* `https://www.openssl.org/source/openssl-3.0.16.tar.gz` (static, `no-shared no-tests no-legacy no-engine`)
* `https://github.com/libevent/libevent/releases/download/release-2.1.12-stable/libevent-2.1.12-stable.tar.gz` (static)

The name is not cosmetic. Android 10+ refuses `execve` outside `ApplicationInfo.nativeLibraryDir`,
and only `jniLibs/<abi>/lib*.so` is extracted there — so the binary **must** be named `libtor.so`
and **must** be packaged as a native library. It is never `dlopen`ed; it is executed, exactly like
Orbot does.

## 3. How the app starts and gates it

`src/Wasabi.Android/TorSupervisor.cs`, in order:

1. `posix_spawn` (via libc; `System.Diagnostics.Process` cannot fork on Android) the binary from
   `nativeLibraryDir` with
   `--SocksPort 37150 --DataDirectory <filesDir>/tordata2 --ClientOnly 1 --SafeLogging 1
    --Log "notice stdout" --Log "notice file <tordata2>/tor.log"`.
2. **Readiness** — connect to 37150 and perform a real SOCKS5 greeting (`05 01 00` → `05 00`).
3. **Bootstrap** — the application gate stays *closed*; a dedicated verification client (its own
   gate, no wallet traffic) polls `https://check.torproject.org/api/ip` until `IsTor: true`, up to
   210 s.
4. **Open the gate.** Only now may the engine's `IHttpClientFactory` hand out clients at all.
5. Any failure → gate closed, `Tor connection unavailable. All network activity has been paused to
   protect your privacy.`, retry loop with backoff.

## 4. Defects found and fixed (the honest list)

Each of these was found by running the thing, not by reading it.

### 4.1 `configure`: "could not find a properly named toolchain"
NDK compilers are `aarch64-linux-android26-clang`, not `aarch64-linux-android-gcc`. Tor's
`configure` sniffs the name. Fixed with `--disable-tool-name-check`. OpenSSL and libevent were
never the problem.

### 4.2 `cp: cannot create regular file 'out/libtor.so'`
The script `cd`s into temporary build directories; a relative output path resolved inside them.
Fixed by resolving `OUT` to an absolute path before any `cd`. Silent-looking bug: tor had
**already compiled successfully** — only the copy failed.

### 4.3 .NET spoke HTTP to the SOCKS port — the real networking bug
With upstream's `WebProxy(new Uri("socks5://127.0.0.1:37150"))`, tor logged, every 5 s:

```
[warn] Socks version 67 not recognized. (This port is not an HTTP proxy; did you want to use HTTPTunnelPort?)
```

`67` is ASCII `C` — the client was sending `CONNECT host:port HTTP/1.1` to a SOCKS5 port. On this
runtime the `socks5://` proxy URI was being treated as an HTTP proxy, so **no traffic could ever
leave**. Fixed by replacing proxy-object configuration with an explicit SOCKS5 implementation,
`src/Wasabi.Port.Policy/Socks5Transport.cs`, wired through
`SocketsHttpHandler.ConnectCallback` — which is then the *only* way this app can open an outbound
TCP connection.

This is strictly better than what upstream does on desktop:

* Destination hostnames are sent as `ATYP=0x03`, so **DNS resolution happens inside Tor**. The
  device resolver is never used for wallet traffic.
* There is no proxy object, no bypass list, no `UseProxy` flag, and no cleartext path to forget to
  disable.
* A rejected `CONNECT` throws. It never falls back.

### 4.4 Gate opened too early
First on-device run: `WASABI_TOR FAIL` 0.2 s after launch. Tor binds its SOCKS port *before* it has
a circuit, so a successful handshake was opening the gate during bootstrap. Fixed by splitting
readiness (listener up) from bootstrap (verified exit) and keeping the application gate shut
across both.

### 4.5 Tor 0.4.8.25 is at the end of its descriptor-protocol support
0.4.8.25 bootstrapped fine but logged: *"At least one protocol listed as recommended in the
consensus is not supported by this version of Tor ... missing protocols are: Desc=3-4
Microdesc=3"* — i.e. it works now and will stop working later. Moved `TOR_VERSION` to **0.4.9.18**
and re-verified. The warning is gone and the binary reports
`Tor 0.4.9.18 running on Linux with Libevent 2.1.12-stable, OpenSSL 3.0.16`.

### 4.X Test harness had never run against the real projects
`tests/policy-harness/policy-harness.csproj` referenced `../src/...` instead of `../../src/...`.
MSBuild only emits `MSB9008` (a warning) and carries on, so the assertions were compiling without
the policy or engine assemblies. Now fixed, and the suite runs in CI on every push.

## 5. Evidence

From run `48510045274`, emulator API 31, artifact `emulator-evidence`
(saved in `evidence/v0.3.0-tor/`):

```
I WasabiSelfTest: WASABI_SELFTEST OK | wallet create+recover OK (tb1qyrtzarqq00rae8pyd46dq7d23gz7qnchyfsxef)
I WasabiSelfTest: WASABI_TOR OK | SOCKS5 up and exit verified as Tor (171.25.193.25)
I WasabiSelfTest: WASABI_POLICY OK | gate state and transport creation agree
```

Tor's own log (`files/tordata2/tor.log`, pulled with `run-as`):

```
Tor 0.4.9.18 running on Linux with Libevent 2.1.12-stable, OpenSSL 3.0.16, ...
Bootstrapped 75% (enough_dirinfo): Loaded enough directory info to build circuits
Bootstrapped 95% (circuit_create): Establishing a Tor circuit
Bootstrapped 100% (done): Done
```

Bootstrap took ~8 s on the 0.4.8 build and ~2 min on the 0.4.9 build (cold descriptor cache on a
2-core emulator). Both were accepted only after `check.torproject.org` confirmed the exit. Policy suite: **51 passed, 0 failed**, including a live fake-SOCKS5 server
assertion that the client offers `05 01 00` and sends the hostname with `ATYP=0x03`.

## 6. What this does **not** claim

* It does not make the user invisible to their ISP. Traffic is Tor traffic; Tor is recognisable as
  Tor unless a pluggable transport is in use, and pluggable transports reduce, not eliminate,
  classification risk. See `docs/02` §5.
* It does not protect against a compromised OS, root, or a hostile app with accessibility/ADB
  access. The privacy boundary ends at the Android platform's own telemetry and the unlocked
  bootloader.
