# HandsFree Performance Comparison (`Baseline` vs `Current`)

## Environment & Configuration

| Property | Value |
|---|---|
| Timestamp (UTC) | `2026-11-28T10:39:01Z` |
| Git Commit | `unknown` |
| Configuration | `Release` |
| .NET SDK / Runtime | `10.0.404` / `.NET 10.0.15` |
| OS | `Microsoft Windows 10.0.26300` |
| Architecture | `X64` |
| CPU | `AMD Ryzen 7 7700 8-Core Processor` (16 logical cores) |
| Baseline Commit / Time | `unknown` (`2026-11-27T05:12:15Z`) |

## 1. Startup Time (`win-x64`, Target < 2000 ms)

> Cold methodology: Published single-file HandsFree.App.exe invoked with fresh DOTNET_BUNDLE_EXTRACT_BASE_DIR and fresh HANDSFREE_DATA_DIR per trial (OS standby file cache on .exe itself may remain warm).

| Probe | Baseline Median (ms) | Current Median (ms) | Delta | Baseline P95 (ms) | Current P95 (ms) |
|---|---:|---:|---:|---:|---:|
| Unmodified external (warm) | 1578.5 | 619.1 | -60.8% | 1772.3 | 629.1 |
| Cold wall (`STARTUP_EXIT=1`) | 1427.2 | 775.9 | -45.6% | 1472.4 | 776.6 |
| Cold `first_frame_ms` | 1148.9 | 568.5 | -50.5% | 1194.1 | 577.0 |
| Warm wall (`STARTUP_EXIT=1`) | 1414.3 | 683.4 | -51.7% | 1519.8 | 738.4 |
| Warm `first_frame_ms` | 1184.6 | 528.4 | -55.4% | 1293.7 | 536.1 |

## 2. Idle CPU & Render Frame Rate (`win-x64`, 12s Settled Window)

| Scenario | Base Sys CPU (%) | Cur Sys CPU (%) | Base Core CPU (%) | Cur Core CPU (%) | Base FPS | Cur FPS |
|---|---:|---:|---:|---:|---:|---:|
| `idle_library` | 0.098% | 0.049% | 1.561% | 0.780% | 0.00 | 0.00 |
| `idle_practice` | 0.089% | 0.016% | 1.431% | 0.260% | 0.00 | 0.00 |

## 3. Memory Footprint (`win-x64`, Target < 200 MB Typical)

| Stage | Base WS (MB) | Cur WS (MB) | Delta | Base Private (MB) | Cur Private (MB) | Base Live Heap (MB) | Cur Live Heap (MB) |
|---|---:|---:|---:|---:|---:|---:|---:|
| Idle Library | 303.36 | 198.47 | -34.6% | 278.09 | 161.49 | 10.16 | 7.50 |
| Sample Loaded | 370.50 | 194.81 | -47.4% | 353.15 | 157.38 | 14.46 | 8.79 |
| Dense (`FallingNotes`) | 393.37 | 195.68 | -50.3% | 406.16 | 158.38 | 16.03 | 8.81 |
| Dense (`SheetMusic`) | 392.28 | 204.69 | -47.8% | 404.60 | 174.16 | 16.13 | 11.80 |
| Dense (`SplitView`) | 393.55 | 208.33 | -47.1% | 404.61 | 178.54 | 17.84 | 11.47 |
| After 10 Switches + GC | 471.54 | 211.35 | -55.2% | 480.98 | 181.14 | 17.93 | 11.57 |

## 4. MIDI Loading, Hand Splitting & Quantization Pipeline

