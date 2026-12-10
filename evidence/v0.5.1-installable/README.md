# Evidence — v0.5.1-installable (run 48581561779, all nine jobs green)

This wave fixed two defects reported from a **real phone**, not from CI:

| Reported | Real cause | Fix |
|---|---|---|
| "App not installed as app isn't compatible with your phone" | the v0.5.0 APK contained only `lib/arm64-v8a`; .NET 9+ defaults `RuntimeIdentifiers` to `android-arm64;android-x64` and the project never overrode it | `RuntimeIdentifiers=android-arm;android-arm64;android-x64`, one universal APK, tor/OpenSSL/libevent cross-compiled for 32-bit ARM, minSdk 26 → 24 |
| no app icon | v0.5.0 declared no `android:icon` at all | icon generated from the genuine upstream `Contrib/Assets/WasabiLogo256.png` (legacy + adaptive + monochrome) |

Verified on the published APK bytes, not assumed:

```
lib/armeabi-v7a  14 libs incl. libtor.so
lib/arm64-v8a    14 libs incl. libtor.so
lib/x86_64       14 libs incl. libtor.so
minSdk 24, targetSdk 37
icon @mipmap/ic_launcher, roundIcon @mipmap/ic_launcher_round
res/mipmap-*/ic_launcher{,foreground,monochrome,round}.png present
v1 (META-INF/ANDROIDD.RSA) + v2 (APK Sig Block 42) signature present
sha256 c2b02729186c603fecd22b83a6fd278af4af7669c57f8441b49566d54c50fad2
176,772,667 B
```

A CI gate now fails the build if any of the three ABIs or the icon resources are missing, so the
v0.5.0 mistake cannot ship silently again.

On-device markers in this run (`selftest.log`): `WASABI_SELFTEST OK`, `WASABI_SCREENS OK`,
`WASABI_PT OK`, `WASABI_TOR OK`, `WASABI_NODE SKIP`, `WASABI_POLICY OK`; `full-logcat.txt` also
shows `WASABI_SERVICE OK` and the system posting notification `4711`.

Release: https://github.com/Joshbond123/wasabi-android-port/releases/tag/v0.5.1-installable
