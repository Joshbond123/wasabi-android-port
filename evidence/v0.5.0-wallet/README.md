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

APKs: https://github.com/Joshbond123/wasabi-android-port/releases/tag/v0.5.0-wallet

```
52d9186e…8cd1c  wasabi-android-arm64-io.wasabiwallet.android.apk        57,426,196 B
ff607c7a…7fd6b1 wasabi-android-arm64-io.wasabiwallet.android-Signed.apk 57,435,637 B
093714d0…8edfe  wasabi-android-x64-io.wasabiwallet.android.apk          60,652,700 B
f3e77e7e…8224bb wasabi-android-x64-io.wasabiwallet.android-Signed.apk   60,663,243 B
```
