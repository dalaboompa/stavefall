using System.Text;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class StabilityAndPedagogyTests : IDisposable
{
    private readonly string _scratchDir;

    public StabilityAndPedagogyTests()
    {
        _scratchDir = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_stability_pedagogy",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchDir))
        {
            Directory.Delete(_scratchDir, recursive: true);
        }
    }

    [Fact]
    public void StavefallCore_DoesNotReferenceDryWetMidi()
    {
        var referencedNames = typeof(SongModel).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(static n => !string.IsNullOrEmpty(n))
            .ToArray();

        Assert.DoesNotContain(referencedNames, n => n!.Contains("DryWetMidi", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MidiOutputMode_IncludesBuiltInPiano_AndDefaultInterfacePropertyReturnsFalse()
    {
        Assert.Equal(3, (int)MidiOutputMode.BuiltInPiano);
        IMidiOutput fake = new FakeMidiOutput();
        Assert.False(fake.IsVirtualOrBuiltIn);
    }

    [Fact]
    public void AtomicFileHelper_WriteAllTextAtomic_WritesUtf8WithoutBomAndZeroTempFiles()
    {
        string targetPath = Path.Combine(_scratchDir, "atomic_utf8.json");
        const string payload = "{\"title\":\"Für Elise — Café\",\"ok\":true}";

        AtomicFileHelper.WriteAllTextAtomic(targetPath, payload);

        byte[] raw = File.ReadAllBytes(targetPath);
        Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);
        Assert.Equal(payload, Encoding.UTF8.GetString(raw));
        Assert.Empty(Directory.GetFiles(_scratchDir, "*.tmp"));
    }

    [Fact]
    public async Task StoragePathCoordinator_ReentrantFlushInsideCallbacks_NeverDeadlocks()
    {
        string coordPath = Path.Combine(_scratchDir, "reentrant_flush.json");
        var coordinator = StoragePathCoordinator.ForPath(coordPath);
        bool fireAndForgetCompleted = false;
        bool gatedCompleted = false;

        coordinator.EnqueueFireAndForget(() =>
        {
            Assert.True(coordinator.Flush(TimeSpan.FromSeconds(1)));
            coordinator.Flush();
            fireAndForgetCompleted = true;
        });

        var gateTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.EnqueueGated(gateTcs.Task, () =>
        {
            Assert.True(coordinator.Flush(TimeSpan.FromSeconds(1)));
            gatedCompleted = true;
        });
        gateTcs.SetResult(true);

        Task<bool> outerFlush = Task.Run(() => coordinator.Flush(TimeSpan.FromSeconds(3)));
        Task completed = await Task.WhenAny(outerFlush, Task.Delay(TimeSpan.FromSeconds(4)));
        Assert.Same(outerFlush, completed);
        Assert.True(await outerFlush);
        Assert.True(fireAndForgetCompleted);
        Assert.True(gatedCompleted);
    }

    [Fact]
    public void RunHistoryStore_SnapshotPendingIncludesCoalescedQueue_And_TryLoadForQueryPreservesPendingWhenWriteFails()
    {
        string histDir = Path.Combine(_scratchDir, "history_pending_snapshot");
        var store = new RunHistoryStore(histDir);
        DateTime baseUtc = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        store.RecordRun(MakeRun("r1", "song-1", baseUtc, 80.0));

        // Lock runs.json with FileShare.None so both TryLoadIndex and Save fail -> GetAll uses SnapshotPendingOnly!
        using (var fullLock = new FileStream(store.RunsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            store.EnqueueRecordRun(MakeRun("r2", "song-1", baseUtc.AddMinutes(1), 90.0));
            IReadOnlyList<PracticeRunResult> snapshotRuns = store.GetAll();
            Assert.Contains(snapshotRuns, r => r.Id == "r2");
            Assert.Equal(90.0, store.GetBestScoreForSong("song-1"));
        }

        Assert.True(store.Flush(TimeSpan.FromSeconds(5)));

        // Lock runs.json with FileShare.Read (read succeeds via IndexCache/shared read, write fails on Replace!)
        using (var readOnlyLock = new FileStream(store.RunsFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            store.EnqueueRecordRun(MakeRun("r3", "song-1", baseUtc.AddMinutes(2), 95.0));
            IReadOnlyList<PracticeRunResult> queryRuns = store.GetAll();
            Assert.Contains(queryRuns, r => r.Id == "r1");
            Assert.Contains(queryRuns, r => r.Id == "r2");
            Assert.Contains(queryRuns, r => r.Id == "r3");
            Assert.Equal(95.0, store.GetBestScoreForSong("song-1"));
        }

        Assert.True(store.Flush(TimeSpan.FromSeconds(5)));
        IReadOnlyList<PracticeRunResult> persisted = new RunHistoryStore(histDir).GetAll();
        Assert.Equal(3, persisted.Count);
    }

    [Fact]
    public void SongModel_TickToTimeMs_SingleTempoStartingAfterTickZero_IntegratesPreChangeTicksAt120Bpm()
    {
        var song = new SongModel(
            Id: "tempo-offset",
            Title: "Tempo Offset",
            FilePath: "tempo-offset.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 3000.0,
            TotalTicks: 2880,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 80, 0, 480, 0.0, 500.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(1920, 2000.0, 250_000, 240.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        // Before tick 1920: integrated at default 500,000 us/beat (120 BPM) -> 480 ticks = 500 ms, 960 ticks = 1000 ms.
        Assert.Equal(500.0, song.TickToTimeMs(480), precision: 6);
        Assert.Equal(1000.0, song.TickToTimeMs(960), precision: 6);
        // At and after tick 1920: uses segment (2000ms + 480 ticks @ 240 BPM = 2250ms).
        Assert.Equal(2000.0, song.TickToTimeMs(1920), precision: 6);
        Assert.Equal(2250.0, song.TickToTimeMs(2400), precision: 6);
    }

    [Theory]
    [InlineData(0, true, 68, 4, 1)]   // A minor: G# (letter 4 = G, +1)
    [InlineData(-1, true, 61, 0, 1)]  // D minor: C# (letter 0 = C, +1)
    [InlineData(-1, true, 71, 6, 0)]  // D minor: B natural (letter 6 = B, 0)
    [InlineData(-2, true, 66, 3, 1)]  // G minor: F# (letter 3 = F, +1)
    [InlineData(-3, true, 71, 6, 0)]  // C minor: B natural (letter 6 = B, 0)
    [InlineData(3, true, 65, 2, 1)]   // F# minor: E# (letter 2 = E, +1)
    public void SheetMusicQuantizer_MinorKeySpelling_SpellsRaisedSixthAndSeventhCorrectly(
        sbyte keyFifths,
        bool isMinor,
        int midiPitch,
        int expectedLetter,
        int expectedAlteration)
    {
        _ = SheetMusicQuantizer.ComputeStaffStep(midiPitch, StaffKind.Treble, keyFifths, isMinor, out int letter, out int alt);
        Assert.Equal(expectedLetter, letter);
        Assert.Equal(expectedAlteration, alt);
    }

    [Fact]
    public void SheetMusicQuantizer_MinorKeyAndFingerings_PropagateToQuantizedNoteheads()
    {
        // D minor (-1 flat, IsMinor=true): C#5 (73) should spell as C# (Sharp), not Db (Flat),
        // and SongModel.NoteFingerings (1..5) should populate QuantizedNotehead.Fingering on attack only.
        var song = new SongModel(
            Id: "minor-fingering",
            Title: "D Minor Fingering",
            FilePath: "d-minor.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 4000.0,
            TotalTicks: 3840,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 2, 0, 70, 69, 73, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 73, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),       // C#5 with fingering 3
                new SongNote(1, 0, 0, 69, 90, 1440, 960, 1500.0, 1000.0, HandAssignment.Right) // A4 tied across barline, fingering 1
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, -1, true)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ])
        {
            NoteFingerings = new Dictionary<int, byte>
            {
                [0] = 3,
                [1] = 1
            }
        };

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        Assert.Equal(2, score.Measures.Count);
        Assert.True(score.Measures[0].KeyIsMinor);

        QuantizedNotehead cSharpHead = score.Measures[0].TrebleEvents[0].Noteheads[0];
        Assert.Equal(AccidentalKind.Sharp, cSharpHead.Accidental);
        Assert.Equal((byte)3, cSharpHead.Fingering);

        QuantizedNotehead bar1TiedOut = score.Measures[0].TrebleEvents[^1].Noteheads[0];
        Assert.Equal((byte)1, bar1TiedOut.Fingering);

        QuantizedNotehead bar2TiedIn = score.Measures[1].TrebleEvents[0].Noteheads[0];
        Assert.True(bar2TiedIn.IsTiedFromPrevious);
        Assert.Null(bar2TiedIn.Fingering);
    }

    private static PracticeRunResult MakeRun(string id, string songId, DateTime completedUtc, double accuracy)
        => new(
            Id: id,
            SongId: songId,
            SongTitle: "Stability Test",
            CompletedUtc: completedUtc,
            Mode: PracticeMode.PlayAlong,
            Hand: PracticeHand.Both,
            IsLoop: false,
            LoopStartBar: null,
            LoopEndBar: null,
            TempoPercent: 100,
            AccuracyPercent: accuracy,
            TotalExpectedNotes: 10,
            PerfectCount: 9,
            GoodCount: 0,
            OkCount: 0,
            MissCount: 1,
            WrongNoteCount: 0,
            MaxCombo: 9,
            BarMistakeCounts: new Dictionary<int, int>());
}
