# Stavefall Architecture

Stavefall separates UI-free, P/Invoke-free music, timing, grading, and storage logic (`Stavefall.Core`) from Windows MIDI and multimedia timer interop (`Stavefall.Midi`) and the Avalonia/Skia desktop shell (`Stavefall.App`). Every timing decision is driven by a monotonic `Stopwatch` clock rather than UI frame timers, and real-time Skia controls read pre-allocated buffers so active practice runs without per-frame heap allocations.

---

## 1. Use Case Overview

Users interact with Stavefall using either a class-compliant USB MIDI digital piano (such as the Roland FP-10) or the built-in QWERTY computer-keyboard fallback. From the main window, they can import MIDI files into a local library, calibrate input latency, practice with multiple feedback modes and visualizations, review saved scores over time, and customize appearance or grading windows.

```mermaid
flowchart LR
    User(["User"])
    Piano(["USB MIDI Piano / Roland FP-10"])
    PcKeys(["PC Keyboard Fallback"])

    UC1(["Import and Manage Songs - LibraryView / LibraryService"])
    UC2(["Connect Piano and Calibrate - MidiDeviceManager / CalibrationDialog"])
    UC3(["Practice Piano - PracticeView / PracticeEngine"])
    UC4(["Switch Falling Notes and Sheet Music - FallingNotesControl / SheetMusicControl"])
    UC5(["Review Scores and Progress - PostRunSummaryView / ProgressView"])
    UC6(["Configure Settings - SettingsView / SettingsStore"])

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

`Stavefall.Core` is a pure UI-free, P/Invoke-free .NET 10 library whose only external dependency is the managed `Melanchall.DryWetMidi.Nativeless` package for parsing `.mid`/`.midi` files. It defines the `AppLog` / `ILogSink` diagnostic facade (`Stavefall.Core.Diagnostics`) and the `ITimerResolutionProvider` / `NullTimerResolutionProvider` timing contract (`Stavefall.Core.Practice`). `Stavefall.Midi` implements `IMidiInput`, `IMidiOutput`, and `WinMmTimerResolutionProvider` directly over Windows `winmm.dll` P/Invoke (synchronized with zero-kernel-handle `ReentrantSpinGate`), while `Stavefall.App` wires Avalonia Fluent UI, `CommunityToolkit.Mvvm`, SkiaSharp rendering, `Bravura.otf`, and production observability (`AppDiagnostics`, `RollingFileLogSink`, `CrashReporter`) on top of both libraries.

```mermaid
flowchart TB
    App["Stavefall.App (Views, ViewModels, Controls, Input, Audio, Diagnostics)"]
    Midi["Stavefall.Midi (WinMmInterop, ReentrantSpinGate, WinMmMidiInput, WinMmMidiOutput, WinMmTimerResolutionProvider, MidiDeviceManager, KeyboardMidiMapper)"]
    Core["Stavefall.Core (Models, Midi, MidiImportLimits, Timing, Practice, Engine, Notation, Storage, Diagnostics)"]

    Avalonia["Avalonia.Desktop and Avalonia.Themes.Fluent"]
    Skia["Avalonia.Skia, SkiaSharp, and HarfBuzzSharp"]
    Mvvm["CommunityToolkit.Mvvm"]
    Bravura["Assets/Fonts/Bravura.otf (SIL OFL 1.1)"]
    WinMm["winmm.dll (Windows Multimedia API)"]
    DryWet["Melanchall.DryWetMidi.Nativeless"]

    App --> Midi
    App --> Core
    App --> Avalonia
    App --> Skia
    App --> Mvvm
    App --> Bravura
    Midi --> Core
    Midi --> WinMm
    Core --> DryWet
