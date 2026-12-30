# Stavefall Developer Guide

This guide covers prerequisites, reproducible builds, CI/static quality gates, testing, WinUI 3 portable and MSIX packaging for `win-x64` and `win-arm64`, diagnostic logging, repository layout, timing/grading internals, and extending `PracticeEngine` with a new practice mode.

---

## 1. Prerequisites & Toolchain Pinning

- **OS:** Windows 10 version 1809 (build 17763) or later / Windows 11 (`win-x64` or `win-arm64`)
- **SDK:** [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), pinned via `global.json` (`10.0.404`, `"rollForward": "latestFeature"`, `"allowPrerelease": false`)
- **Shell:** PowerShell 7 (`pwsh`) or Windows PowerShell 5.1
- **Windows App SDK / Build Tools:** `Microsoft.WindowsAppSDK 2.7.2` (restored via NuGet); `makeappx.exe` and `makepri.exe` from the Windows 10/11 SDK (or NuGet `Microsoft.Windows.SDK.BuildTools` fallback) for MSIX packaging

### Automatic `.NET 10 SDK` Discovery (`build.ps1`)
On workstations where system `PATH` only points to older `.NET` runtimes (for example, `C:\Program Files\dotnet`) and `.NET 10` is installed per-user, `build.ps1` automatically resolves a `global.json`-compatible SDK in this order:
1. `dotnet` on `PATH`
2. `%DOTNET_ROOT%\dotnet.exe`
3. `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`
4. `%ProgramFiles%\dotnet\dotnet.exe`
5. `%USERPROFILE%\.dotnet\dotnet.exe`

When invoking `dotnet` manually on such a host, prepend `%LOCALAPPDATA%\Microsoft\dotnet` to `PATH` (or set `DOTNET_ROOT`).

### Static Analysis, Code Style & Version Metadata (`Directory.Build.props`)
`Directory.Build.props` enforces consistent defaults across `Stavefall.sln`:
- Default `<TargetFramework>net10.0</TargetFramework>` for pure managed projects (`Stavefall.Core`, `Stavefall.Midi`, `Stavefall.Core.Tests`); Windows App SDK / WinUI 3 projects (`Stavefall.App`, `Stavefall.App.Tests`, `Stavefall.E2E.Tests`, `Stavefall.Benchmarks`) override `<TargetFramework>` to `net10.0-windows10.0.19041.0` (`<SupportedOSPlatformVersion>10.0.17763.0</SupportedOSPlatformVersion>`).
- `<Nullable>enable</Nullable>`, `<ImplicitUsings>enable</ImplicitUsings>`, `<GenerateDocumentationFile>true</GenerateDocumentationFile>` (all public APIs in `src/` require XML doc comments).
- `<AnalysisMode>Recommended</AnalysisMode>`, `<EnforceCodeStyleInBuild>true</EnforceCodeStyleInBuild>`, and `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.
- `<RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>` for deterministic NuGet restores (during single-RID `--self-contained true` publishes, `NuGetLockFilePath` automatically redirects into `obj/` so RID-specific runtime/Crossgen2 packs do not overwrite committed solution `packages.lock.json` files).
- Release version metadata: `<Version>`, `<AssemblyVersion>`, `<FileVersion>`, `<InformationalVersion>`, and `<Product>Stavefall</Product>` are centrally pinned in `Directory.Build.props` (for example `1.4.0` for the v1.4.0 release).

Code formatting and analyzer rules are configured in root `.editorconfig` and verified by `dotnet format Stavefall.sln --verify-no-changes`.

---

## 2. Build, Test, and Publish Commands

### Canonical All-in-One Script (`build.ps1`)

Run from the repository root (`Stavefall`):

```powershell
# Resolve .NET 10 SDK, locked-mode restore, verify win-x64/win-arm64 assets,
# verify formatting, build Release (0W/0E), run Core.Tests and App.Tests,
# publish hook-free WinUI 3 folder-in-zip archives into dist/, run host-runnable
# E2E.Tests, and execute the non-blocking PerformanceTarget pass
pwsh -File build.ps1
```

Useful `build.ps1` switches:
- `-SkipPublish` — Build and test without producing `dist\*.zip` (automatically excludes E2E tests tagged `Category=PublishedArtifacts`).
- `-SkipTests` — Skip `Stavefall.Core.Tests`, `Stavefall.App.Tests`, and `Stavefall.E2E.Tests`.
- `-SkipE2E` — Skip `Stavefall.E2E.Tests` only.
- `-SkipFormat` — Skip `dotnet format Stavefall.sln --verify-no-changes` (not recommended).
- `-IncludePerformanceTests` — Make `Category=PerformanceTarget` tests blocking (see [Performance targets](#performance-targets)).
- `-SkipPerformanceTests` — Do not run `Category=PerformanceTarget` tests.
- `-IncludeArm64VmTests` — Force-run `Category=Arm64Vm` E2E tests (`T3_R5_04`) even if QEMU/ARM64 VM is not detected.
- `-VerifyArm64` — After publishing, execute `scripts\verify-arm64.ps1` inside a prepared Windows 11 ARM64 QEMU VM and write `dist\arm64_smoke_telemetry.json`.
- `-EnableBenchmarkHook` — Opt-in switch (`-p:EnableBenchmarkHook=true`, default `$false`) for benchmark or ARM64 smoke verification builds only. **Never use for end-user release distribution.**

What `build.ps1` checks automatically:
- **`Verify-ProjectAssets`:** Forbids `Melanchall.DryWetMidi.*` and `Avalonia.*` in `Stavefall.App`, `Stavefall.Core`, and `Stavefall.Midi`; requires `Microsoft.WindowsAppSDK` and `SkiaSharp.Views.WinUI` in `Stavefall.App`; checks that `Stavefall.Core` and `Stavefall.Midi` resolve **0** native assets; and confirms `Stavefall.App` resolves only matching-RID native DLLs under `net10.0-windows10.0.19041.0/win-x64` and `net10.0-windows10.0.19041.0/win-arm64`.
- **`Assert-NoBenchmarkHook`:** When `-EnableBenchmarkHook` is `$false` (default), scans the compiled `Stavefall.App.dll` to guarantee zero `BenchmarkHook` type metadata or `STAVEFALL_BENCHMARK_*` strings are present in user-facing release archives.
- **Payload Hygiene, Size & Version Gates:** Verifies absence of `*DryWetMidi*` files and `Melanchall.DryWetMidi` entries in `Stavefall.App.deps.json` and publish output; verifies required assets (`Stavefall.App.exe`, `Stavefall.App.dll`, `resources.pri`, `THIRD_PARTY_NOTICES.md`, `LICENSE.txt`, `Assets\Fonts\Bravura.otf`); verifies non-zero Win32 `FileVersion` metadata; and enforces the **`< 150 MiB` (`157,286,400` bytes)** limit on each portable folder-in-zip archive (`dist\Stavefall-win-x64.zip` and `dist\Stavefall-win-arm64.zip`).

### Manual `dotnet` Commands

```powershell
# Deterministic locked-mode restore
dotnet restore Stavefall.sln --locked-mode

