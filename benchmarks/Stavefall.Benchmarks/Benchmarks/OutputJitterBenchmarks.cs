using System.Diagnostics;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Stavefall.App.Audio;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Stavefall.Midi;
using Stavefall.Midi.Devices;

namespace Stavefall.Benchmarks.Benchmarks;

internal static class OutputJitterBenchmarks
{
    internal static OutputJitterReport Run(string sampleTwoHandsPath, string scratchRoot)
    {
        Console.WriteLine("[Suite 10] Wake Latency & Output Jitter (output_jitter: MIDI NoteOn->Wake & StopwatchOutputScheduler under 45ms UI hitches)...");
        BenchmarkAvaloniaHost.EnsureSetup();

        LatencyStatsUs wakeStats = MeasureWakeLatency(sampleTwoHandsPath, scratchRoot, warmup: 5, trials: 20);
        (int hitchDispatched, LatencyStatsMs noteErrorMs, int beatCount, LatencyStatsMs beatErrorMs) =
            MeasureSchedulerJitterUnderHitches(hitchMs: 45, hitchCount: 24);

        Console.WriteLine(
            $"  - MIDI->Wake: median={wakeStats.MedianUs:F2} us, p95={wakeStats.P95Us:F2} us | " +
            $"Scheduler Note Error: median={noteErrorMs.MedianMs:F3} ms, p95={noteErrorMs.P95Ms:F3} ms (hitch_notes={hitchDispatched}) | " +
            $"Metronome Error: median={beatErrorMs.MedianMs:F3} ms, p95={beatErrorMs.P95Ms:F3} ms (beats={beatCount})");

        return new OutputJitterReport
        {
            WakeTrials = wakeStats.SamplesUs.Count,
            WakeLatencyUs = wakeStats,
            HitchMs = 45,
            HitchCount = 24,
            HitchDispatchedNoteCount = hitchDispatched,
            SchedulerNoteErrorMs = noteErrorMs,
            MetronomeBeatCount = beatCount,
            SchedulerMetronomeErrorMs = beatErrorMs
        };
    }

