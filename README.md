# Stavefall

**Stavefall** is a native Windows (WinUI 3 & Fluent 2) piano practice studio for practicing with a class-compliant USB MIDI keyboard, a Bluetooth LE (BLE) MIDI piano, or your computer keyboard (**PC Piano**)—with out-of-the-box **Built-in Piano** audio.

Import Standard MIDI Files (`.mid`, `.midi`) and MusicXML scores (`.musicxml`, `.mxl`, `.xml`) with `1–5` fingerings, start right away with 48 graded starter pieces, practice hands separately or together with falling notes or Bravura grand-staff sheet music, train tricky bar ranges with a section loop and Speed Trainer, and track your accuracy over time—localized with Right-to-Left (RTL) support, packaged for standalone distribution and the Microsoft Store (MSIX), and 100% offline with no account required.

---

## Screenshots

### Falling Notes Practice View
![Stavefall Falling Notes view with 88-key keyboard, bar lines, top timeline, and live combo/accuracy HUD](docs/images/practice-falling-notes.png)

### Split View (Bravura Grand-Staff Sheet Music + Falling Notes)
![Stavefall Split View combining Bravura grand-staff sheet music above Falling Notes](docs/images/practice-split-view.png)

### Progress & Settings (Light and Dark Themes)
![Stavefall Progress accuracy chart in Light theme and Settings page in Dark theme](docs/images/progress-and-settings.png)

---

## System Requirements

