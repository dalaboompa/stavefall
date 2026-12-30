# Stavefall Architecture

Stavefall separates UI-free, P/Invoke-free music, timing, grading, and storage logic (`Stavefall.Core`) from Windows MIDI and multimedia timer interop (`Stavefall.Midi`) and the WinUI 3 / Windows App SDK Fluent 2 desktop shell (`Stavefall.App`). Every timing decision is driven by a monotonic `Stopwatch` clock rather than UI frame timers, and real-time Skia controls (`SkiaSharp.Views.WinUI` via XAML-synchronized `SKXamlCanvas` with opt-in GPU `SKSwapChainPanel`) read pre-allocated buffers so active practice runs without per-frame heap allocations.

---

## 1. Use Case Overview

Users interact with Stavefall using a class-compliant USB MIDI keyboard, a Bluetooth Low Energy (BLE) MIDI piano (`WinRtMidiBackend` + `WinMmMidiBackend`), or the built-in QWERTY **PC Piano** fallback—with responsive **Built-in Piano** audio (`BuiltInPianoSynth` over WASAPI) enabled out of the box. Inside the Fluent 2 shell (`MicaBackdrop`, `NavigationView`), users can browse 48 graded starter pieces, import MIDI or MusicXML scores (with `1–5` fingerings), calibrate input latency, practice with multiple feedback modes and visualizations, review saved scores and loop worst bars, export/restore `.zip` backups, and switch themes or localized languages (including Right-to-Left `ar-SA`).

```mermaid
flowchart LR
    User(["User"])
    Piano(["USB / BLE MIDI Piano"])
    PcKeys(["PC Piano Keyboard Fallback"])

    UC1(["Import MIDI / MusicXML & Manage 48+ Songs - LibraryView / LibraryService"])
    UC2(["Connect Piano, Audio Output & Calibrate - MidiDeviceManager / BuiltInPianoSynth / CalibrationDialog"])
    UC3(["Practice Piano - PracticeView / PracticeEngine"])
    UC4(["Switch Falling Notes & Sheet Music - FallingNotesControl / SheetMusicControl"])
    UC5(["Review Scores & Loop Worst Bar - PostRunSummaryView / ProgressView"])
    UC6(["Configure Settings, Backup & RTL Locale - SettingsView / DataExport / LocalizationService"])

    User --> UC1
    User --> UC2
    User --> UC3
    User --> UC4
    User --> UC5
    User --> UC6
    Piano --> UC2
    Piano --> UC3
    PcKeys --> UC2
    PcKeys --> UC3
```

---

## 2. Component Dependencies

`Stavefall.Core` and `Stavefall.Midi` are pure managed IL libraries with **zero third-party NuGet dependencies** and **zero native binaries**. `Stavefall.Core` parses Standard MIDI Files directly with a zero-allocation span decoder (`MidiFileImporter`) and MusicXML files with `MusicXmlImporter`, computes offline 1–5 piano fingerings via its pure-managed `Stavefall.Core/Fingering/` engine (`PianoPlayerAutoFingerer` / `PianoPlayerHandOptimizer` with exact Viterbi DP), and defines the `AppLog` / `ILogSink` diagnostic facade (`Stavefall.Core.Diagnostics`) and `ITimerResolutionProvider` / `NullTimerResolutionProvider` timing contract (`Stavefall.Core.Practice`). `Stavefall.Midi` provides the pure-managed `IMidiDeviceBackend` aggregation layer (`MidiDeviceManager`, `WinMmMidiBackend`, `KeyboardMidiMapper`, `WinMmTimerResolutionProvider`) over inbox `winmm.dll` P/Invoke (synchronized with zero-kernel-handle `ReentrantSpinGate`). `Stavefall.App` wires WinUI 3 (`Microsoft.WindowsAppSDK 2.7.2`), `CommunityToolkit.Mvvm`, `SkiaSharp.Views.WinUI`, `WinRtMidiBackend` (`Windows.Devices.Midi` WinRT MIDI 1.0), `BuiltInPianoSynth` / `WasapiAudioOutput`, `LocalizationService` (8-language `.resx` + RTL), `Bravura.otf`, and production observability (`AppDiagnostics`, `RollingFileLogSink`, `CrashReporter`, `PackagedStoragePaths`) on top of both libraries.

