# Stavefall User Guide

Stavefall helps you learn and practice piano pieces using a USB MIDI keyboard (such as the Roland FP-10) or your computer keyboard. All song files, settings, and practice history stay locally on your Windows PC.

---

## 1. Connecting Your Piano (USB MIDI)

### Automatic Connection & Device Selection
Stavefall uses Windows MIDI (`winmm.dll`) to detect class-compliant USB MIDI keyboards and digital pianos (Yamaha, Casio, Kawai, Roland, Korg and others) with no extra drivers required:

1. Connect your keyboard to your PC using a USB cable and turn it on.
2. Launch Stavefall (or plug the keyboard in while Stavefall is already running).
3. Stavefall automatically chooses a MIDI device in this order:
   1. The device you chose last time (saved in settings)
   2. A device whose name contains **`FP-10`**, then any device whose name contains **`Roland`**
   3. On first launch, the first connected keyboard. If your saved device is unplugged, Stavefall uses another keyboard only when exactly one is connected, and keeps your saved choice for next time.
4. Check the status badge next to **In:** in the top bar:
   - **`Connected: <name>`** — Ready to play.
   - **`Choose Your Piano`** — Keyboards are connected but none was picked automatically; choose one in the **In:** list.
   - **`No Piano Connected`** — No MIDI input device is available.
   - **`Port Busy (Retry)`** — Another program is holding the MIDI port (click **Retry** after closing the other app).

You can also switch devices manually using the **In:** dropdown in the top bar or in **Settings** → **MIDI Devices & Audio Output**.

### Live Keyboard & Sustain Pedal Feedback
- Pressing keys on your piano lights up the matching keys on the on-screen 88-key keyboard (A0–C8).
- Pressing your sustain pedal (MIDI CC 64) displays the **`CC64 Sustain`** badge on the right side of the Practice toolbar.

### Hotplug Support
If you plug in or unplug your USB cable while Stavefall is open, Windows notifies the app (`WM_DEVICECHANGE`), refreshes the device list, and automatically reconnects your piano when it reappears.

### Playback Output Modes (`Out:`)
Use the **Out:** dropdown in the top bar (or in **Settings**) to choose where Stavefall plays accompaniment and count-in/metronome audio:

| Output Mode | What It Does |
|---|---|
| **`PianoMidiOut`** | Sends accompaniment and metronome notes back to your digital piano so you hear them through your piano's speakers or headphones. |
| **`GsWavetableSynth`** | Plays audio through Windows' built-in **Microsoft GS Wavetable Synth** (PC speakers/headphones). If unavailable on your PC, a **`!`** warning badge appears and Stavefall continues safely without MIDI audio. |
| **`None`** | Disables MIDI output. Visual practice continues normally, and the metronome uses a built-in low-latency PC click sound. |

### Computer-Keyboard Fallback (`PC Piano`)
When no physical MIDI keyboard is connected, Stavefall automatically switches **PC Piano: ON** in the top bar so you can play notes on your QWERTY keyboard:
- **Two-octave layout** (default `C3–E5`). Keys are matched by **position**, shown here with US (QWERTY) labels, so the piano keeps the same shape on AZERTY, QWERTZ and other layouts:
  - Lower row (`C3–E4`): `Z S X D C V G B H N J M , L . ; /`
  - Upper row (`C4–E5`): `Q 2 W 3 E R 5 T 6 Y 7 U I 9 O 0 P`
