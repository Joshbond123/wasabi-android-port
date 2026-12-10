# Evidence — v0.5.0-wallet (run 48572601318, all six jobs green)

Captured from the CI run that published the release. Nothing here was hand-edited.

| File | What it is |
|---|---|
| `selftest.log` | on-device self-test markers (`WASABI_SELFTEST`, `WASABI_SCREENS`, `WASABI_PT`, `WASABI_TOR`, `WASABI_NODE`, `WASABI_POLICY`) |
| `full-logcat.txt` | complete logcat of the emulator session, including `WASABI_SERVICE OK` and the system posting notification `4711` |
| `tor.log` | the embedded `tor` 0.4.9.18 log from inside the app sandbox |
| `device-screen.png` | screenshot of the running app (320×640) |

The wallet money path (`WALLET RESULT: 16 passed, 0 failed`) ran in the
`Real Bitcoin Core node over real Tor` job against a regtest node published as a v3 onion service;
its assertions are transcribed in `docs/03-verification-report.md` §7.3.

## APKs - and which one to install

Verified on the published bytes, not assumed:

| File | ABI | Size | Signature |
|---|---|---|---|
| `WasabiAndroid-0.5.0-arm64.apk` | arm64-v8a | 57,435,637 B | ✅ v1 `META-INF/ANDROIDD.RSA` + v2 block |
| `WasabiAndroid-0.5.0-x86_64-emulator.apk` | x86_64 | 60,663,243 B | ✅ same |

Download `-arm64` for a real phone, `-x86_64-emulator` only for an emulator.

The two unsigned companions that Xamarin.Android also emits (`…android.apk`, no `-Signed`) were
deleted from the release after checking them: neither contains `META-INF/*.RSA` nor an
`APK Sig Block 42`, i.e. they are unsigned intermediates and Android refuses them with
*"App not installed"*. Only the signed pair is offered.

```
cert         subject=C=US, O=Android, CN=Android Debug  (debug key - testnet/signet only)
sha256 arm64 ff607c7a240ac6a474274473a4b5673f0b6f08382c16657ec139f2a8a27fd6b1
sha256 x86_6 f3e77e7ef3bfa8b6a6585f6a306a1977ca5bd571a249e8cd713cd8a7e18224bb
```

Release: https://github.com/Joshbond123/wasabi-android-port/releases/tag/v0.5.0-wallet