```mermaid
flowchart TB
    App["Stavefall.App (WinUI 3 Shell, Views, ViewModels, Controls, Audio, Midi, Localization, Diagnostics)"]
    Midi["Stavefall.Midi (IMidiDeviceBackend, WinMmMidiBackend, MidiDeviceManager, KeyboardMidiMapper, WinMmTimerResolutionProvider, WinMmInterop)"]
    Core["Stavefall.Core (Models, MidiFileImporter, MusicXmlImporter, Fingering, PracticeEngine, SheetMusicQuantizer, DataExport, Storage, Diagnostics)"]

    WinAppSdk["Microsoft.WindowsAppSDK (WinUI 3, MicaBackdrop, NavigationView, Windows.Devices.Midi WinRT)"]
    Skia["SkiaSharp.Views.WinUI (SKXamlCanvas / opt-in SKSwapChainPanel) & SkiaSharp"]
    Mvvm["CommunityToolkit.Mvvm"]
    Audio["BuiltInPianoSynth / AudioMixer / WasapiAudioOutput (WASAPI + waveOut fallback)"]
    Bravura["Assets/Fonts/Bravura.otf (SIL OFL 1.1)"]
    WinMm["winmm.dll (Windows Multimedia API)"]

    App --> Midi
    App --> Core
    App --> WinAppSdk
    App --> Skia
    App --> Mvvm
    App --> Audio
    App --> Bravura
    Midi --> Core
    Midi --> WinMm
```

---

## 3. Core Domain Model

An imported MIDI (`.mid`, `.midi`) or MusicXML (`.musicxml`, `.mxl`, `.xml`) file becomes an immutable `SongModel` containing sorted `SongNote` events (with optional `1–5` fingerings from MusicXML stored in `SongModel.NoteFingerings` or generated offline via `Stavefall.Core.Fingering` and mapped onto `QuantizedNotehead.Fingering`), per-track `SongTrack` metadata, piecewise `TempoChange` / `TimeSignatureChange` / `KeySignatureChange` maps, sustain pedal events (`CC64`), and measure `BarMarker` entries. During practice, `PracticeEngine` (which implements `IDisposable`) coordinates `NoteGrader`, `SectionLoop`, `SpeedTrainer`, `MetronomeScheduler`, and `StopwatchOutputScheduler` (consuming `ITimerResolutionProvider`) to update a pre-allocated `PracticeRenderSnapshot`, while `SheetMusicQuantizer` derives a `QuantizedScore` (including beat-level triplet quantization, beat-boundary splitting, and cross-bar tie tracking) for grand-staff notation rendering.

```mermaid
classDiagram
    class SongModel {
        +string Id
        +string Title
        +int Ppqn
        +double DurationMs
        +IReadOnlyDictionary~int, byte~? NoteFingerings
        +TickToTimeMs(tick) double
    }
    class SongTrack {
        +int TrackIndex
        +string Name
        +int NoteCount
        +HandAssignment DefaultHand
    }
    class SongNote {
        +int Index
        +int NoteNumber
        +long StartTick
        +double StartTimeMs
        +double DurationMs
    }
    class BarMarker {
        +int BarNumber
        +long StartTick
        +long LengthTicks
        +double StartTimeMs
        +double EndTimeMs
    }
    class TempoChange {
        +long Tick
        +double TimeMs
        +double BeatsPerMinute
    }
    class TimeSignatureChange {
        +long Tick
        +int Numerator
        +int Denominator
    }
    class KeySignatureChange {
        +long Tick
        +sbyte Fifths
        +bool IsMinor
    }
    class PracticeEngine {
        +PracticeMode Mode
        +PracticeHand Hand
        +int TempoPercent
        +Play()
        +Pause()
        +Stop()
        +Update(nowTicks)
        +Dispose()
    }
    class NoteGrader {
        +GradingWindows Windows
        +int Combo
        +double AccuracyPercent
        +ProcessNoteOnAtTime(...) bool
    }
    class SectionLoop {
        +bool IsEnabled
        +int StartBar
        +int EndBar
        +Create(song, startBar, endBar) SectionLoop
    }
    class SpeedTrainer {
        +bool IsEnabled
        +double ThresholdPercent
        +int CleanPassCount
        +EvaluatePass(...) bool
    }
    class MetronomeScheduler {
        +double CountInTotalSongMs
        +TryGetNextPlaybackBeat(...) bool
    }
    class PracticeRenderSnapshot {
        +PracticeState State
        +double CurrentSongMs
        +ReadOnlySpan~NoteGrade~ NoteGrades
        +ReadOnlySpan~HandAssignment~ NoteHands
    }
    class QuantizedScore {
        +QuantizationGrid Grid
        +int TotalNoteheadCount
        +FindMeasureIndexAtSongMs(songMs) int
    }

    SongModel "1" *-- "*" SongTrack
    SongModel "1" *-- "*" SongNote
    SongModel "1" *-- "*" BarMarker
    SongModel "1" *-- "*" TempoChange
    SongModel "1" *-- "*" TimeSignatureChange
    SongModel "1" *-- "*" KeySignatureChange
    PracticeEngine --> SongModel : practices
    PracticeEngine *-- NoteGrader
    PracticeEngine *-- SectionLoop
    PracticeEngine *-- SpeedTrainer
    PracticeEngine *-- MetronomeScheduler
    PracticeEngine *-- PracticeRenderSnapshot
    QuantizedScore ..> SongModel : quantized from
```

