# HandsFree Performance Baseline (`win-x64` & `win-arm64`)

## Environment & Configuration

| Property | Value |
|---|---|
| Timestamp (UTC) | `2026-11-27T05:12:15Z` |
| Git Commit | `unknown` |
| Configuration | `Release` |
| .NET SDK / Runtime | `10.0.404` / `.NET 10.0.15` |
| OS | `Microsoft Windows 10.0.26300` |
| Architecture | `X64` |
| CPU | `AMD Ryzen 7 7700 8-Core Processor` (16 logical cores) |

## 1. Startup Time (`win-x64`, Target < 2000 ms)

> Cold methodology: Published single-file HandsFree.App.exe invoked with fresh DOTNET_BUNDLE_EXTRACT_BASE_DIR and fresh HANDSFREE_DATA_DIR per trial (OS standby file cache on .exe itself may remain warm).

| Probe | Median (ms) | P95 (ms) | Min (ms) | Max (ms) | Samples |
|---|---:|---:|---:|---:|---:|
| Unmodified external (warm) | 1578.5 | 1772.3 | 1500.7 | 1778.2 | 5 |
| Cold wall (`STARTUP_EXIT=1`) | 1427.2 | 1472.4 | 1408.7 | 1475.1 | 5 |
| Cold internal `init_ms` | 884.1 | 936.7 | 874.2 | 946.3 | 5 |
| Cold internal `loaded_ms` | 1197.7 | 1243.0 | 1183.4 | 1252.0 | 5 |
| Cold internal `first_frame_ms` | 1148.9 | 1194.1 | 1134.0 | 1202.9 | 5 |
| Warm wall (`STARTUP_EXIT=1`) | 1414.3 | 1519.8 | 1332.3 | 1538.5 | 10 |
| Warm internal `init_ms` | 908.7 | 1000.0 | 858.2 | 1030.0 | 10 |
| Warm internal `loaded_ms` | 1240.0 | 1349.5 | 1171.2 | 1371.7 | 10 |
| Warm internal `first_frame_ms` | 1184.6 | 1293.7 | 1118.7 | 1317.1 | 10 |

## 2. Idle CPU & Render Frame Rate (`win-x64`, 12s Settled Window)

| Scenario | Window (ms) | CPU Delta (ms) | System CPU (%) | Core CPU (%) | Frames | Idle Render FPS |
|---|---:|---:|---:|---:|---:|---:|
| `idle_library` | 12009 | 187.5 | 0.098% | 1.561% | 0 | 0.00 |
| `idle_practice` | 12014 | 171.9 | 0.089% | 1.431% | 0 | 0.00 |

## 3. Memory Footprint (`win-x64`, Target < 200 MB Typical)

| Stage | Working Set (MB) | Private Bytes (MB) | Managed Before GC (MB) | Managed Live (MB) | GC Heap Size (MB) |
|---|---:|---:|---:|---:|---:|
| Idle Library | 303.36 | 278.09 | 6.62 | 10.16 | 13.96 |
| Sample Loaded (`simple_two_hands`) | 370.50 | 353.15 | 21.93 | 14.46 | 18.33 |
| Dense (`FallingNotes`) | 393.37 | 406.16 | 18.48 | 16.03 | 20.14 |
| Dense (`SheetMusic`) | 392.28 | 404.60 | 16.25 | 16.13 | 18.32 |
| Dense (`SplitView`) | 393.55 | 404.61 | 18.00 | 17.84 | 18.53 |
| After 10 Song Switches + GC | 471.54 | 480.98 | 17.97 | 17.93 | 20.63 |

## 4. MIDI Loading, Hand Splitting & Quantization Pipeline

| Workload | Notes | Bars | Import Median (ms) | Import Alloc (KB) | Split Median (ms) | Split Alloc (KB) | Q1/16 Median (ms) | Q1/16 Alloc (KB) | Q1/32 Median (ms) | Q1/32 Alloc (KB) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `c_major_scale` | 15 | 4 | 0.368 | 33.3 | 0.003 | 1.2 | 0.008 | 9.4 | 0.007 | 9.4 |
| `simple_two_hands` | 32 | 4 | 0.432 | 53.2 | 0.005 | 1.6 | 0.017 | 15.4 | 0.015 | 15.4 |
| `tempo_and_meter_changes` | 30 | 6 | 0.410 | 54.2 | 0.006 | 1.5 | 0.021 | 20.4 | 0.021 | 20.4 |
| `synthetic_dense_240bars` | 5939 | 240 | 8.389 | 5768.4 | 0.395 | 88.7 | 3.481 | 3729.6 | 3.530 | 3750.3 |