    private static LatencyStatsUs MeasureWakeLatency(string sampleTwoHandsPath, string scratchRoot, int warmup, int trials)
    {
        string runDir = Path.Combine(scratchRoot, $"wake_{Guid.NewGuid():N}");
        string libraryDir = Path.Combine(runDir, "Library");
        string historyDir = Path.Combine(runDir, "History");
        Directory.CreateDirectory(libraryDir);
        Directory.CreateDirectory(historyDir);

        try
        {
            var settingsStore = new SettingsStore(runDir);
            AppSettings settings = new AppSettings { OutputMode = MidiOutputMode.None }.Normalize();
            settingsStore.Save(settings);
            settingsStore.Flush();

            var libraryService = new LibraryService(libraryDir);
            SongImportResult imported = libraryService.ImportFile(sampleTwoHandsPath);
            if (!imported.IsSuccess || imported.Song is null)
            {
                throw new InvalidOperationException($"Failed to import '{sampleTwoHandsPath}': {imported.ErrorMessage}");
            }

            libraryService.Flush();
            var historyStore = new RunHistoryStore(historyDir, libraryService);
            var clock = new BenchmarkPracticeClock();
            var midiInput = new BenchmarkMidiInput();
            midiInput.SetDevices("Benchmark FP-10");
            var midiOutput = new BenchmarkMidiOutput();

            using var deviceManager = new MidiDeviceManager(
                midiInput,
                midiOutput,
                settingsStore,
                enableBackgroundPolling: false,
                ownsDevices: false,
                initialSettings: settings);

            using var vm = new MainViewModel(
                libraryService,
                settingsStore,
                historyStore,
                deviceManager,
                engine: null,
                clock: clock,
                keyboardMapper: null,
                clickPlayer: NullMetronomeClickPlayer.Instance);

            vm.Practice.CountInEnabled = false;
            vm.Practice.LoadSong(imported.Song);
            vm.NavigateToPractice();

            long wakeTimestamp = 0;
            vm.WakeRequested += () => Volatile.Write(ref wakeTimestamp, Stopwatch.GetTimestamp());

            var samplesUs = new List<double>(trials);
            int total = warmup + trials;
            for (int i = 0; i < total; i++)
            {
                // Return to idle and reset _wakePending = 0
                clock.AdvanceMs(300.0);
                vm.StepFrame(clock.NowTicks);

                Volatile.Write(ref wakeTimestamp, 0);
                long t0 = Stopwatch.GetTimestamp();
                midiInput.EmitEvent(new MidiInputEvent(clock.NowTicks, 0x90, 60, 96, MidiEventKind.NoteOn));
                long wt = Volatile.Read(ref wakeTimestamp);

                // Release note cleanly for next trial
                midiInput.EmitEvent(new MidiInputEvent(clock.NowTicks, 0x80, 60, 0, MidiEventKind.NoteOff));
                clock.AdvanceMs(300.0);
                vm.StepFrame(clock.NowTicks);

                if (i >= warmup && wt > 0)
                {
                    samplesUs.Add(Math.Round(Stopwatch.GetElapsedTime(t0, wt).TotalMicroseconds, 2));
                }
            }

            return new LatencyStatsUs
            {
                MedianUs = Math.Round(BenchmarkStats.Median(samplesUs), 2),
                P95Us = Math.Round(BenchmarkStats.Percentile(samplesUs, 0.95), 2),
                MinUs = samplesUs.Count > 0 ? Math.Round(samplesUs.Min(), 2) : 0.0,
                MaxUs = samplesUs.Count > 0 ? Math.Round(samplesUs.Max(), 2) : 0.0,
                SamplesUs = samplesUs
            };
        }
        finally
        {
            try
            {
                if (Directory.Exists(runDir))
                {
                    Directory.Delete(runDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static (int HitchDispatched, LatencyStatsMs NoteErrorMs, int BeatCount, LatencyStatsMs BeatErrorMs)
        MeasureSchedulerJitterUnderHitches(int hitchMs, int hitchCount)
    {
        byte[] midiBytes = BuildSteady120BpmMidi(bars: 4);
        using var ms = new MemoryStream(midiBytes, writable: false);
        SongModel song = new MidiFileImporter().Import(ms, "JitterProbe120Bpm").Song
            ?? throw new InvalidOperationException("Failed to import steady 120 BPM jitter probe MIDI.");

        var recOutput = new RecordingMidiOutput();
        recOutput.SetDevices("Jitter Synth");
        recOutput.Open(0, out _);

        var beatTimestamps = new List<long>(8);
        var beatSync = new object();

        int hitchDispatched = 0;
        using (var scheduler = new StopwatchOutputScheduler(
            StopwatchClock.Shared,
            recOutput,
            _ =>
            {
                lock (beatSync)
                {
                    beatTimestamps.Add(Stopwatch.GetTimestamp());
                }
            },
            lookaheadMs: 140.0,
            startBackgroundThread: true,
            timerResolutionProvider: OperatingSystem.IsWindows() ? WinMmTimerResolutionProvider.Instance : null))
        {
            using var engine = new PracticeEngine(StopwatchClock.Shared, midiOutput: recOutput);
            engine.LoadSong(song);
            engine.SetMode(PracticeMode.Listen);
            engine.SetCountInEnabled(false);
            engine.SetMetronomeEnabled(true);
            engine.SetOutputScheduler(scheduler);

            engine.Play();
            engine.Update(StopwatchClock.Shared.NowTicks);

            for (int h = 0; h < hitchCount; h++)
            {
                int before = recOutput.Count;
                Thread.Sleep(hitchMs);
                int after = recOutput.Count;
                if (after > before)
                {
                    hitchDispatched += after - before;
                }

                engine.Update(StopwatchClock.Shared.NowTicks);
            }

            engine.Stop();
        }

        IReadOnlyList<(int Note, long TimestampTicks)> recordedNotes = recOutput.SnapshotNotes();
        var noteErrors = new List<double>();
        if (recordedNotes.Count >= 2 && song.Notes.Count >= 2)
        {
            // Compare relative to the first future-scheduled note (index 1 at 250 ms) to exclude synchronous Play() latency.
            int baseIdx = recordedNotes.Count > 2 ? 1 : 0;
            long baseTicks = recordedNotes[baseIdx].TimestampTicks;
            double baseExpectedMs = song.Notes[baseIdx].StartTimeMs;

            int count = Math.Min(recordedNotes.Count, song.Notes.Count);
            for (int i = baseIdx + 1; i < count; i++)
            {
                double actualDeltaMs = Stopwatch.GetElapsedTime(baseTicks, recordedNotes[i].TimestampTicks).TotalMilliseconds;
                double expectedDeltaMs = song.Notes[i].StartTimeMs - baseExpectedMs;
                noteErrors.Add(Math.Round(Math.Abs(actualDeltaMs - expectedDeltaMs), 3));
            }
        }

        long[] beats;
        lock (beatSync)
        {
            beats = [.. beatTimestamps];
        }

        var beatErrors = new List<double>();
        for (int i = 1; i < beats.Length; i++)
        {
            double intervalMs = Stopwatch.GetElapsedTime(beats[i - 1], beats[i]).TotalMilliseconds;
            beatErrors.Add(Math.Round(Math.Abs(intervalMs - 500.0), 3));
        }

        return (hitchDispatched, BuildMsStats(noteErrors), beats.Length, BuildMsStats(beatErrors));
    }

    private static byte[] BuildSteady120BpmMidi(int bars)
    {
        const int ppqn = 480;
        var track = new TrackChunk();
        track.Events.Add(new TimeSignatureEvent(4, 4));
        track.Events.Add(new SetTempoEvent(500_000)); // 120 BPM => 500 ms/beat, 250 ms/eighth

        // Emit 8 eighth-notes per bar with strictly monotonic start times so output order matches song.Notes order.
        const long stepTicks = 240; // eighth note
        const long durTicks = 180;
        long cursor = 0;
        int noteIdx = 0;

        for (int b = 0; b < bars; b++)
        {
            for (int n = 0; n < 8; n++)
            {
                byte pitch = (byte)(60 + (noteIdx % 12));
                var on = new NoteOnEvent((SevenBitNumber)pitch, (SevenBitNumber)90)
                {
                    DeltaTime = cursor == 0 && track.Events.Count == 2 ? 0 : (stepTicks - durTicks)
                };
                if (noteIdx == 0)
                {
                    on.DeltaTime = 0;
                }

                var off = new NoteOffEvent((SevenBitNumber)pitch, (SevenBitNumber)0)
                {
                    DeltaTime = durTicks
                };
                track.Events.Add(on);
                track.Events.Add(off);
                cursor += stepTicks;
                noteIdx++;
            }
        }

        var midi = new MidiFile(track)
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision(ppqn)
        };
        using var ms = new MemoryStream();
        midi.Write(ms, MidiFileFormat.SingleTrack);
        return ms.ToArray();
    }

    private static LatencyStatsMs BuildMsStats(List<double> samples)
    {
        return new LatencyStatsMs
        {
            MedianMs = Math.Round(BenchmarkStats.Median(samples), 3),
            P95Ms = Math.Round(BenchmarkStats.Percentile(samples, 0.95), 3),
            MinMs = samples.Count > 0 ? Math.Round(samples.Min(), 3) : 0.0,
            MaxMs = samples.Count > 0 ? Math.Round(samples.Max(), 3) : 0.0,
            SamplesMs = samples
        };
    }

    private sealed class RecordingMidiOutput : IMidiOutput
    {
        private readonly Lock _sync = new();
        private readonly List<(int Note, long TimestampTicks)> _notes = new(64);
        private readonly List<MidiDeviceInfo> _devices = [];
        private MidiDeviceInfo? _currentDevice;
        private MidiConnectionState _state = MidiConnectionState.Disconnected;

        public MidiConnectionState State => _state;
        public MidiDeviceInfo? CurrentDevice => _currentDevice;

        public int Count
        {
            get
            {
                lock (_sync)
                {
                    return _notes.Count;
                }
            }
        }

        public void SetDevices(params string[] names)
        {
            _devices.Clear();
            for (int i = 0; i < names.Length; i++)
            {
                _devices.Add(new MidiDeviceInfo(i, names[i], MidiDeviceInfo.MatchesRolandOrFp10(names[i])));
            }
        }

        public IReadOnlyList<MidiDeviceInfo> GetDevices() => _devices;

        public bool Open(int deviceIndex, out string? errorMessage)
        {
            _currentDevice = _devices[deviceIndex];
            _state = MidiConnectionState.Connected;
            errorMessage = null;
            return true;
        }

        public void SendNoteOn(int channel, int note, int velocity)
        {
            if (channel == MetronomeScheduler.DrumChannel)
            {
                return;
            }

            long ts = Stopwatch.GetTimestamp();
            lock (_sync)
            {
                _notes.Add((note, ts));
            }
        }

        public void SendNoteOff(int channel, int note)
        {
        }

        public void SendControlChange(int channel, int controller, int value)
        {
        }

        public void SendAllNotesOff()
        {
        }

        public void Close()
        {
            _currentDevice = null;
            _state = MidiConnectionState.Disconnected;
        }

        public IReadOnlyList<(int Note, long TimestampTicks)> SnapshotNotes()
        {
            lock (_sync)
            {
                return [.. _notes];
            }
        }

        public void Dispose()
        {
        }
    }
}