- **Octave shift:** Press **`PageUp`** (+1 octave) or **`PageDown`** (−1 octave). The current range is shown in the bottom status bar.
- **Virtual sustain pedal (CC 64):** Hold **`\`** (Backslash).

Click **PC Piano: ON / OFF** in the top bar anytime to toggle keyboard piano mode.

---

## 2. Troubleshooting

### (a) Device Not Listed
- Make sure the piano is powered on and plugged directly into a working USB port on your PC (try avoiding unpowered USB hubs).
- Confirm you are using a **data-capable** USB cable (not a charge-only cable).
- Open **Settings** → **MIDI Devices & Audio Output** and click **Refresh Devices**.
- Check Windows **Device Manager** under *Sound, video and game controllers* to confirm Windows sees your piano.
- Note: Stavefall supports USB MIDI only; Bluetooth MIDI is not supported.

### (b) Port Busy (`Port Busy (Retry)`)
- On Windows, standard WinMM MIDI ports often allow only one application to open a device at a time (`MMSYSERR_ALLOCATED`).
- If another program (such as a DAW, browser WebMIDI tab, notation editor, or synth utility) already has your piano open, Stavefall shows **`Port Busy (Retry)`** in the top bar and a **`Retry`** button.
- Close the other program using the MIDI device, then click **Retry** (or **Retry Connection** in **Settings**).

### (c) No Sound
- Check the **Out:** dropdown in the top bar:
  - If set to **`None`**, change it to **`PianoMidiOut`** (for piano speakers) or **`GsWavetableSynth`** (for PC speakers).
  - If a **`!`** warning icon appears next to **Out:**, hover over it to read the message (for example, if Microsoft GS Wavetable Synth is not present on your system).
- When using **`PianoMidiOut`**, check your digital piano's physical volume knob and ensure MIDI input playback is enabled on the piano.
- When using **`GsWavetableSynth`**, verify your Windows volume mixer is not muted.
- Note that in **`PlayAlong`** or **`Wait`** mode with **Auto-Play Other** turned off, Stavefall expects *you* to play the active hand(s) and will not play those notes for you unless you switch **Mode** to **`Listen`**.

### (d) Latency / Timing Offset
- Wireless headphones, Bluetooth speakers, or PC audio drivers can delay sound slightly, making on-beat notes register as early or late.
- Most setups need no calibration: with a USB cable and the keyboard's speakers or wired headphones, keep the default `0 ms`.
- **Fix (only if on-time notes are graded late or early):** Go to **Settings** → **Latency & Grading Timing Windows** and click **Calibrate...**.
  1. Press **Start Calibration** (default 100 BPM: 4 lead-in beats + 8 target beats).
  2. Listen to the 4 lead-in beats, then tap any piano key (or **`Space`** / **`Tap Beat (Space)`**) cleanly on each of the 8 target beats.
  3. Stavefall filters out accidental bounce/outliers and shows your **Measured Offset** in milliseconds (e.g. `+18.0 ms`).
  4. Click **Save & Apply**.
- You can also fine-tune **Latency (ms)** manually (`-500.0` to `+500.0 ms`) or click **Reset 0 ms** to clear it.
- Prefer wired headphones plugged directly into your piano (with **`PianoMidiOut`**) for the lowest possible latency.

### (e) Diagnostic Logs & Crash Reports
- Stavefall is 100% offline and never uploads telemetry. If you encounter an unexpected issue, local diagnostic logs are stored in:
  - `%LOCALAPPDATA%\Stavefall\logs\stavefall-YYYYMMDD.log` (rolling log, automatically capped and pruned)
  - `%LOCALAPPDATA%\Stavefall\logs\crash-*.log` (written automatically if an unhandled error occurs)
- If Stavefall closed unexpectedly, the **Library** page says so the next time you start it. Your library, settings and practice history are saved as you go. **Settings** > **About** > **Open log folder** opens the folder with the crash report to attach to a support request.

### (f) Backing Up or Moving to a New PC
- **Settings** > **About** > **Back up my data...** saves your songs, practice history and settings in one `.zip` file.
- To restore it, close Stavefall, copy the contents of the `.zip` into `%LOCALAPPDATA%\Stavefall` (replace the files there), then start Stavefall. `README.txt` in the backup repeats these steps.

---

## 3. Importing Songs

On its first launch Stavefall adds eight starter songs to your library, numbered from easiest (**1. Mary Had a Little Lamb**) to hardest (**8. Für Elise**). Each has the tune in the right hand and a slow left hand, so you can practise the tune alone (**Hand: Right**), then add the left hand. Delete any you do not want; they will not come back.

1. Open the **Library** tab.
2. Click **Import MIDI...** and select one or more `.mid` or `.midi` files, **or** drag and drop MIDI files directly onto the Library window.
3. Stavefall validates each file (Standard MIDI File Type 0 or Type 1), parses tempo changes, time signatures, and key signatures, and copies valid files into:
   - `%LOCALAPPDATA%\Stavefall\Library` (with metadata saved in `library.json`).
4. Each song displays its **Title**, **Duration**, **Tracks**, **Last Practiced** date, and **Best Score**.

### Drum Exclusion, Size Limits & Error Handling
- **Channel 10 drums excluded:** Percussion notes on MIDI channel 10 are automatically left out of piano practice by default. When drum notes are excluded, a warning banner tells you how many drum notes were skipped.
- **Resource limits:** To protect memory and responsiveness, MIDI imports enforce upper bounds of **2 MiB** file size, **256** tracks, **250,000** MIDI events, and **100,000** playable notes.
- **Invalid or oversized files:** Corrupted files, empty (0-byte) files, Format 2 MIDI files, files exceeding resource limits, or files with only channel 10 drums display a clear dismissible error banner and never crash the app.

---

## 4. Practice Modes & Hand Configuration

Select a song in the **Library** and click **Practice Song** (or **Practice**) to open the **Practice** workspace.

The toolbar shows the essentials: **Play / Restart / Stop**, **Mode**, **Hand**, **Tempo** and **View**. Select **Options** (after **View**) to show loop, Speed Trainer, count-in, metronome, auto-play, note names, fall speed and sheet-grid controls. Stavefall remembers whether Options is open, and remembers your last practice mode. On a short window the toolbar shows three lines and scrolls for the rest.

### Practice Modes (`Mode`)
New users start in **`Wait`**, the easiest way to learn a new piece.
- **`Listen`:** Plays the song through your selected MIDI output while you watch the falling notes or sheet music. Notes are not graded.
- **`PlayAlong`:** Plays continuously at your chosen tempo and grades every note you play on the active hand(s). Wrong or extra keys are counted without stopping playback.
- **`Wait`:** Pauses the playhead at each upcoming active-hand note or chord until you press all required keys (in any order). Only **new** key presses count—holding a key down before the chord arrives does not trigger it.

### Hands, Track Assignment & Pitch Split
- **Hand (`Both`, `Right`, `Left`):** Choose whether to practice both hands or focus on one hand.
- **Auto-play other hand** (under **Options**): When practicing `Right` or `Left` alone, check it so Stavefall plays the inactive hand's notes for you.
- **Configuring Tracks or Split Point (in Library → *Song Setup & Hands*):**
  - **Multi-track songs:** Stavefall assigns tracks automatically (higher median pitch = Right, lower = Left), and you can change any track to **`Right`**, **`Left`**, or **`Ignored`** under **Track-to-Hand Assignment**.
  - **Single-track songs:** Adjust the **Single-Track Pitch Split** slider (MIDI `21`–`108`, default **`C4 (MIDI 60)`** / click **Reset C4**). Notes at or above the split point go to the Right hand; notes below go to the Left hand.

### Transport, Tempo, Count-In & Metronome
- **Play / Pause / Restart / Stop:** Start, pause, restart from bar 1 (or loop start), or stop and silence all notes.
- **Tempo (`-` / `+`):** Adjust speed from **`25%`** to **`150%`** in **`5%`** steps without interrupting playback.
- **Count-in** (under **Options**): Plays a one-bar count-in at the starting bar's time signature and current tempo before playback begins.
- **Metronome** (under **Options**): Displays a flashing beat indicator next to the checkbox and plays an audible click (via MIDI channel 9 when `PianoMidiOut` or `GsWavetableSynth` is connected, or a built-in PC click when `Out:` is `None` or disconnected).

---

## 5. Sections, Loops & Speed Trainer

### Selecting a Loop Section
- **On the top timeline (`TopTimelineControl`):** Hold **`Shift+Drag`** (or **right-drag**) across the timeline to select a bar range. Left-click or drag to seek anywhere in the piece.
- **In the toolbar:** Select **Options**, check **Loop bars**, type start and end bar numbers, and click **Set** (or press **`[`** and **`]`** while playing to mark the loop start and end at the current bar). Click **Clear** to exit the loop while keeping your current position.

### Speed Trainer
Enable **Speed Trainer** (under **Options**) to build speed automatically over a looped section:
1. Set **from** (start tempo, `25%`–`100%`, 5% steps) and **goal** accuracy (`1%`–`100%`, default **`90%`**).
2. Each time you finish a loop pass at or above your Goal accuracy, Stavefall increases the tempo by **`+5%`** automatically until you reach **`100%`**.

---

## 6. Reading Scores & Tracking Progress

### Live Feedback & Timing Windows
While practicing in `PlayAlong` or `Wait` mode:
- The song header (next to the bar number) shows your current **Combo** streak and running **Accuracy**.
- Keys and note lanes flash on hits and misses. Every colour cue also has a shape, so you can read the feedback without telling red from green:

  | What you see | Falling notes and keyboard | Sheet music |
  |---|---|---|
  | Note to play now (`Wait`) | Ring on the key (amber) | Ring around the notehead (amber) |
  | Note held or hit | Dot on the key while you hold it in `Wait`; outlined block (green or gold) | Glow behind the notehead (green) |
  | Missed note | Cross at the bottom of the block (red) | Slashed ring around the notehead (red) |
  | Wrong key | Cross on the key and above it (red) | Cross on the staff (red) |
- Timing is evaluated in real milliseconds after subtracting your saved **Latency** offset. Default grading windows are:
  - **Perfect:** within **±50 ms** (weight 1.0)
  - **Good:** within **±100 ms** (weight 0.75)
  - **OK:** within **±150 ms** (weight 0.5)
  - **Miss:** outside **±150 ms** (weight 0.0)
- Wrong or extra key presses reset your combo and count in **Wrong**, without stopping playback.

### Post-Run Summary & Progress Page
- Finishing a graded run opens the **Practice Run Complete** overlay showing **Accuracy**, **Max Combo**, counts for **Perfect / Good / OK / Miss / Wrong**, and **Bars With Most Mistakes** (up to top 5 bars), with buttons for **Back to Library**, **View Progress**, and **Practice Again**.
- Every graded run is saved automatically as JSON in:
  - `%LOCALAPPDATA%\Stavefall\History\runs.json`
- **Export CSV...** on the **Progress** tab saves every practice run (date, song, mode, hand, section, tempo, accuracy and grade counts) as a file Excel or Google Sheets opens directly, for example to share with a teacher.
- Open the **Progress** tab anytime to filter by song, view KPI cards (**Total Runs**, **Best Score**, **Latest Score**, **Average Accuracy**, **Best Combo**), inspect the **Accuracy Over Time** chart, and browse your **Run History (Newest First)**.

---

## 7. Sheet Music & Split View

Use the **View** dropdown in the Practice toolbar to switch layouts at any time without stopping playback:
- **`Falling Notes`:** Full-height falling note blocks above the 88-key keyboard with bar lines, bar numbers, and optional note names (`Note Names` checkbox) and **Speed** slider (`0.25x`–`4.00x`).
- **`Sheet Music`:** Grand staff (Treble + Bass) rendered with the **Bravura** SMuFL music font, displaying key signatures, time signatures, stems, flags/beams, rests, barline ties, a moving playback cursor, hit/miss highlights, and wrong-note indicators above a compact 88-key strip.
- **`Split View`:** Grand-staff sheet music on top and falling notes + 88-key keyboard below.

Use the **Grid** dropdown (**`1/4`**, **`1/8`**, **`1/16`** default, **`1/32`**) to adjust how tightly MIDI note timings snap to rhythmic notation values.

---

## 8. Settings

Open the **Settings** tab (saved automatically to `%LOCALAPPDATA%\Stavefall\settings.json`) to configure:

| Section | Setting | Default & Range |
|---|---|---|
| **MIDI Devices & Audio Output** | **MIDI Input Device** | Last used, then `FP-10` / `Roland`, then the first connected keyboard |
| | **Output Mode** | `PianoMidiOut` (`PianoMidiOut`, `GsWavetableSynth`, `None`) |
| | **MIDI Output Device** | Last used, then `FP-10` / `Roland`, then the first connected keyboard |
| **Latency & Grading Timing Windows** | **Latency (ms)** | `0.0 ms` (`-500.0` to `+500.0 ms`) + **Calibrate...** / **Reset 0 ms** |
| | **Perfect (± ms)** | `50 ms` (`1`–`500 ms`) |
| | **Good (± ms)** | `100 ms` (`Perfect`–`1000 ms`) |
| | **OK (± ms)** | `150 ms` (`Good`–`2000 ms`) |
| **Appearance & Practice Defaults** | **Theme** | `System` (`System`, `Light`, `Dark`) |
| | **Fall Speed** | `1.00x` (`0.25x`–`4.00x`) |
| | **Note Names** | Checked (`true`) — pitch names on keys & blocks |
| | **Default Split Point** | `C4 (MIDI 60)` (`21` A0 – `108` C8) |
| **Hand Colors** | **Right Hand** | `#2563EB` (hex `#RRGGBB` / `#AARRGGBB` + presets) |
| | **Left Hand** | `#16A34A` (hex `#RRGGBB` / `#AARRGGBB` + presets) |
| **Display** | **Text size** | `Windows setting` (follows Settings > Accessibility > Text size), `100%`, `125%`, `150%`. Scales the whole window at once; on a small window Stavefall uses the largest size that still fits. |