# Verify code formatting matches .editorconfig
dotnet format Stavefall.sln --verify-no-changes --no-restore

# Build all projects in Stavefall.sln (src/, Core.Tests, App.Tests, E2E.Tests, Benchmarks)
dotnet build Stavefall.sln -c Release -p:Platform=x64 --no-restore

# Run Core unit & WinMM smoke tests (tests/Stavefall.Core.Tests)
dotnet test tests/Stavefall.Core.Tests/Stavefall.Core.Tests.csproj -c Release --no-build

# Run WinUI 3 App, Audio, MusicXML, Localization & Renderer tests (tests/Stavefall.App.Tests)
dotnet test tests/Stavefall.App.Tests/Stavefall.App.Tests.csproj -c Release -p:Platform=x64 --no-build

# Run host-runnable E2E tests (excludes ARM64 QEMU VM test T3_R5_04 on x64 hosts without QEMU)
dotnet test tests/Stavefall.E2E.Tests/Stavefall.E2E.Tests.csproj -c Release -p:Platform=x64 --no-build --filter "Category!=Arm64Vm"

# Run E2E tests without rebuilding dist/*.zip archives
dotnet test tests/Stavefall.E2E.Tests/Stavefall.E2E.Tests.csproj -c Release -p:Platform=x64 --no-build --filter "Category!=Arm64Vm&Category!=PublishedArtifacts"

# Generate Store & documentation screenshots (WinUI 3 Capture Matrix)
$env:STAVEFALL_STORE_SCREENSHOTS_DIR = "$PWD\artifacts\store-screenshots"
$env:STAVEFALL_DOCS_IMAGES_DIR = "$PWD\docs\images"
dotnet test tests/Stavefall.E2E.Tests/Stavefall.E2E.Tests.csproj -c Release -p:Platform=x64 --filter Category=StoreScreenshots

# Run every test project in Stavefall.sln
dotnet test Stavefall.sln -c Release -p:Platform=x64 --no-build --filter "Category!=Arm64Vm"

