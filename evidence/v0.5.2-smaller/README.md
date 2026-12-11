# Evidence — v0.5.2-smaller (run 48757672773, all nine jobs green)

Goal: get the download under 90 MB. Measured cause, not a guess:

```
lib/arm64-v8a/libassembly-store.so    126.0 MB uncompressed  (41.1 MB in the APK)
lib/armeabi-v7a/libassembly-store.so  122.6 MB uncompressed  (43.3 MB in the APK)
lib/x86_64/libassembly-store.so       119.1 MB uncompressed  (43.2 MB in the APK)
```

The managed assemblies live in one `libassembly-store.so` and were duplicated per ABI: ~123 MB of
the 176.8 MB universal APK was three copies of the same wallet engine. Splitting by ABI deletes the
duplication; nothing is trimmed, linked, or removed from the engine.

| APK | ABI | Size |
|---|---|---|
| `WasabiAndroid-0.5.2-armeabi-v7a.apk` | armeabi-v7a | 58,883,489 B (58.9 MB) |
| `WasabiAndroid-0.5.2-arm64-v8a.apk` | arm64-v8a | 57,609,605 B (57.6 MB) |
| `WasabiAndroid-0.5.2-x86_64.apk` | x86_64 | 60,837,211 B (60.8 MB) |

CI gate (fails the build, not a warning): every APK must contain exactly one ABI, that ABI's
`libtor.so`, the launcher icon resources, and stay under 90 MB
(`Verify every APK (ABI, icon, signature, size budget)`).

Each published file verified locally as well: `minSdk 24`, `versionName 0.5.2`,
`icon @mipmap/ic_launcher`, v1 (`META-INF/ANDROIDD.RSA`) and v2 (`APK Sig Block 42`) signatures.

```
sha256 9e0d3e162f6a2f537ea8fa07838790e3c7c996629640fb237e4cbc077a30e5e0  armeabi-v7a
sha256 1ba06fe59951f1f88ab1da08ec00cc698ac4e25c171c298ad046329324e14e53  arm64-v8a
sha256 9c486e71fdb0568c8047ee5a6ef4d82e6b62601a6f168b71f2017ee96d2f00e6  x86_64
```

On-device (`selftest.log`, x86_64 APK on an Android 12 emulator): `WASABI_SELFTEST OK`,
`WASABI_SCREENS OK`, `WASABI_PT OK`, `WASABI_TOR OK` (exit verified as Tor),
`WASABI_SERVICE OK`, `WASABI_NODE SKIP`, `WASABI_POLICY OK`.

Rejected on purpose: trimming/linking the assemblies would have saved more, and would have altered
the genuine engine. The 90 MB budget is met without touching it.

Release: https://github.com/Joshbond123/wasabi-android-port/releases/tag/v0.5.2-smaller