**Contrast themes:** when a Windows contrast theme is on (Settings > Accessibility > Contrast themes), Stavefall uses its colours everywhere, including the falling notes, keyboard and sheet music, and ignores **Theme** and **Hand Colors** until you turn it off. Hits, misses and keys to play keep their shapes (see the table in section 6), so feedback stays readable with any palette.

Click **Reset to Defaults** at the top-right of Settings to restore all factory defaults.

---

## 9. Keyboard Shortcuts

Press **`?`** (`Shift+/`) or **`F1`** anywhere in Stavefall to open the built-in Shortcuts Help overlay.

### Practice Shortcuts

| Key | Action | Notes |
|---|---|---|
| `Space` | Play / Pause | Works in Practice workspace (also taps beat during Calibration) |
| `R` or `Ctrl+R` | Restart from start / loop | Use `Ctrl+R` when **PC Piano: ON** |
| `[` | Set loop start to current bar | Enables/updates section loop |
| `]` | Set loop end to current bar | Enables/updates section loop |
| `+` or `=` | Increase tempo (`+5%`) | Clamped at `150%` |
| `-` | Decrease tempo (`-5%`) | Clamped at `25%` |
| `W` or `Ctrl+W` | Toggle `Wait` mode | Switches between `Wait` and `PlayAlong`; use `Ctrl+W` when **PC Piano: ON** |
| `H` or `Ctrl+H` | Cycle hand (`Both` → `Right` → `Left`) | Use `Ctrl+H` when **PC Piano: ON** |
| `?` or `F1` | Toggle Shortcuts Help overlay | Available in all workspaces |
| `Esc` | Dismiss active overlay / dialog | Closes Help, Calibration, or Post-Run Summary |
| `Space` or `Enter` | Tap beat (Calibration dialog open) | Recorded with repeat suppression |