# Security audit for known NuGet vulnerabilities (including transitive packages)
dotnet list Stavefall.sln package --vulnerable --include-transitive
```

### Publishing `win-x64` and `win-arm64` Individually (WinUI 3 Folder-in-Zip)

```powershell
# Publish user-facing self-contained WinUI 3 folder win-x64 (BenchmarkHook disabled by default)
dotnet publish src/Stavefall.App/Stavefall.App.csproj `
  -c Release -r win-x64 -p:Platform=x64 --self-contained true `
  -p:WindowsPackageType=None `
  -p:WindowsAppSDKSelfContained=true `
  -p:PublishSingleFile=false `
  -p:PublishReadyToRun=true `
  -p:PublishReadyToRunComposite=false `
  -p:PublishTrimmed=false `
  -p:EnableBenchmarkHook=false `
  -p:DebugType=none -p:DebugSymbols=false `
  -o dist/publish-win-x64

# Publish user-facing self-contained WinUI 3 folder win-arm64 (BenchmarkHook disabled by default)
dotnet publish src/Stavefall.App/Stavefall.App.csproj `
  -c Release -r win-arm64 -p:Platform=ARM64 --self-contained true `
  -p:WindowsPackageType=None `
  -p:WindowsAppSDKSelfContained=true `
  -p:PublishSingleFile=false `
  -p:PublishReadyToRun=true `
  -p:PublishReadyToRunComposite=false `
  -p:PublishTrimmed=false `
  -p:EnableBenchmarkHook=false `
  -p:DebugType=none -p:DebugSymbols=false `
  -o dist/publish-win-arm64
```

Output release archives created by `build.ps1`:
- `dist\Stavefall-win-x64.zip` (`< 150 MiB` / `157,286,400` bytes)
- `dist\Stavefall-win-arm64.zip` (`< 150 MiB` / `157,286,400` bytes)

---

## 3. Dependency Reproducibility, `BenchmarkHook`, CI & Local Fixtures

### NuGet Lock Files (`packages.lock.json`) and `xunit` v2 Pinning
- Every project commits a `packages.lock.json` file; `build.ps1` and CI restore with `--locked-mode` for deterministic dependency graphs.
- To update packages intentionally, edit the `.csproj` version, run `dotnet restore Stavefall.sln --force-evaluate`, review the `packages.lock.json` diffs, and update `THIRD_PARTY_NOTICES.md`.
- **`xunit 2.9.3` (`Legacy` deprecation notice):** `dotnet list package --deprecated` reports `xunit 2.9.3` as Legacy (recommending `xunit.v3`). Stavefall intentionally pins `xunit 2.9.3` via `packages.lock.json` across `Stavefall.Core.Tests`, `Stavefall.App.Tests`, and `Stavefall.E2E.Tests` for consistent test-runner compatibility (`xunit.runner.visualstudio 2.8.2`). All runtime and test packages have **0 known CVEs** (`dotnet list Stavefall.sln package --vulnerable --include-transitive`).

### `EnableBenchmarkHook` Build Flag
- `src/Stavefall.App/BenchmarkHook.cs` provides automated startup, UI scenario, and screenshot telemetry driven by `STAVEFALL_BENCHMARK_*` environment variables for `Stavefall.Benchmarks`, `StoreScreenshots`, and `scripts/verify-arm64.ps1`.
- In `Stavefall.App.csproj`, `<EnableBenchmarkHook>` defaults to `false` in **all** configurations (`Debug` and `Release`). When `false`, `BenchmarkHook.cs` is removed from compilation (`Compile Remove`) and all call sites are `#if STAVEFALL_BENCHMARK_HOOK`-gated out, so user-facing `dist/Stavefall-win-*.zip` and `dist/msix/*.msix*` binaries contain zero benchmark code and ignore `STAVEFALL_BENCHMARK_*` variables.
- Automated benchmark harnesses, `StoreScreenshots`, and `scripts/verify-arm64.ps1` build an isolated temporary executable with `-p:EnableBenchmarkHook=true`.

### Continuous Integration (`.github/workflows/ci.yml`)
GitHub Actions runs on `windows-latest` for pushes and pull requests to `main`:
1. **`build-test-package` job:**
   - Installs the `.NET 10 SDK` from `global.json` with NuGet lockfile caching (`**/packages.lock.json`).
   - Restores `Stavefall.sln --locked-mode`.
   - Verifies formatting (`dotnet format Stavefall.sln --verify-no-changes --no-restore --verbosity minimal`).
   - Builds `Stavefall.sln` in `Release|x64` with `TreatWarningsAsErrors=true`, `AnalysisMode=Recommended`, `EnforceCodeStyleInBuild=true`, and `ContinuousIntegrationBuild=true`.
   - Fails the pipeline if `dotnet list Stavefall.sln package --vulnerable --include-transitive` reports any vulnerability.
   - Runs `Stavefall.Core.Tests` and `Stavefall.App.Tests` (`--filter "Category!=PerformanceTarget"`).
   - Publishes hook-free `win-x64` & `win-arm64` folder-in-zip archives via `./build.ps1 -SkipTests -SkipFormat`.
   - Runs `Stavefall.E2E.Tests --filter "Category!=Arm64Vm&Category!=PerformanceTarget"`.
   - Runs `Category=PerformanceTarget` across `Core.Tests`, `App.Tests`, and `E2E.Tests` in a separate, non-blocking step (`continue-on-error: true`).
   - Uploads `.trx` test results and both release zips (`Stavefall-win-x64.zip`, `Stavefall-win-arm64.zip`).
