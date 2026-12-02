# HandsFree

**HandsFree** is a lightweight Windows desktop application for practicing piano with a class-compliant USB MIDI digital piano—such as the **Roland FP-10**—or with your computer keyboard when a piano is not connected.

Import Standard MIDI Files (`.mid` / `.midi`), practice hands separately or together with falling notes or grand-staff sheet music, train tricky bar ranges with a section loop and Speed Trainer, and track your accuracy over time—all offline with no account required.

---

## Screenshots

### Falling Notes Practice View
![HandsFree Falling Notes view with 88-key keyboard, bar lines, top timeline, and live combo/accuracy HUD](docs/images/practice-falling-notes.png)

### Split View (Bravura Grand-Staff Sheet Music + Falling Notes)
![HandsFree Split View combining Bravura grand-staff sheet music above Falling Notes](docs/images/practice-split-view.png)

### Progress & Settings (Light and Dark Themes)
![HandsFree Progress accuracy chart in Light theme and Settings page in Dark theme](docs/images/progress-and-settings.png)

---

## System Requirements

- **Operating System:** Windows 10 / Windows 11 (64-bit `win-x64`) or Windows 11 ARM64 (`win-arm64`)
- **Piano Hardware (Optional):** Any class-compliant USB MIDI digital piano (automatically detects devices whose name contains `"FP-10"` or `"Roland"`), or use the built-in **PC Piano** computer-keyboard fallback
- **Runtime (Prebuilt Release):** None required — the self-contained single-file release zip bundles everything needed
- **Build Tools (Source Builds Only):** [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (pinned via `global.json`) and PowerShell (`pwsh` or Windows PowerShell)

---

## Installation

### Option A: Prebuilt Self-Contained Release (Recommended)

1. Download the release archive matching your Windows architecture from `dist/`:
   - `HandsFree-win-x64.zip` for standard 64-bit Intel/AMD PCs
   - `HandsFree-win-arm64.zip` for Windows 11 ARM64 PCs
2. Extract the zip file to a folder of your choice (for example, `C:\Apps\HandsFree`).
3. Double-click `HandsFree.App.exe` to launch HandsFree.

### Option B: Build from Source

1. Install the **.NET 10 SDK** (see `global.json`).
2. Clone or open the repository folder (`HandsFree`).
3. Run the canonical build script from PowerShell:

```powershell
.\build.ps1
```

`build.ps1` automatically locates a compatible `.NET 10 SDK` (checking `PATH`, `DOTNET_ROOT`, and `%LOCALAPPDATA%\Microsoft\dotnet`), restores NuGet packages in locked mode (`packages.lock.json`), verifies `win-x64` and `win-arm64` native dependencies, checks code formatting (`dotnet format --verify-no-changes`), builds the solution with Roslyn analyzers (`AnalysisMode=Recommended`, `TreatWarningsAsErrors=true`), runs `HandsFree.Core.Tests`, packages hook-free self-contained single-file zips into `dist\HandsFree-win-x64.zip` and `dist\HandsFree-win-arm64.zip`, and runs `HandsFree.E2E.Tests`.

To build and test without creating release zips, run:

```powershell
.\build.ps1 -SkipPublish
```

---

## 5-Step Quick Start

1. **Connect your piano (or enable PC Piano):**  
   Plug your Roland FP-10 (or another USB MIDI keyboard) into your PC with a USB cable. HandsFree automatically connects and displays `Connected: <device>` in the top bar. If no piano is attached, **PC Piano: ON** activates automatically so you can play using your computer keyboard.
2. **Import a MIDI song:**  
   On the **Library** tab, click **Import MIDI...** or drag and drop `.mid` / `.midi` files onto the window. (Three non-copyrighted sample files are included in the `samples\` folder: `c_major_scale.mid`, `simple_two_hands.mid`, and `tempo_and_meter_changes.mid`.)
3. **Choose your hand, mode, and view:**  
   Select your song and click **Practice Song**. Pick a **Mode** (`Listen`, `PlayAlong`, or `Wait`), choose **Hand** (`Both`, `Right`, or `Left`), and switch **View** between `Falling Notes`, `Sheet Music`, and `Split View`.
4. **Calibrate timing offset (recommended once):**  
   Open **Settings** → **Launch Calibration...**, press **Start Calibration**, and tap along with the beat on your piano (or `Space` on your keyboard). Click **Save & Apply** so HandsFree compensates for your audio/USB latency.
5. **Practice and review your progress:**  
   Press `Space` to start playing, use `Shift+Drag` on the top timeline to loop a hard section, and check your post-run breakdown or the **Progress** tab to see your personal bests and accuracy chart over time.

---

## Documentation & Licensing

- [User Guide](docs/USER_GUIDE.md) — Connecting the Roland FP-10, troubleshooting, diagnostic logs, importing songs, practice modes, loops, sheet music, settings, and keyboard shortcuts
- [Architecture](docs/ARCHITECTURE.md) — System design, 6 UML Mermaid diagrams, MIDI import limits, storage durability, timer-resolution layering, and crash diagnostics
- [Developer Guide](docs/DEVELOPER_GUIDE.md) — Toolchain pinning (`global.json`, `packages.lock.json`), static quality gates (`.editorconfig`, CI), `EnableBenchmarkHook`, build/test/publish commands for `win-x64` and `win-arm64`, project layout, and adding a new practice mode
- [Changelog](CHANGELOG.md) — Release history and notable changes
- [License](LICENSE) — MIT License
- [Third-Party Notices](THIRD_PARTY_NOTICES.md) — Complete license attributions for all runtime NuGet packages, the bundled `Bravura.otf` music font, and test dependencies