## 5. Engine & SkiaSharp Frame Timing + Allocations (`synthetic_dense_240bars`)

| Path | Resolution | P50 (us) | P95 (us) | Max (us) | Alloc/Frame (B) | Max Single Alloc (B) | Cold 1st Frame (ms / KB) |
|---|---|---:|---:|---:|---:|---:|---:|
| `PracticeEngine.Update` | — | 1.8 | 2.5 | 8.1 | 0.0 | 0 | — |
| `FallingNotesControl.DrawFrame` | 1280x720 | 869.2 | 976.0 | 1283.6 | 0.0 | 0 | — |
| `SheetMusicControl.DrawFrame` | 1280x720 | 919.0 | 1014.7 | 1222.9 | 0.0 | 0 | 32.07 ms / 1846.9 KB |
| `TopTimelineControl.DrawFrame` | 1280x720 | 1264.8 | 1556.8 | 2214.1 | 0.0 | 0 | — |
| `AccuracyChartControl.DrawFrame` | 1280x720 | 739.8 | 874.6 | 1060.9 | 0.0 | 0 | — |
| `FallingNotesControl.DrawFrame` | 1920x1080 | 1015.5 | 1141.6 | 1330.9 | 0.0 | 0 | — |
| `SheetMusicControl.DrawFrame` | 1920x1080 | 1315.8 | 1572.7 | 2060.0 | 0.0 | 0 | 13.86 ms / 1818.6 KB |
| `TopTimelineControl.DrawFrame` | 1920x1080 | 2272.9 | 3090.4 | 5106.3 | 0.0 | 0 | — |
| `AccuracyChartControl.DrawFrame` | 1920x1080 | 1251.5 | 1322.5 | 1401.1 | 0.0 | 0 | — |

## 6. `win-x64` & `win-arm64` Single-File Publish & Static/IL/R2R Inspection (< 80 MB Target)

| RID | `.exe` Size (bytes / MB) | `.zip` Size (bytes / MB) | Under 80 MB | Host PE Machine | Bundle Files | R2R Verified | Native DLLs & Parity |
|---|---:|---:|---|---|---:|---|---|
| `win-x64` | 49,148,500 (46.87 MB) | 43,705,899 (41.68 MB) | True | `0x8664` | 207 | False | av_libglesv2.dll, libHarfBuzzSharp.dll, libSkiaSharp.dll (parity=True) |
| `win-arm64` | 47,835,134 (45.62 MB) | 41,720,690 (39.79 MB) | True | `0xAA64` | 207 | False | av_libglesv2.dll, libHarfBuzzSharp.dll, libSkiaSharp.dll (parity=True) |

### Key Managed Assemblies & Native DLL Inspection

| RID | File | Type | Size (B) | PE Machine | Flags / Parity | R2R |
|---|---|---|---:|---|---|---|
| `win-x64` | `av_libglesv2.dll` | Native | 5,426,176 | `0x8664` | Match=True | — |
| `win-x64` | `libHarfBuzzSharp.dll` | Native | 1,804,872 | `0x8664` | Match=True | — |
| `win-x64` | `libSkiaSharp.dll` | Native | 9,414,216 | `0x8664` | Match=True | — |
| `win-x64` | `HandsFree.App.dll` | Managed | 1,428,992 | `0x8664` | `ILOnly` (R2R dir=0 B) | False |
| `win-x64` | `HandsFree.Core.dll` | Managed | 197,632 | `0x014C` | `ILOnly` (R2R dir=0 B) | False |
| `win-x64` | `HandsFree.Midi.dll` | Managed | 32,768 | `0x014C` | `ILOnly` (R2R dir=0 B) | False |
| `win-arm64` | `av_libglesv2.dll` | Native | 5,145,088 | `0xAA64` | Match=True | — |
| `win-arm64` | `libHarfBuzzSharp.dll` | Native | 1,895,968 | `0xAA64` | Match=True | — |
| `win-arm64` | `libSkiaSharp.dll` | Native | 7,948,344 | `0xAA64` | Match=True | — |
| `win-arm64` | `HandsFree.App.dll` | Managed | 1,428,992 | `0xAA64` | `ILOnly` (R2R dir=0 B) | False |
| `win-arm64` | `HandsFree.Core.dll` | Managed | 197,120 | `0x014C` | `ILOnly` (R2R dir=0 B) | False |
| `win-arm64` | `HandsFree.Midi.dll` | Managed | 32,768 | `0x014C` | `ILOnly` (R2R dir=0 B) | False |

- `HandsFree.Benchmarks` absent in bundle/deps.json: `x64=True`, `arm64=True`
- `DryWetMidi.Native` absent in bundle/deps.json: `x64=True`, `arm64=True`