2. **`msix` job** (`needs: build-test-package`):
   - Runs `./scripts/build-msix.ps1` to produce unsigned `x64`, `arm64`, and `.msixbundle` packages with placeholder identity and uploads `dist/msix/*.msixbundle`.

### Performance targets
Tests that assert wall-clock timing or throughput (frame budgets, scheduler jitter, import speed, memory under load) carry `[Trait("Category", "PerformanceTarget")]`. Their result depends on how busy the machine is, so they do not block a build: `build.ps1` and CI run them after the blocking suites and report a miss as a warning. Deterministic checks (zero allocations, handle counts, bounded waits that only guard against hangs) stay in the blocking suites. Run the targets on an idle machine before a release, and make them blocking with `.\build.ps1 -IncludePerformanceTests` when you want a gate.

### Application Logging & Crash Diagnostics
- **Default log directory:**
  - **Unpackaged / portable builds:** `%LOCALAPPDATA%\Stavefall\logs\` (or `%STAVEFALL_DATA_DIR%\logs\` when `STAVEFALL_DATA_DIR` is set for isolated testing).
  - **Packaged MSIX builds:** `%LOCALAPPDATA%\Packages\<PackageFamilyName>\LocalCache\Local\Stavefall\logs\`. `PackagedStoragePaths.ResolveOpenLogFolderPath` resolves the real physical directory when users click **Settings → Open Logs**.
- **Rolling application logs (`RollingFileLogSink`):** `stavefall-YYYYMMDD[.N].log` — structured UTC timestamped lines written asynchronously via a non-blocking bounded `Channel<LogWorkItem>` (`4096` capacity) on background writer thread `Stavefall.LogWriter`, rolling at `2 MiB` with the 5 newest files retained. `AppLogTraceListener` bridges `System.Diagnostics.Trace.Listeners` into `RollingFileLogSink`.
- **Crash reports (`CrashReporter`):** `crash-YYYYMMDD-HHmmss-fff-<pid>.log` — registered on `AppDomain.CurrentDomain.UnhandledException`, `TaskScheduler.UnobservedTaskException`, and WinUI 3 `Microsoft.UI.Xaml.Application.UnhandledException` (attached in `App.xaml.cs`), retaining the 10 newest reports and recording app version (`AppVersionInfo`), OS/arch, memory snapshot, and full exception chain after bounded flushes (`750 ms` persistence flush and `1500 ms` log-sink flush).

### ARM64 VM Verification (`scripts/verify-arm64.ps1`)
- `T3_R5_04` (`Category=Arm64Vm`) verifies genuine `win-arm64` execution either natively on an ARM64 Windows machine (launching the hook-free release exe via `LiveProcessProbe`) or on an x64 host via QEMU (`qemu-system-aarch64.exe` + a prepared Windows 11 ARM64 VM in `%STAVEFALL_ARM64_VM_DIR%` or `%LOCALAPPDATA%\Stavefall\arm64-vm` containing `win11-arm64.qcow2`, `vars.qcow2`, and `edk2-aarch64-code.fd`).
- Run `.\build.ps1 -VerifyArm64` (or `.\scripts\verify-arm64.ps1`) on hosts with QEMU + VM image prepared to produce `dist\arm64_smoke_telemetry.json`. On standard x64 hosts without QEMU, `build.ps1` and CI automatically exclude `Category=Arm64Vm` and log the reason.

### Local-Only Developer MIDI Files (`local-fixtures/`)
- Third-party MIDI files used for optional repertoire verification go in `local-fixtures/` (git-ignored, as are root `/*.mid` and `/*.midi` files). They are **never** committed or packaged, because they are not redistributable.
- Tests that use them (`E2ERepoPaths.GetLocalVerificationFilePath`, `MidiFileImporterTests`) skip that part silently when the files are absent, so CI and fresh clones need nothing extra.
- All tracked MIDI fixtures live in `samples/` (3 original, non-copyrighted files: `c_major_scale.mid`, `simple_two_hands.mid`, `tempo_and_meter_changes.mid`) and `benchmarks/generated/`.

---

## 3a. Packaging for the Microsoft Store (MSIX)

Stavefall ships to the Store as an unsigned `.msixbundle` (`x64` + `arm64`); Microsoft signs it after certification.

1. In Partner Center, reserve the name **Stavefall** (Apps and games > New product > MSIX or PWA app).
2. Open **Product management > Product identity** and copy `Package/Identity/Name`, `Package/Identity/Publisher` and `Package/Properties/PublisherDisplayName` into `packaging/msix/identity.json`; set `isPlaceholder` to `false`.
3. From an elevated PowerShell with the Windows 10/11 SDK installed, run `.\scripts\build-msix.ps1 -ForStore -RunWack`. It publishes each runtime as a self-contained WinUI 3 folder (`PublishSingleFile=false`, `-p:AllowedReferenceRelatedFileExtensions=none`), verifies `Verify-ProjectAssets` and `Assert-NoBenchmarkHook`, lays out `AppxManifest.xml` and `packaging/msix/Images`, merges MRT Core resources into a single unified `resources.pri` via `makepri.exe` (no split `resources.scale-*.pri` files), packs and bundles with `makeappx.exe`, then runs the Windows App Certification Kit.
4. Upload `dist\msix\Stavefall_<version>.msixbundle` in the submission's **Packages** step.

To try the package locally before submitting, run `.\scripts\build-msix.ps1 -SignForLocalTest`, trust the exported `dist\msix\Stavefall-local-test.cer` once under *Local Machine > Trusted People*, and double-click the bundle.

MSIX packaging details & gates:
- **SDK tool fallback:** `scripts/build-msix.ps1` discovers `makeappx.exe`, `makepri.exe`, and `signtool.exe` under `Windows Kits\10\bin`, automatically falling back to the NuGet `microsoft.windows.sdk.buildtools` package cache when the full Windows SDK is not installed globally.
- **Size gates:** Unpacked layout `<= 280 MiB` (`293,601,280` bytes) per architecture, single `.msix` `< 200 MiB` (`209,715,200` bytes), and dual `.msixbundle` `< 350 MiB` (`367,001,600` bytes).
- **Version & data:** The package version is `<Version>` from `Directory.Build.props` plus `.0` (for example `1.4.0.0`); the Store reserves the fourth field. Packaged apps write `%LOCALAPPDATA%\Stavefall` into the package's private `LocalCache`; uninstalling removes it (stated in `docs/privacy.md`).
- **Visual assets & CI:** Icons, MSIX tiles, and Store promotional art are generated from `branding/*.svg` by `python branding/generate-assets.py` (uses Inkscape with `rsvg-convert` fallback, plus Pillow, `pycairo`, and `numpy`); the outputs are committed. CI builds an unsigned bundle with the placeholder identity on every push (`msix` job) so packaging breaks are caught early.

---

## 4. Project Layout

```text
Stavefall\
├── Stavefall.sln                      # Includes src/, Core.Tests, App.Tests, E2E.Tests, Benchmarks
├── Directory.Build.props              # net10.0 default, Analyzers, LockFile, release Version, TreatWarningsAsErrors
├── global.json                        # Pins .NET 10 SDK (10.0.404, rollForward: latestFeature)
├── .editorconfig                      # Formatting + Roslyn analyzer configuration
├── .gitignore                         # Excludes bin/, obj/, dist/, TestResults/, *.log, root /*.mid
├── .gitattributes                     # LF/CRLF and binary asset rules
├── .github\workflows\ci.yml           # Windows CI pipeline (format, analyzers, CVE audit, tests, publish, msix)
├── build.ps1                          # Canonical SDK-resolving build, gate, test & portable zip publish script
├── LICENSE                            # MIT License
├── CHANGELOG.md                       # Keep a Changelog release notes
├── README.md
├── THIRD_PARTY_NOTICES.md
├── branding\                          # Vector logos (stavefall*.svg), generate-assets.py, and store\ promotional art
├── packaging\
│   └── msix\                          # AppxManifest.xml, identity.json, Images\ store/tile/icon assets
├── docs\
│   ├── images\                        # Rendered WinUI 3 application screenshots
│   ├── USER_GUIDE.md
│   ├── ARCHITECTURE.md
│   ├── DEVELOPER_GUIDE.md
│   ├── STORE_LISTING.md
│   ├── STORE_LISTING_LOCALIZED.md
│   ├── INVARIANTS_AND_PROOFS.md
│   ├── RELEASE_CHECKLIST.md
│   ├── index.md
│   ├── privacy.md
│   └── support.md
├── scripts\
│   ├── build-msix.ps1                 # Single-PRI MakePri + MakeAppx MSIX & .msixbundle packager
│   ├── build-store-import.py          # 8-language Partner Center Store CSV builder & validator
│   ├── make_starter_songs.py          # Deterministic generator for the 48 graded starter .mid pieces
│   ├── verify-arm64.ps1               # Optional QEMU Windows 11 ARM64 VM smoke runner
│   └── verify-branding-assets.py      # Branding, ICO, MSIX, and Store art assertion suite
├── samples\                           # Self-generated non-copyrighted test/demo MIDI files
│   ├── c_major_scale.mid
│   ├── simple_two_hands.mid
│   └── tempo_and_meter_changes.mid
├── benchmarks\
│   └── Stavefall.Benchmarks\          # Performance & memory benchmark harness (net10.0-windows10.0.19041.0)
├── src\
│   ├── Stavefall.Core\                # Pure managed IL, UI-free, P/Invoke-free domain, importers, engine, notation, storage
│   │   ├── Diagnostics\               # AppLog, ILogSink
│   │   ├── Engine\                    # PracticeEngine, PracticeOutputScheduler, PracticeRenderSnapshot, NoteGrader, HandSplitter, SectionLoop, SpeedTrainer, MetronomeScheduler
│   │   ├── Fingering\                 # PianoPlayerAutoFingerer, PianoPlayerHandOptimizer (Viterbi DP), AutoFingeringModels
│   │   ├── Midi\                      # IMidiInput, IMidiOutput, MidiFileImporter, MidiImportLimits, MidiInputEvent, MidiInputQueue, LatencyCalibrator
│   │   ├── Models\                    # SongModel, SongNote, SongTrack, BarMarker, Tempo/Time/Key changes, enums, PracticeRunResult
│   │   ├── Notation\                  # MusicXmlImporter, SheetMusicQuantizer, QuantizedScore, QuantizedMeasure, QuantizationGrid
│   │   ├── Practice\                  # ITimerResolutionProvider, NullTimerResolutionProvider
│   │   ├── Storage\                   # AtomicFileHelper, DataExport, JsonIndexStore, StavefallJsonContext, StoragePathCoordinator, StoragePathResolver, LibraryService, RunHistoryStore, SettingsStore
│   │   └── Timing\                    # IPracticeClock, StopwatchClock
│   ├── Stavefall.Midi\                # Windows MIDI I/O abstraction, WinMM backend, timer resolution & QWERTY fallback
│   │   ├── Interop\                   # WinMmInterop (winmm.dll P/Invoke, UTF-16 structs, pointer-width handles), ReentrantSpinGate
│   │   ├── Devices\                   # IMidiDeviceBackend, WinMmMidiBackend, WinMmMidiInput, WinMmMidiOutput, MidiDeviceManager, KeyboardMidiMapper, MidiBackendInfo
│   │   └── WinMmTimerResolutionProvider.cs
│   └── Stavefall.App\                 # WinUI 3 Fluent 2 shell + SkiaSharp.Views.WinUI controls + audio + localization + observability
│       ├── Assets\
│       │   ├── Fonts\Bravura.otf      # Bundled SMuFL music font (SIL OFL 1.1)
│       │   └── StarterSongs\          # 48 embedded graded starter .mid files (01..48) + README.md
│       ├── Audio\                     # BuiltInPianoSynth, BuiltInPianoMidiOutput, AudioMixer, WasapiAudioOutput, MetronomeAudioService
│       ├── Controls\                  # SkiaCanvasHost (SKSwapChainPanel/SKXamlCanvas), FallingNotesControl, SheetMusicControl, TopTimelineControl, AccuracyChartControl, CanvasAutomationPeers, SettingsCard, SkiaRenderCache, CanvasTheme, FluentSkiaTypography, SheetGlyphSet, WinUiSkiaControls, WrapPanel
│       ├── Converters\                # FluentConverters
│       ├── Diagnostics\               # AppDiagnostics, RollingFileLogSink, AppLogTraceListener, CrashReporter, AppVersionInfo
│       ├── Input\                     # AppInputTypes, KeyboardInputRouter
│       ├── Localization\              # LocalizationService, Strings
│       ├── Midi\                      # WinRtMidiBackend (Windows.Devices.Midi WinRT MIDI 1.0 BLE + multi-client)
│       ├── Platform\                  # PackagedStoragePaths, UiDialogGate, WinUiDispatcher, WinUiThemeService, Win32WindowSubclass, WinUiInputPaneHelper, WinUiKeyMapper
│       ├── Resources\                 # Strings.resx + 7 satellite locales (zh-CN, ja-JP, ko-KR, es-ES, fr-FR, de-DE, ar-SA)
│       ├── Styles\                    # Fluent2Tokens.xaml, Fluent2Controls.xaml
│       ├── Theming\                   # ContrastColors
│       ├── ViewModels\                # MainViewModel, LibraryViewModel, PracticeViewModel, ProgressViewModel, SettingsViewModel, CalibrationViewModel, PostRunSummaryViewModel, AutoFingeringDialogViewModel
│       ├── Views\                     # PracticeView, LibraryView, ProgressView, SettingsView, AutoFingeringDialog, CalibrationDialog, PostRunSummaryView, ShortcutsHelpOverlay (.xaml/.xaml.cs)
│       ├── MainWindow.xaml / MainWindow.xaml.cs # Main Fluent 2 window, MicaBackdrop, NavigationView, CompositionTarget.Rendering loop
│       ├── App.xaml / App.xaml.cs     # Application root, file-activation/CLI handling, Application.UnhandledException hook
│       ├── Program.cs                 # Entry point, AppDiagnostics, Skia cache limits, DispatcherQueueSynchronizationContext
│       ├── StarterSongs.cs            # First-launch 48-piece starter seeding
│       └── BenchmarkHook.cs           # Opt-in telemetry/screenshot hook (compiled only when EnableBenchmarkHook=true)
└── tests\
    ├── Stavefall.Core.Tests\          # xUnit core domain, MusicXML/MIDI import, engine, storage, and WinMM smoke tests
    ├── Stavefall.App.Tests\           # WinUI 3 app, BuiltInPianoSynth, localization/RTL, DataExport, starter songs, and Skia renderer tests
    └── Stavefall.E2E.Tests\           # 4-tier opaque-box E2E test suite + MSIX & StoreScreenshots verification
```

---

## 5. How Timing and Grading Work

1. **Callback Timestamping (`WinRtMidiBackend` / `WinMmMidiInput` / `KeyboardMidiMapper`):**  
   When a hardware MIDI message arrives from a WinRT BLE/multi-client port or on the native WinMM callback thread (`WinMmMidiInput.OnMidiInMessage`), the very first action is capturing `StopwatchClock.NowTicks` (`Stopwatch.GetTimestamp()`). `MidiInputEvent.TryFromRawMessage` ignores system real-time bytes (`0xF0..0xFF`, e.g., Active Sensing `0xFE`), normalizes `NoteOn(vel=0)` to `NoteOff`, and raises `MessageReceived` into `MidiInputQueue.Enqueue(...)`. `KeyboardMidiMapper` follows the exact same timestamp-and-enqueue path.

2. **Thread-Safe Lock-Free/Bounded Handoff (`MidiInputQueue`):**  
   `MidiInputQueue` stores up to `4096` `MidiInputEvent` structs in a pre-allocated ring buffer, tracking CC 64 sustain state and a `ResetSequence` counter so `Clear()` never races with `DrainTo(_drainBuffer, out resetSequence, out isSustainPressed)`.

3. **Anchor-Preserving Engine Clock (`PracticeEngine.Update`):**  
   `MainWindow.OnCompositionRendering` (subscribed to `CompositionTarget.Rendering` for display VSync, with a 50 ms `DispatcherQueueTimer` fallback when minimized) calls `MainViewModel.StepFrame(_clock.NowTicks)` only when `ShouldContinueRendering()` is `true` (idle state detaches the render loop for ~0% idle CPU). Inside `PracticeEngine.Update(long nowTicks)`:
   - Song time advances from an explicit anchor:  
     `songTimeMs = _anchorSongMs + _clock.TicksToMilliseconds(nowTicks - _anchorTicks) * _tempoScale`.
   - Changing tempo via `SetTempoPercent` re-anchors `_anchorSongMs` and `_anchorTicks` at `nowTicks` so the playhead never jumps forward or backward.
   - Events drained from `MidiInputQueue` are sorted by `TimestampTicks` and processed chronologically against their exact arrival tick rather than the UI frame tick.
   - Scheduled accompaniment and metronome outputs run on `StopwatchOutputScheduler`, which requests high-resolution OS timer periods through `ITimerResolutionProvider` (backed by `WinMmTimerResolutionProvider` on Windows) and dispatches to `BuiltInPianoMidiOutput` (`BuiltInPianoSynth` + `AudioMixer` + `WasapiAudioOutput`), external MIDI Out, or GS Wavetable.

4. **Latency-Compensated Grading (`NoteGrader`):**  
   For each incoming `NoteOn` in `PlayAlong` mode, `NoteGrader` computes the target note's real-millisecond time relative to the anchor (`targetRealMs = (note.StartTimeMs - anchorSongMs) / tempoScale`) and subtracts the user's calibrated `GradingWindows.LatencyOffsetMs`:
   ```text
   deltaRealMs = (inputRealMs - LatencyOffsetMs) - targetRealMs
   ```
   The nearest pending active-hand note of the matching pitch within `OkMs` (default `±150 ms`) is graded `Perfect` (`±50 ms`), `Good` (`±100 ms`), or `OK` (`±150 ms`). If no matching pending note exists, `RecordWrongNoteAt` increments `WrongNoteCount`, resets `Combo`, and records a `WrongNoteMarker` without stopping playback. Any unhit pending note whose `deltaRealMs > OkMs` expires via `TryExpireNextMissedNote` as `NoteGrade.Miss`.

5. **Zero-Allocation Snapshot & Rendering (`PracticeRenderSnapshot`, `SkiaCanvasHost`):**  
   `PracticeEngine` writes all state (playhead, active input/output keys, Wait targets, hit/miss flashes, note grades, hand assignments, wrong-note markers) into pre-allocated arrays inside `PracticeRenderSnapshot`. WinUI 3 Skia controls (`FallingNotesControl`, `SheetMusicControl`, `TopTimelineControl`, `AccuracyChartControl`) inherit from `SkiaCanvasHost` (XAML-synchronized `SKXamlCanvas` by default for tear-free layout and view-mode transitions, with opt-in GPU `SKSwapChainPanel` via `STAVEFALL_GPU_CANVAS=1`), use pre-cached `SKPaint`/`SKFont`/`SKTextBlob` resources (`SkiaRenderCache`), and expose UI Automation via `CanvasAutomationPeers`.

---

## 6. How to Add a New Practice Mode

Follow these steps to add a new mode (for example, `PracticeMode.TempoRamp` or `PracticeMode.Flashcard`) while keeping `Stavefall.Core` UI-free and zero-allocation:

1. **Extend the `PracticeMode` enum** (`src/Stavefall.Core/Models/PracticeModels.cs`):
   Add the new enum value with XML doc comments. Keep existing integer values unchanged so persisted `runs.json` entries remain backward-compatible.

2. **Update hand auto-play rules** (`src/Stavefall.Core/Engine/HandSplitter.cs`):
   Update `HandSplitter.ShouldAutoPlay(...)` to specify whether active-hand or inactive-hand notes should auto-play via `IMidiOutput` in your new mode.

3. **Implement engine behavior** (`src/Stavefall.Core/Engine/PracticeEngine.cs`):
   - Handle transitions into/out of the new mode in `SetMode(PracticeMode)`.
   - Add mode-specific input, grading, or playhead rules in `ProcessCountInPhase`, `ProcessActivePlaybackPhase`, `StepAudioAndGradingTo`, `HandleLoopWrap`, and `CompleteSongNaturally`.
   - Decide in `BuildAndPersistRunResult` / `PersistRunResult` whether runs in the new mode should be recorded to `RunHistoryStore` and `LibraryService`.
   - Update `PracticeRenderSnapshot` (`src/Stavefall.Core/Engine/PracticeRenderSnapshot.cs`) if the mode exposes new HUD or visual overlay state (using primitive fields or pre-allocated arrays—never per-frame allocations).

4. **Expose the mode in the UI** (`src/Stavefall.App`):
   - Add the new value to `PracticeViewModel.AvailableModes` (`src/Stavefall.App/ViewModels/PracticeViewModel.cs`) and update `SyncFromSnapshot` (for example `IsGradedMode` / `AccuracyText` behavior).
   - Add localized labels in all 8 `.resx` catalogs (`Strings.resx`, `Strings.zh-CN.resx`, `Strings.ja-JP.resx`, `Strings.ko-KR.resx`, `Strings.es-ES.resx`, `Strings.fr-FR.resx`, `Strings.de-DE.resx`, `Strings.ar-SA.resx`), `LocalizationService.cs`, and `FluentConverters.cs` (`PracticeModeDisplayConverter`).
   - If needed, add mode-specific visual cues or HUD elements in `PracticeView.xaml`, `FallingNotesControl.cs`, or `SheetMusicControl.cs`.
   - Update `ProgressRunItemViewModel` / `PostRunSummaryViewModel` only if special formatting is required.

5. **Add unit and E2E tests** (`tests/Stavefall.Core.Tests`, `tests/Stavefall.App.Tests`, & `tests/Stavefall.E2E.Tests`):
   - Write deterministic tests in `tests/Stavefall.Core.Tests/PracticeEngineTests.cs` using a fake `IPracticeClock`, `MidiInputQueue`, and mock `IMidiOutput` (no hardware piano required).
   - Add ViewModel/localization/renderer tests in `tests/Stavefall.App.Tests` and integration assertions in `tests/Stavefall.E2E.Tests`.
   - Run `.\build.ps1 -SkipPublish` (or full `.\build.ps1`) to verify formatting, `AnalysisMode=Recommended` zero-warning compliance, and 100% passing tests.