```

---

## 3. Core Domain Model

An imported MIDI file becomes an immutable `SongModel` containing sorted `SongNote` events, per-track `SongTrack` metadata, piecewise `TempoChange` / `TimeSignatureChange` / `KeySignatureChange` maps, and measure `BarMarker` entries. During practice, `PracticeEngine` (which implements `IDisposable`) coordinates `NoteGrader`, `SectionLoop`, `SpeedTrainer`, `MetronomeScheduler`, and `StopwatchOutputScheduler` (consuming `ITimerResolutionProvider`) to update a pre-allocated `PracticeRenderSnapshot`, while `SheetMusicQuantizer` derives a `QuantizedScore` for grand-staff notation rendering.

```mermaid
classDiagram
    class SongModel {
        +string Id
        +string Title
        +int Ppqn
        +double DurationMs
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

When a USB MIDI piano is plugged in, `MainWindow` forwards the Win32 `WM_DEVICECHANGE` message to `MidiDeviceManager`, which debounces bursts of OS notifications, prioritizes `"FP-10"` and `"Roland"` devices, and opens the port (or reports `PortBusy` if another app owns it). Once connected, `WinMmMidiInput.OnMidiInMessage` immediately timestamps each incoming key press with `StopwatchClock.NowTicks` on the native callback thread, normalizes `NoteOn(vel=0)` to `NoteOff`, enqueues a `MidiInputEvent` into `MidiInputQueue`, and wakes the UI render loop.

```mermaid
sequenceDiagram
    participant OS as Windows WM_DEVICECHANGE
    participant MW as MainWindow
    participant MVM as MainViewModel
    participant MDM as MidiDeviceManager
    participant WMI as WinMmMidiInput
    participant CLK as StopwatchClock
    participant Q as MidiInputQueue

    OS->>MW: OnWin32WndProc(WM_DEVICECHANGE)
    MW->>MVM: NotifyMidiDeviceChanged()
    MVM->>MDM: NotifyDeviceChanged()
    MDM->>MDM: RefreshDevices() after debounce
    MDM->>WMI: GetDevices() and SelectPreferredDevice("FP-10")
    MDM->>WMI: Open(deviceIndex)
    alt Port held by another app
        WMI-->>MDM: MMSYSERR_ALLOCATED -> PortBusy
    else Port opened
        WMI-->>MDM: midiInStart() -> Connected
    end
    Note over WMI,Q: User presses a piano key
    WMI->>CLK: NowTicks
    WMI->>WMI: MidiInputEvent.TryFromRawMessage()
    WMI-->>MDM: MessageReceived(midiEvent)
    MDM->>Q: Enqueue(midiEvent)
    WMI-->>MVM: OnHardwareMidiMessageReceived(midiEvent)
    MVM->>MW: RequestWake() -> ScheduleRenderFrame()
```

---

## 5. Sequence: Playing, Timestamping, Grading, and Rendering a Note

On each display-synchronized `OnAnimationFrame` tick while active, `MainWindow` calls `MainViewModel.StepFrame(nowTicks)`, which drives `PracticeEngine.Update(nowTicks)`. The engine drains timestamped inputs from `MidiInputQueue`, advances song time from its `StopwatchClock` anchor, grades notes with `NoteGrader` after subtracting `LatencyOffsetMs`, dispatches accompaniment/metronome MIDI output, writes into `PracticeRenderSnapshot`, and lets Skia controls render from that snapshot with zero per-frame allocations—persisting finished runs to `RunHistoryStore` and `LibraryService`.

```mermaid
sequenceDiagram
    participant MW as MainWindow
    participant MVM as MainViewModel
    participant PE as PracticeEngine
    participant Q as MidiInputQueue
    participant NG as NoteGrader
    participant OUT as IMidiOutput
    participant SNAP as PracticeRenderSnapshot
    participant UI as FallingNotesControl / SheetMusicControl
    participant STO as RunHistoryStore / LibraryService

    MW->>MVM: StepFrame(nowTicks)
    MVM->>PE: Update(nowTicks)
    PE->>Q: DrainTo(_drainBuffer)
    PE->>NG: ProcessNoteOnAtTime(... LatencyOffsetMs)
    NG-->>PE: NoteGrade (Perfect / Good / OK / Miss)
    PE->>OUT: SendNoteOn / SendNoteOff
    PE->>SNAP: SyncSnapshot()
    MW->>UI: InvalidateSkiaFrames()
    UI->>SNAP: Read Snapshot and QuantizedScore
    opt Song completes in PracticeState.Completed
        PE->>STO: RecordRun(result) and UpdatePracticeStats()
        PE-->>MVM: RunCompleted(result)
    end
```

---

## 6. Practice Session State Machine (`PracticeState`)

`PracticeEngine` governs playback through six explicit `PracticeState` values so count-ins, Wait-mode chord pauses, user pauses, section loops, and natural song completion remain deterministic under arbitrary tempo changes and seeks. Calling `Stop()` from any state silences MIDI output notes and resets the playhead back to `Stopped` at the start bar (or loop start bar).

```mermaid
stateDiagram-v2
    [*] --> Stopped
    Stopped --> CountingIn : Play or Restart [CountInEnabled]
    Stopped --> Playing : Play or Restart [!CountInEnabled]
    CountingIn --> Playing : Count-in bar elapsed or SeekToMs
    Playing --> WaitingForChord : Mode is Wait at active chord
    WaitingForChord --> Playing : All chord pitches pressed
    CountingIn --> Paused : Pause
    Playing --> Paused : Pause
    WaitingForChord --> Paused : Pause
    Paused --> CountingIn : Play [paused during count-in]
    Paused --> Playing : Play [resumes playback]
    Playing --> Completed : Song end [!Loop.IsEnabled]
    Completed --> CountingIn : Play or Restart [CountInEnabled]
    Completed --> Playing : Play or Restart [!CountInEnabled]
    CountingIn --> Stopped : Stop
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

### MIDI Import Limits & Managed Heap Guard Rail (`MidiImportLimits`)
- `MidiFileImporter.Import` enforces explicit, upfront limits via `MidiImportLimits` (defaults: **2 MiB** max file size, **256** max `MTrk` chunks, **250,000** max track events counted by the allocation-free `MidiStructurePrescanner`, and **100,000** max playable notes) before DryWetMidi materializes large object graphs. Oversized or pathological `.mid` files return a clean user-facing failure instead of exhausting the managed heap.
- `LibraryService.ImportFiles` bounds batch import concurrency so multi-file imports keep peak managed allocations low. The app sets `System.GC.ConserveMemory = 9` and deliberately has **no** `HeapHardLimit`: a hard cap converts allocation spikes into session-ending `OutOfMemoryException`s.

### Durable Local Storage (`AtomicFileHelper`, `StoragePathCoordinator`)
- All persisted state (`settings.json`, `library.json`, `runs.json`) is serialized per path through `StoragePathCoordinator` and written atomically via `AtomicFileHelper` with transient file-lock retry backoff.
- `SettingsStore` and `RunHistoryStore` retry transient `IOException`/`UnauthorizedAccessException` read/write locks rather than silently falling back to factory defaults or dropping runs; genuinely corrupt JSON is quarantined to a timestamped backup file and logged via `AppLog`.
- `MainViewModel.Dispose()` synchronously flushes pending writes via bounded `Flush()` calls and disposes `PracticeEngine` before exit.

### Offline Diagnostics & Global Crash Reporting (`AppLog`, `RollingFileLogSink`, `CrashReporter`)
- `Stavefall.Core.Diagnostics.AppLog` provides a zero-dependency, thread-safe, fail-safe static logging facade (`Info`, `Warn`, `Error`) backed by an `ILogSink` (no-op default in tests).
- At startup (`Program.cs`), `AppDiagnostics.Initialize()` activates:
  - **`RollingFileLogSink`:** Appends structured UTC log entries to `<dataDir>\logs\stavefall-YYYYMMDD[.N].log` (`%LOCALAPPDATA%\Stavefall\logs\` by default, honoring `STAVEFALL_DATA_DIR`), flushing each entry, rotating at `2 MiB`, and retaining the 5 newest files.
  - **`AppLogTraceListener`:** Bridges `System.Diagnostics.Trace.Listeners` into `RollingFileLogSink` so Avalonia `.LogToTrace()` messages are preserved in `WinExe` builds.
  - **`CrashReporter`:** Registers `AppDomain.CurrentDomain.UnhandledException`, `TaskScheduler.UnobservedTaskException`, and `Dispatcher.UIThread.UnhandledException` (attached in `App.axaml.cs`). On an unhandled error, it writes a self-contained report (`<dataDir>\logs\crash-YYYYMMDD-HHmmss-fff-<pid>.log`, retaining the 10 newest) with app version (`AppVersionInfo`), OS/architecture, memory state, and full exception chain, then performs a bounded flush of persisted user state and log buffers.
- **Release Binary Hygiene:** `BenchmarkHook.cs` is compiled only when `-p:EnableBenchmarkHook=true` (`STAVEFALL_BENCHMARK_HOOK`), keeping production release archives completely free of environment-variable execution overrides.