| Workload | Op | Base Median (ms) | Cur Median (ms) | Delta | Base Alloc (KB) | Cur Alloc (KB) | Alloc Delta |
|---|---|---:|---:|---:|---:|---:|---:|
| `c_major_scale` | Import | 0.368 | 0.241 | -34.4% | 33.3 | 14.8 | -55.4% |
| `c_major_scale` | HandSplit | 0.003 | 0.000 | -88.0% | 1.2 | 0.3 | -73.2% |
| `c_major_scale` | Quantize 1/16 | 0.008 | 0.007 | -13.3% | 9.4 | 3.7 | -60.8% |
| `c_major_scale` | Quantize 1/32 | 0.007 | 0.009 | +27.0% | 9.4 | 3.7 | -60.8% |
| `simple_two_hands` | Import | 0.432 | 0.265 | -38.7% | 53.2 | 18.9 | -64.5% |
| `simple_two_hands` | HandSplit | 0.005 | 0.001 | -79.2% | 1.6 | 0.4 | -76.6% |
| `simple_two_hands` | Quantize 1/16 | 0.017 | 0.014 | -17.6% | 15.4 | 5.8 | -62.6% |
| `simple_two_hands` | Quantize 1/32 | 0.015 | 0.015 | -3.9% | 15.4 | 5.8 | -62.6% |
| `tempo_and_meter_changes` | Import | 0.410 | 0.268 | -34.6% | 54.2 | 19.0 | -64.9% |
| `tempo_and_meter_changes` | HandSplit | 0.006 | 0.002 | -73.2% | 1.5 | 0.4 | -75.6% |
| `tempo_and_meter_changes` | Quantize 1/16 | 0.021 | 0.018 | -17.8% | 20.4 | 6.4 | -68.9% |
| `tempo_and_meter_changes` | Quantize 1/32 | 0.021 | 0.018 | -12.7% | 20.4 | 6.4 | -68.9% |
| `synthetic_dense_240bars` | Import | 8.389 | 4.203 | -49.9% | 5768.4 | 1137.3 | -80.3% |
| `synthetic_dense_240bars` | HandSplit | 0.395 | 0.012 | -97.0% | 88.7 | 23.5 | -73.5% |
| `synthetic_dense_240bars` | Quantize 1/16 | 3.481 | 2.288 | -34.3% | 3729.6 | 1021.9 | -72.6% |
| `synthetic_dense_240bars` | Quantize 1/32 | 3.530 | 2.260 | -36.0% | 3750.3 | 1024.7 | -72.7% |

## 5. Engine & SkiaSharp Frame Timing + Allocations (`synthetic_dense_240bars`)

| Path | Resolution | Base P50 (us) | Cur P50 (us) | Delta | Base Alloc/Frame (B) | Cur Alloc/Frame (B) | Base Cold 1st Frame (ms / KB) | Cur Cold 1st Frame (ms / KB) |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| `PracticeEngine.Update` | — | 1.8 | 0.9 | -50.0% | 0.0 | 0.0 | — | — |
| `FallingNotesControl.DrawFrame` | 1280x720 | 869.2 | 318.3 | -63.4% | 0.0 | 0.0 | — | — |
| `SheetMusicControl.DrawFrame` | 1280x720 | 919.0 | 430.5 | -53.2% | 0.0 | 0.0 | 32.07 ms / 1846.9 KB | 36.08 ms / 1869.9 KB |
| `TopTimelineControl.DrawFrame` | 1280x720 | 1264.8 | 284.6 | -77.5% | 0.0 | 0.0 | — | — |
| `AccuracyChartControl.DrawFrame` | 1280x720 | 739.8 | 189.8 | -74.3% | 0.0 | 0.0 | — | — |
| `FallingNotesControl.DrawFrame` | 1920x1080 | 1015.5 | 419.8 | -58.7% | 0.0 | 0.0 | — | — |
| `SheetMusicControl.DrawFrame` | 1920x1080 | 1315.8 | 659.0 | -49.9% | 0.0 | 0.0 | 13.86 ms / 1818.6 KB | 6.89 ms / 799.4 KB |
| `TopTimelineControl.DrawFrame` | 1920x1080 | 2272.9 | 612.2 | -73.1% | 0.0 | 0.0 | — | — |
| `AccuracyChartControl.DrawFrame` | 1920x1080 | 1251.5 | 426.4 | -65.9% | 0.0 | 0.0 | — | — |

