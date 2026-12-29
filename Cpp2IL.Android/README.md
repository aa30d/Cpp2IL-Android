# Cpp2IL for Android

Cpp2IL running **on** Android: pick a Unity game's APK (or XAPK/APKM bundle) on your
phone/tablet, run Cpp2IL entirely on-device, and read the dumped assemblies from the
app's own folder. The desktop CLI has always been able to *read* APKs; this port is
about running the tool itself under Android, via [\.NET for Android](https://learn.microsoft.com/en-us/dotnet/android/)
(`net10.0-android`, plain Android APIs — no MAUI).

## What works

- Pick a single `.apk`, `.xapk` or `.apkm` with the system file picker
  (Storage Access Framework — no storage permission needed, and no network access
  is used or requested by the app).
- Extract `libil2cpp.so` + `global-metadata.dat`, detect the Unity version, and run
  the normal Cpp2IL pipeline (reusing Cpp2IL.Core's `ApkGameExtractor`, the same code
  the desktop CLI uses for APKs).
- All built-in output formats except the WASM-specific ones, and the
  `attributeinjector` / `attributeanalyzer` / `callanalyzer` processing layers as
  optional checkboxes.
- Output goes to the app-specific external files directory, a real filesystem path
  that needs no permission and can be copied off the device over USB:
  `Android/data/dev.samboy063.cpp2il/files/cpp2il_out`
  Use the in-app **Copy output folder path** button to copy that path.
- Low-memory mode is on by default, and a wake lock keeps the device awake during a run.

## Limitations (v1)

- **armeabi-v7a method bodies:** disassembling ARMv7 code needs the native Capstone
  library, which this app does not ship (Android app processes also can't load loose
  native libraries from storage). Metadata-based output (`dummydll`, `dll_default`,
  …) still works for 32-bit games; for full method-body recovery of a 32-bit game use
  desktop Cpp2IL, or feed this app the `arm64-v8a` slice of the game. If Capstone
  *does* load on a future build, ARMv7 disassembly works again automatically.
- **No external plugins.** Desktop plugins are loose `.dll`s loaded from a `Plugins`
  folder, which doesn't exist on Android. Only the built-in core plugin (instruction
  sets, binary parsers, output formats, processing layers) is available.
- **No WASM input or `*.framework.js` picker** yet, hence no WASM output formats.
- **Keep the app in the foreground while a dump runs.** The run happens in the
  activity (with a wake lock); putting the app in the background for a long time may
  get the process killed by Android. A foreground service is the known fix — see below.
- **Big games are big.** A full `dll_il_recovery` run over a large game can take a
  long time and a lot of RAM on a phone. Start with `dummydll` to sanity-check a game,
  and leave low-memory mode on.
- Trimming and AOT compilation are off (see the comments in
  `Cpp2IL.Android.csproj`), so the APK is bigger than it needs to be.

## Building

Prerequisites: the .NET 10 SDK, a JDK 17, and the Android workload + SDK:

```bash
dotnet workload install android
```

Then build for a real device (arm64) or for the x86_64 emulator:

```bash
# arm64 (physical devices) — outputs a debug-signed APK you can `adb install`
dotnet build Cpp2IL.Android/Cpp2IL.Android.csproj -c Release -f net10.0-android -r android-arm64

# x86_64 (emulators) — note this RID is spelled android-x64
dotnet build Cpp2IL.Android/Cpp2IL.Android.csproj -c Release -f net10.0-android -r android-x64
```

`dotnet build` (without `-r`) builds the RIDs listed in the csproj
(`android-arm64;android-x64`). Signed release distribution builds need a real
keystore (`AndroidSigningKeyStore`, `AndroidSigningStorePass`, `AndroidSigningKeyAlias`,
`AndroidSigningKeyPass` MSBuild properties) — that's intentionally not wired up;
CI builds are debug-signed and for testing/sideloading only.

CI: `.github/workflows/android.yml` builds arm64 and x86_64 APKs on changes to the
Android project or Cpp2IL.Core and uploads them as workflow artifacts.

This project is deliberately **not** in `Cpp2IL.slnx`: that would force every desktop
contributor to install the Android workload to restore the solution. Open/build
`Cpp2IL.Android/Cpp2IL.Android.csproj` directly.

## Architecture notes

- `Cpp2IL.Android` is a thin shell: `MainActivity` (programmatic UI, SAF picker,
  log view backed by Cpp2IL.Core's static `Logger` events) and `Cpp2IlRunner`
  (the pipeline, mirroring the desktop `Program.MainWithArgs` without console/`Exit`).
- It references Cpp2IL.Core's existing `net10.0` build — no Android-specific target
  framework was added to the libraries, so desktop builds are unaffected.
- `Cpp2IlApi.Init(pluginsDir: null)` skips loose-DLL plugin loading (there is no
  `Plugins` folder on device); the built-in core plugin is compiled in and discovered
  by the existing assembly scan. Init/registration is now idempotent because, unlike
  the CLI, this process runs Cpp2IL repeatedly.
- APK/XAPK extraction (`Cpp2IL.Core.Utils.ApkGameExtractor`) is shared with the
  desktop CLI and covered by `Cpp2IL.Core.Tests/ApkGameExtractorTests` — those tests
  run on desktop CI, no device needed.

## TODO / future work

- Foreground service (with notification) so long dumps survive backgrounding.
- Let the user pick an output folder via SAF (needs the output formats to write
  through document streams, or a tree-Uri-to-path resolver).
- Ship Android Capstone native libs (or a managed ARMv7 disassembler) for full
  armeabi-v7a support.
- Signed release builds in CI (keystore from secrets), and enabling trimming/AOT
  once plugin registration is explicit rather than reflection-scanned.
- Picking an already-extracted game folder / `libil2cpp.so` + `global-metadata.dat`
  pair, and an in-app output folder browser/zip export.