### Computer-Keyboard Piano (`PC Piano: ON`)
Keys are listed by their position on a US keyboard; on other layouts press the key in the same place.

| Key(s) | Function | Default Mapping (`BaseOctave = 3`) |
|---|---|---|
| `Z S X D C V G B H N J M` | Lower octave white & black keys | `C3`–`B3` |
| `, L . ; /` | Lower row upper extension | `C4`–`E4` |
| `Q 2 W 3 E R 5 T 6 Y 7 U` | Upper octave white & black keys | `C4`–`B4` |
| `I 9 O 0 P` | Upper row upper extension | `C5`–`E5` |
| `\` (Backslash) | Hold virtual Sustain pedal (`CC64`) | Press & hold to sustain |
| `PageUp` / `PageDown` | Shift PC Piano range `+1` / `-1` octave | Range `-4` to `+6` octaves |

> **Shortcut Arbitration & Text Input:**  
> - When **PC Piano: ON** is active, unmodified `W`, `R`, `H`, and `/` play piano notes so you never restart by mistake mid-phrase. Use **`Ctrl+W`**, **`Ctrl+R`**, and **`Ctrl+H`** for those shortcuts, or toggle **PC Piano: OFF** to use `W`, `R`, and `H` directly.  
> - **`Shift+/` (`?`)** always toggles Help.  
> - When typing inside any text box, numeric input, or open dropdown (`TextBox`, `NumericUpDown`, open `ComboBox`), both shortcuts and PC Piano keys are suppressed.