## 6. `win-x64` & `win-arm64` Single-File Publish & Static/IL/R2R Inspection (< 80 MB Target)

| RID | `.exe` Size (bytes / MB) | `.zip` Size (bytes / MB) | Under 80 MB | Host PE Machine | Bundle Files | R2R Verified | Native DLLs & Parity |
|---|---:|---:|---|---|---:|---|---|
| `win-x64` | 54,525,721 (52.00 MB) | 49,087,073 (46.81 MB) | True | `0x8664` | 202 | True | av_libglesv2.dll, libHarfBuzzSharp.dll, libSkiaSharp.dll (parity=True) |
| `win-arm64` | 52,736,634 (50.29 MB) | 46,621,674 (44.46 MB) | True | `0xAA64` | 202 | True | av_libglesv2.dll, libHarfBuzzSharp.dll, libSkiaSharp.dll (parity=True) |

| RID | Base `.exe` (MB) | Cur `.exe` (MB) | Base `.zip` (MB) | Cur `.zip` (MB) | Base R2R | Cur R2R |
|---|---:|---:|---:|---:|---|---|
| `win-x64` | 46.87 | 52.00 | 41.68 | 46.81 | False | True |
| `win-arm64` | 45.62 | 50.29 | 39.79 | 44.46 | False | True |

### Key Managed Assemblies & Native DLL Inspection

| RID | File | Type | Size (B) | PE Machine | Flags / Parity | R2R |
|---|---|---|---:|---|---|---|
| `win-x64` | `av_libglesv2.dll` | Native | 5,426,176 | `0x8664` | Match=True | — |
| `win-x64` | `libHarfBuzzSharp.dll` | Native | 1,804,872 | `0x8664` | Match=True | — |
| `win-x64` | `libSkiaSharp.dll` | Native | 9,414,216 | `0x8664` | Match=True | — |
| `win-x64` | `HandsFree.Core.dll` | Managed | 872,448 | `0x8664` | `ILLibrary` (R2R dir=196 B) | True |
| `win-x64` | `HandsFree.Midi.dll` | Managed | 139,264 | `0x8664` | `ILLibrary` (R2R dir=196 B) | True |
| `win-x64` | `HandsFree.App.dll` | Managed | 2,818,048 | `0x8664` | `ILLibrary` (R2R dir=196 B) | True |
| `win-arm64` | `av_libglesv2.dll` | Native | 5,145,088 | `0xAA64` | Match=True | — |
| `win-arm64` | `libHarfBuzzSharp.dll` | Native | 1,895,968 | `0xAA64` | Match=True | — |
| `win-arm64` | `libSkiaSharp.dll` | Native | 7,948,344 | `0xAA64` | Match=True | — |
| `win-arm64` | `HandsFree.Core.dll` | Managed | 974,848 | `0xAA64` | `ILLibrary` (R2R dir=196 B) | True |
| `win-arm64` | `HandsFree.Midi.dll` | Managed | 159,744 | `0xAA64` | `ILLibrary` (R2R dir=196 B) | True |
| `win-arm64` | `HandsFree.App.dll` | Managed | 3,088,384 | `0xAA64` | `ILLibrary` (R2R dir=196 B) | True |

- `HandsFree.Benchmarks` absent in bundle/deps.json: `x64=True`, `arm64=True`
- `DryWetMidi.Native` absent in bundle/deps.json: `x64=True`, `arm64=True`

## 7. Live UI Loop (`live_loop`, `synthetic_dense_240bars`, 240 frames)

| Stage | P50 (us) | P95 (us) | Max (us) | Alloc/Frame (B) | Max Single Alloc (B) |
|---|---:|---:|---:|---:|---:|
| `MainViewModel.StepFrame` | 0.8 | 5.0 | 57.1 | 1.2 | 96 |
| `Dispatcher.UIThread.RunJobs` | 0.1 | 0.9 | 8.6 | 0.0 | 0 |
| `SplitView` Composite (1280x720) | 950.7 | 1085.6 | 1220.6 | 0.0 | 0 |
| `SplitView` Composite (1920x1080) | 1184.2 | 1434.7 | 1646.8 | 0.0 | 0 |