---

## 4. Sequence: Connecting a Piano and Receiving a Note

When a USB MIDI piano is plugged in (or a Bluetooth LE MIDI device pairs/connects), `Win32WindowSubclass` forwards `WM_DEVICECHANGE` to `MainWindow.OnWin32MidiDeviceChanged` (and `WinRtMidiBackend`'s `DeviceWatcher` raises `DevicesChanged`). `MidiDeviceManager` runs staged hotplug retries (`250 ms` → `1000 ms` → `2500 ms`), enumerates backends (`WinRtMidiBackend` + `WinMmMidiBackend`) via `IMidiDeviceBackend`, calls neutral `SelectPreferredDevice` (which prioritizes the saved user device, filters out virtual/loopback ports via `IsVirtualOrLoopbackPort`, and auto-selects on first run or single-device setups without brand bias), and opens the port (or reports `PortBusy` if exclusively held). Once connected, the input callback timestamps each incoming key press with `StopwatchClock.NowTicks`, normalizes `NoteOn(vel=0)` to `NoteOff`, enqueues a `MidiInputEvent` into `MidiInputQueue`, and wakes `MainWindow` to attach `CompositionTarget.Rendering`.

```mermaid
sequenceDiagram
    participant OS as Windows WM_DEVICECHANGE / WinRT DeviceWatcher
    participant SUB as Win32WindowSubclass
    participant MW as MainWindow
    participant MVM as MainViewModel
    participant MDM as MidiDeviceManager
    participant BE as IMidiDeviceBackend (WinRT + WinMM)
    participant CLK as StopwatchClock
    participant Q as MidiInputQueue

    OS->>SUB: WM_DEVICECHANGE
    SUB->>MW: OnWin32MidiDeviceChanged()
    MW->>MVM: NotifyMidiDeviceChanged()
    MVM->>MDM: NotifyDeviceChanged()
    MDM->>MDM: Staged hotplug retries (250 ms -> 1000 ms -> 2500 ms)
    MDM->>BE: GetInputPorts() and neutral SelectPreferredDevice()
    MDM->>BE: Open input port (WinRT multi-client/BLE or WinMM)
    alt Port held exclusively by another app
        BE-->>MDM: PortBusy
    else Port opened
        BE-->>MDM: Connected
    end
    Note over BE,Q: User presses a piano key
    BE->>CLK: NowTicks
    BE->>BE: MidiInputEvent.TryFromRawMessage()
    BE-->>MDM: MessageReceived(midiEvent)
    MDM->>Q: Enqueue(midiEvent)
    MDM-->>MVM: OnHardwareMidiMessageReceived(midiEvent)
    MVM->>MW: OnWakeRequested() -> UpdateRenderLoopState() (CompositionTarget.Rendering)
```

---

## 5. Sequence: Playing, Timestamping, Grading, and Rendering a Note

On each VSync `MainWindow.OnCompositionRendering` tick while active (or the 50 ms `DispatcherQueueTimer` fallback when minimized), `MainWindow` calls `MainViewModel.StepFrame(nowTicks)`, which drives `PracticeEngine.Update(nowTicks)`. The engine drains timestamped inputs from `MidiInputQueue`, advances song time from its `StopwatchClock` anchor, grades notes with `NoteGrader` after subtracting `LatencyOffsetMs`, dispatches accompaniment, metronome, and MIDI-thru output through `BuiltInPianoMidiOutput` (`BuiltInPianoSynth` + `AudioMixer` + `WasapiAudioOutput`, or external MIDI / GS Wavetable when configured), writes into `PracticeRenderSnapshot`, and calls `PracticeView.InvalidateCanvases()` so Skia controls render from that snapshot with zero per-frame allocations—persisting finished runs to `RunHistoryStore` and `LibraryService`.

```mermaid
sequenceDiagram
    participant MW as MainWindow (OnCompositionRendering)
    participant MVM as MainViewModel
    participant PE as PracticeEngine
    participant Q as MidiInputQueue
    participant NG as NoteGrader
    participant OUT as BuiltInPianoMidiOutput / IMidiOutput
    participant SNAP as PracticeRenderSnapshot
    participant PV as PracticeView.InvalidateCanvases()
    participant STO as RunHistoryStore / LibraryService

    MW->>MVM: StepFrame(nowTicks)
    MVM->>PE: Update(nowTicks)
    PE->>Q: DrainTo(_drainBuffer)
    PE->>NG: ProcessNoteOnAtTime(... LatencyOffsetMs)
    NG-->>PE: NoteGrade (Perfect / Good / OK / Miss)
    PE->>OUT: SendNoteOn / SendNoteOff / SendControlChange(CC64)
    PE->>SNAP: SyncSnapshot()
    MW->>PV: PracticeView.InvalidateCanvases()
    PV->>SNAP: Read Snapshot and QuantizedScore
    opt Song completes in PracticeState.Completed
        PE->>STO: RecordRun(result) and UpdatePracticeStats()
        PE-->>MVM: RunCompleted(result)
    end
```

---

## 6. Practice Session State Machine (`PracticeState`)

`PracticeEngine` governs playback through **eight** explicit `PracticeState` values (`Stopped`, `CountingIn`, `ReadyCountdown`, `WaitingForStartKey`, `Playing`, `WaitingForChord`, `Paused`, and `Completed`) so count-ins, Play Along start readiness (countdown or wait-for-first-key), Wait-mode chord pauses, user pauses, section loops, and natural song completion remain deterministic under arbitrary tempo changes and seeks. Calling `Stop()` from any state silences MIDI output notes, resets sustain (`CC64 = 0`), and resets the playhead back to `Stopped` at the start bar (or loop start bar).

```mermaid
stateDiagram-v2
    [*] --> Stopped
    Stopped --> CountingIn : Play or Restart [CountInEnabled]
    Stopped --> ReadyCountdown : Play or Restart [PlayAlong + Countdown]
    Stopped --> WaitingForStartKey : Play or Restart [PlayAlong + WaitForFirstKey]
    Stopped --> Playing : Play or Restart [immediate start]
    CountingIn --> ReadyCountdown : Count-in elapsed [PlayAlong + Countdown]
    CountingIn --> WaitingForStartKey : Count-in elapsed [PlayAlong + WaitForFirstKey]
    CountingIn --> Playing : Count-in elapsed or SeekToMs
    ReadyCountdown --> Playing : Countdown reaches zero
    WaitingForStartKey --> Playing : Expected opening key(s) pressed
    Playing --> WaitingForChord : Mode is Wait at active chord
    WaitingForChord --> Playing : All chord pitches pressed
    CountingIn --> Paused : Pause
    ReadyCountdown --> Paused : Pause
    WaitingForStartKey --> Paused : Pause
    Playing --> Paused : Pause (PlayAlong rewinds to last note/chord)
    WaitingForChord --> Paused : Pause
    Paused --> CountingIn : Play [paused during count-in]
    Paused --> ReadyCountdown : Play [PlayAlong + Countdown]
    Paused --> WaitingForStartKey : Play [PlayAlong + WaitForFirstKey]
    Paused --> Playing : Play [resumes playback]
    Playing --> Completed : Song end [!Loop.IsEnabled]
    Completed --> CountingIn : Play or Restart [CountInEnabled]
    Completed --> ReadyCountdown : Play or Restart [PlayAlong + Countdown]
    Completed --> WaitingForStartKey : Play or Restart [PlayAlong + WaitForFirstKey]
    Completed --> Playing : Play or Restart [immediate start]
    CountingIn --> Stopped : Stop
    ReadyCountdown --> Stopped : Stop
    WaitingForStartKey --> Stopped : Stop
    Playing --> Stopped : Stop
    WaitingForChord --> Stopped : Stop
    Paused --> Stopped : Stop
    Completed --> Stopped : Stop
```

---

## 7. Production Reliability, Resource Bounds & Observability

### Layered Timer Resolution (`ITimerResolutionProvider` / `WinMmTimerResolutionProvider`)
- `Stavefall.Core` contains zero direct native P/Invoke declarations. `StopwatchOutputScheduler` and `PracticeEngine` depend only on `Stavefall.Core.Practice.ITimerResolutionProvider` (defaulting to `NullTimerResolutionProvider.Instance`).
- On Windows, `Stavefall.App` injects `Stavefall.Midi.WinMmTimerResolutionProvider`, which wraps `winmm.dll` `timeBeginPeriod` / `timeEndPeriod` with checked `MMRESULT` returns, `AppLog.Warn` reporting, and idempotent scope disposal.
- `StopwatchOutputScheduler.WorkerLoop` logs clock/dispatch faults with throttling and bounded backoff (preventing CPU spins on faulted clocks), and coordinates thread-safe `_wakeSignal` lifetime so disposal never throws `ObjectDisposedException` while a slow callback is completing.

### MIDI & MusicXML Import Limits (`MidiImportLimits`, `MusicXmlImporter`)
- `MidiFileImporter.Import` enforces explicit, upfront limits via `MidiImportLimits` (defaults: **2 MiB** max file size, **256** max `MTrk` chunks, **250,000** max track events counted inline by the zero-allocation span track decoders `ParseTrackSpan` / `ParseTrackParallel`, and **100,000** max playable notes) before decoding large object graphs.
- `MusicXmlImporter` enforces upfront bounds of **16 MiB** max input file size, **32 MiB** max uncompressed XML payload (clamped to `8×` input size up to 32 MiB), and **2,048** max `.mxl` zip entries, rejecting malformed or non-score XML cleanly without crashing.
- `LibraryService.ImportFiles` bounds batch import concurrency so multi-file imports keep peak managed allocations low. The app sets `System.GC.ConserveMemory = 9` and deliberately has **no** `HeapHardLimit`: a hard cap converts allocation spikes into session-ending `OutOfMemoryException`s.

### Durable Local Storage & Backup Restore (`AtomicFileHelper`, `StoragePathCoordinator`, `DataExport`)
- All persisted state (`settings.json`, `library.json`, `runs.json`) is serialized per path through `StoragePathCoordinator` (combining an in-process gate with a cross-process named `Mutex` keyed by canonical data root) using source-generated `StavefallJsonContext` and written atomically via `AtomicFileHelper` (`Flush(flushToDisk: true)` with transient file-lock retry backoff).
- `SettingsStore` and `RunHistoryStore` retry transient `IOException`/`UnauthorizedAccessException` read/write locks rather than silently falling back to factory defaults or dropping runs; genuinely corrupt JSON is quarantined to a timestamped backup file and logged via `AppLog`.
- `DataExport.RestoreDataBackup` performs staged off-UI-thread restore with a **250 MiB** uncompressed zip-bomb cap, entry-count bounds (`10,000`), and strict path-traversal validation before atomically swapping restored files into place.
- `MainViewModel.Dispose()` synchronously flushes pending writes via bounded `Flush()` calls and disposes `PracticeEngine` before exit.

### Offline Diagnostics & Global Crash Reporting (`AppLog`, `RollingFileLogSink`, `CrashReporter`, `PackagedStoragePaths`)
- `Stavefall.Core.Diagnostics.AppLog` provides a zero-dependency, thread-safe, fail-safe static logging facade (`Info`, `Warn`, `Error`) backed by an `ILogSink` (no-op default in tests).
- At startup (`Program.cs`), `AppDiagnostics.Initialize()` activates:
  - **`RollingFileLogSink`:** Appends structured UTC log entries via a strictly non-blocking bounded `Channel<LogWorkItem>` (`4096` capacity) with an out-of-band flush signal drained on a dedicated background thread (`Stavefall.LogWriter`), rotating at `2 MiB` and retaining the 5 newest files under `<dataDir>\logs\stavefall-YYYYMMDD[.N].log` (`%LOCALAPPDATA%\Stavefall\logs\` for portable builds, honoring `STAVEFALL_DATA_DIR`). On packaged MSIX builds, `PackagedStoragePaths.ResolveOpenLogFolderPath` resolves the physical `LocalCache\Local\Stavefall\logs` folder for **Open Logs**.
  - **`AppLogTraceListener`:** Bridges `System.Diagnostics.Trace.Listeners` into `RollingFileLogSink` in `WinExe` builds.
  - **`CrashReporter`:** Registers `AppDomain.CurrentDomain.UnhandledException`, `TaskScheduler.UnobservedTaskException`, and WinUI 3 `Application.UnhandledException` (attached in `App.xaml.cs`). On a fatal unhandled error, it flushes user persistence before writing a self-contained report (`<dataDir>\logs\crash-YYYYMMDD-HHmmss-fff-<pid>.log`, retaining the 10 newest) with app version (`AppVersionInfo`), OS/architecture, memory state, `%USERPROFILE%`-redacted paths, and full exception chain; non-fatal unobserved task exceptions are offloaded off the GC Finalizer thread to `unobserved-*.log`.
- **Release Binary Hygiene:** `BenchmarkHook.cs` is compiled only when `-p:EnableBenchmarkHook=true` (`STAVEFALL_BENCHMARK_HOOK`), keeping production portable zips and MSIX packages completely free of environment-variable execution overrides.