- **Operating System:** Windows 10 version 1809 (build 17763) or later / Windows 11 (`win-x64` or `win-arm64`)
- **Piano Hardware (Optional):** Any class-compliant USB MIDI keyboard or Bluetooth LE (BLE) MIDI digital piano (connected automatically via Windows MIDI Services `WinRT` and `WinMM`), or use the built-in **PC Piano** computer-keyboard fallback with **Built-in Piano** audio
- **Runtime (Prebuilt Release / Store):** None required — both the Microsoft Store MSIX package and the self-contained release zip bundle the `.NET 10` and Windows App SDK runtimes
- **Build Tools (Source Builds Only):** [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (pinned via `global.json`) and PowerShell (`pwsh` or Windows PowerShell 5.1); Windows 10/11 SDK tools (`makeappx.exe`, `makepri.exe`) or NuGet `Microsoft.Windows.SDK.BuildTools` for MSIX packaging

---

## Installation

### Option A: Prebuilt Self-Contained Release (Recommended for Portable Use)

1. Download the release archive matching your Windows architecture from `dist/`:
   - `Stavefall-win-x64.zip` for 64-bit Intel/AMD PCs
   - `Stavefall-win-arm64.zip` for Windows 11 ARM64 PCs
2. Extract the zip file to a folder of your choice (for example, `C:\Apps\Stavefall`).
3. Double-click `Stavefall.App.exe` to launch Stavefall.

### Option B: Build from Source

1. Install the **.NET 10 SDK** (see `global.json`).
2. Clone or open the repository folder (`Stavefall`).
3. Run the canonical build script from PowerShell:

```powershell
.\build.ps1
```

`build.ps1` automatically locates a compatible `.NET 10 SDK` (checking `PATH`, `DOTNET_ROOT`, and `%LOCALAPPDATA%\Microsoft\dotnet`), restores NuGet packages in locked mode (`packages.lock.json`), verifies `win-x64` and `win-arm64` native dependencies, checks code formatting (`dotnet format --verify-no-changes`), builds the solution with Roslyn analyzers (`AnalysisMode=Recommended`, `TreatWarningsAsErrors=true`), runs `Stavefall.Core.Tests` and `Stavefall.App.Tests`, packages hook-free self-contained folder-in-zip archives into `dist\Stavefall-win-x64.zip` and `dist\Stavefall-win-arm64.zip`, runs `Stavefall.E2E.Tests`, and runs a non-blocking `Category=PerformanceTarget` pass across the test suites.

To build and test without creating release zips, run:

```powershell
.\build.ps1 -SkipPublish
```

To build Microsoft Store MSIX packages (`x64`, `arm64`) and the combined `.msixbundle` under `dist\msix\`, run:

```powershell
.\scripts\build-msix.ps1
```

---

## 5-Step Quick Start

1. **Connect your piano (or enable PC Piano):**  
   Plug in your USB MIDI keyboard, or pair a Bluetooth LE (BLE) MIDI piano in Windows **Settings → Bluetooth & devices**. Stavefall automatically connects and displays `Connected: <device>` in the top-right title bar. If no piano is attached, **PC Piano: ON** activates automatically so you can play on your computer keyboard—and **Built-in Piano** audio is enabled by default so you get responsive piano sound out of the box with no silence on PC Piano or USB controllers.
2. **Import a MIDI or MusicXML song:**  
   On the **Library** tab, click **Import Song**, drag and drop `.mid`, `.midi`, `.musicxml`, `.mxl`, or `.xml` files onto the window, or double-click associated `.mid`, `.midi`, `.musicxml`, or `.mxl` files directly in File Explorer. Your library starts with **48 graded starter pieces** (12 each across Beginner, Elementary, Intermediate, and Advanced tiers), so you can begin right away.
3. **Choose your hand, mode, and view:**  
   Select your song and click **Start Practice**. New users start in **Wait** mode, which pauses until you play the right keys; you can switch **Mode** to **Play Along** or **Listen**. Choose **Hand** (`Both`, `Right`, or `Left`), and switch **View** between **Falling Notes**, **Sheet Music** (with `1–5` MusicXML fingerings), and **Split View**.
4. **Calibrate timing only if needed (optional):**  
   With a USB cable and wired speakers or headphones, the default (`0.0 ms`) is right. If notes you play on time are graded late—for example with Bluetooth headphones—open **Settings** → **Calibrate**, press **Start Calibration**, tap along with the beat, and click **Save & Apply**.
5. **Practice, review, and customize:**  
   Press `Space` to start playing, use `Shift+Drag` on the top timeline to loop a hard section, and check your **Run Complete** summary (including **Loop this bar** to jump straight to your highest-mistake measure) or the **Progress** tab. Open **Settings** anytime to **Export Backup** / **Restore Backup** `.zip` archives or switch **Display Language** (including Arabic `ar-SA` with Right-to-Left layout).

---

## Documentation & Licensing

- [User Guide](docs/USER_GUIDE.md) — Connecting USB/BLE MIDI keyboards, Built-in Piano audio, troubleshooting, diagnostic logs, importing MIDI/MusicXML songs, practice modes, loops, sheet music, settings, localization/RTL, and keyboard shortcuts
- [Architecture](docs/ARCHITECTURE.md) — WinUI 3 / Fluent 2 system design, 6 UML Mermaid diagrams, `BuiltInPianoSynth`, `MusicXmlImporter`, `WinRtMidiBackend` + `WinMmMidiBackend`, storage durability, timer-resolution layering, and async crash diagnostics
- [Developer Guide](docs/DEVELOPER_GUIDE.md) — Toolchain pinning (`global.json`, `packages.lock.json`), static quality gates (`.editorconfig`, CI), `EnableBenchmarkHook`, build/test/publish/MSIX commands for `win-x64` and `win-arm64`, project layout, and adding a new practice mode
- [Release Checklist](docs/RELEASE_CHECKLIST.md) — External Partner Center, WACK, and GitHub Pages verification steps for `1.0.0`
- [Changelog](CHANGELOG.md) — Release history and notable changes
- [License](LICENSE) — MIT License
- [Third-Party Notices](THIRD_PARTY_NOTICES.md) — Complete license attributions for all runtime NuGet packages, the bundled `Bravura.otf` music font, starter repertoire, and test dependencies