- Theoretical max composite FPS: `720p = 1050.9 FPS`, `1080p = 843.8 FPS`

## 8. Live Active Playback (`live_playback`, `SplitView`, Target < 200 MB WS)

| Scenario | Mode | Window (ms) | Live FPS | System CPU (%) | Core CPU (%) | Peak WS (MB) | Peak Private (MB) | Managed Live (MB) | Under 200 MB |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| `live_playback` | `SplitView` | 3001 | 59.97 | 1.887% | 30.194% | 230.07 | 194.60 | 11.50 | False |

## 9. 1px Resize Thrash (`resize_thrash`, `synthetic_dense_240bars`)

| Control | Regime | Width x Height | Steps | P50 (us) | P95 (us) | Alloc/Step (B) | Heap Delta (KB) | Layout Rebuilds | Chunk Rebuilds |
|---|---|---|---:|---:|---:|---:|---:|---:|---:|
| `SheetMusicControl` | `clamped_720p` | `1280 x 721..740` | 20 | 682.2 | 943.9 | 0.0 | 0.2 | 0 | 0 |
| `SheetMusicControl` | `clamped_1080p` | `1920 x 1081..1100` | 20 | 780.8 | 925.0 | 0.0 | 0.2 | 0 | 0 |
| `SheetMusicControl` | `unclamped_split_view` | `1280 x 161..180` | 20 | 600.5 | 676.5 | 0.0 | 0.2 | 0 | 0 |
| `FallingNotesControl` | `height_1px` | `1280 x 300..319` | 20 | 212.9 | 236.6 | 0.0 | 0.2 | 0 | 0 |
| `TopTimelineControl` | `width_1px` | `1280..1299 x 44` | 20 | 102.7 | 122.2 | 0.0 | 0.1 | 0 | 0 |
| `AccuracyChartControl` | `height_1px` | `900 x 200..219` | 20 | 277.1 | 288.1 | 0.0 | 0.1 | 0 | 0 |

## 10. Wake Latency & Output Jitter (`output_jitter`)

| Metric | Samples | Median | P95 | Min | Max |
|---|---:|---:|---:|---:|---:|
| MIDI `NoteOn` -> `WakeRequested` (us) | 20 | 0.10 us | 0.21 us | 0.00 us | 0.30 us |
| `StopwatchOutputScheduler` Note Error under 45ms Hitches (ms) | 3 | 0.813 ms | 0.972 ms | 0.507 ms | 0.990 ms |
| `StopwatchOutputScheduler` Metronome Beat Error (ms) | 2 | 0.216 ms | 0.294 ms | 0.130 ms | 0.303 ms |

- Notes dispatched during 24 x 45ms UI thread stalls: `5` (metronome beats=`3`)

## 11. Multicore Throughput (`multicore`: `MC-1`..`MC-5`)

| Opportunity | Workload | Primary Result | Secondary Detail |
|---|---|---|---|
| `MC-1` Batch MIDI Import | 16 files | `Parallel = 21.0 ms` vs `Sequential = 97.7 ms` | `Speedup = 4.66x` |
| `MC-2` Lazy + Parallel `SKPicture` Chunks | 240 bars (120 chunks) | `Cold 1st Frame = 2.14 ms` (778.3 KB) | `Background All Chunks = 11.2 ms` (120/120) |
| `MC-3` Async Song Quantize | 240 bars (5 runs) | `Median = 15.54 ms` | `P95 = 15.93 ms`, `Max = 16.02 ms` |
| `MC-4` Parallel Type-1 Parse | 4 tracks, 3840 notes (7686 events) | `Median = 0.81 ms` | `P95 = 0.94 ms`, `Alloc = 696.2 KB` |
| `MC-5` Async Persistence | 20 runs + settings saves | `Enqueue Median = 0.004 ms` | `Enqueue P95 = 0.162 ms`, `Flush = 126.2 ms` |

