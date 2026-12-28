using System.Text;
using System.Text.Json;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Stavefall.Core.Engine;
using Stavefall.Core.Fingering;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class AutoFingeringIntegrationAndPersistenceTests : IDisposable
{
    private readonly string _scratchRoot;

    public AutoFingeringIntegrationAndPersistenceTests()
    {
        _scratchRoot = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_autofinger_persist",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            Directory.Delete(_scratchRoot, recursive: true);
        }
    }

    [Fact]
    public void MusicXmlImporter_ParsesCircledUnicodeAnchorNumerals1Through5()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <score-partwise version="3.1">
              <part-list><score-part id="P1"><part-name>Piano</part-name></score-part></part-list>
              <part id="P1">
                <measure number="1">
                  <attributes>
                    <divisions>1</divisions>
                    <time><beats>5</beats><beat-type>4</beat-type></time>
                    <clef><sign>G</sign><line>2</line></clef>
                  </attributes>
                  <note><pitch><step>C</step><octave>4</octave></pitch><duration>1</duration><notations><technical><fingering>①</fingering></technical></notations></note>
                  <note><pitch><step>D</step><octave>4</octave></pitch><duration>1</duration><notations><technical><fingering>②</fingering></technical></notations></note>
                  <note><pitch><step>E</step><octave>4</octave></pitch><duration>1</duration><notations><technical><fingering>③</fingering></technical></notations></note>
                  <note><pitch><step>F</step><octave>4</octave></pitch><duration>1</duration><notations><technical><fingering>④</fingering></technical></notations></note>
                  <note><pitch><step>G</step><octave>4</octave></pitch><duration>1</duration><notations><technical><fingering>⑤</fingering></technical></notations></note>
                </measure>
              </part>
            </score-partwise>
            """;

        string path = Path.Combine(_scratchRoot, "circled_anchors.musicxml");
        File.WriteAllText(path, xml, Encoding.UTF8);

        SongImportResult result = new MusicXmlImporter().ImportFile(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        SongModel song = result.Song!;
        Assert.NotNull(song.NoteFingerings);
        Assert.Equal(5, song.NoteFingerings!.Count);
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal((byte)(i + 1), song.NoteFingerings[i]);
        }
    }

    [Fact]
    public void SheetMusicQuantizer_NoteFingeringsOverride_SupportsDefaultReplaceAndClearWithoutMutatingSong()
    {
        var song = new SongModel(
            "quant-override",
            "Quant Override",
            "q.musicxml",
            1,
            480,
            2000.0,
            1920,
            0,
            [new SongTrack(0, "RH", 2, 0, 62, 60, 64, HandAssignment.Right)],
            [
                new SongNote(0, 0, 0, 60, 80, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 64, 80, 480, 480, 500.0, 500.0, HandAssignment.Right)
            ],
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, 4, 4)],
            [new KeySignatureChange(0, 0.0, 0, false)],
            [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)])
        {
            NoteFingerings = new Dictionary<int, byte> { [0] = 1, [1] = 3 }
        };

        // Default (null override) uses song.NoteFingerings.
        QuantizedScore defaultScore = SheetMusicQuantizer.Quantize(song);
        Assert.Equal((byte)1, defaultScore.Measures[0].TrebleEvents[0].Noteheads[0].Fingering);
        Assert.Equal((byte)3, defaultScore.Measures[0].TrebleEvents[1].Noteheads[0].Fingering);

        // Explicit override replaces song.NoteFingerings without mutating song.
        var customOverride = new Dictionary<int, byte> { [0] = 2, [1] = 5 };
        QuantizedScore overridden = SheetMusicQuantizer.Quantize(song, [HandAssignment.Right, HandAssignment.Right], QuantizationGrid.Sixteenth, customOverride);
        Assert.Equal((byte)2, overridden.Measures[0].TrebleEvents[0].Noteheads[0].Fingering);
        Assert.Equal((byte)5, overridden.Measures[0].TrebleEvents[1].Noteheads[0].Fingering);
        Assert.Equal((byte)1, song.NoteFingerings[0]);

        // Empty dictionary suppresses even MusicXML built-in fingerings.
        QuantizedScore cleared = SheetMusicQuantizer.QuantizeFromSpan(
            song,
            [HandAssignment.Right, HandAssignment.Right],
            QuantizationGrid.Sixteenth,
            new Dictionary<int, byte>(0));
        Assert.Null(cleared.Measures[0].TrebleEvents[0].Noteheads[0].Fingering);
        Assert.Null(cleared.Measures[0].TrebleEvents[1].Noteheads[0].Fingering);
    }

    [Fact]
    public void PracticeEngine_EffectiveNoteFingerings_TracksVersionsSupportsClearAndRevertAndRemainsZeroAllocOnUpdate()
    {
        var song = new SongModel(
            "eng-finger",
            "Engine Finger",
            "e.musicxml",
            1,
            480,
            2000.0,
            1920,
            0,
            [new SongTrack(0, "RH", 2, 0, 62, 60, 64, HandAssignment.Right)],
            [
                new SongNote(0, 0, 0, 60, 80, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 64, 80, 480, 480, 500.0, 500.0, HandAssignment.Right)
            ],
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, 4, 4)],
            [new KeySignatureChange(0, 0.0, 0, false)],
            [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)])
        {
            NoteFingerings = new Dictionary<int, byte> { [0] = 1, [1] = 3 }
        };

        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(song);

        int vAfterLoad = engine.FingeringVersion;
        Assert.Equal(vAfterLoad, engine.Snapshot.FingeringVersion);
        Assert.Equal((byte)1, engine.EffectiveNoteFingerings![0]);
        Assert.Equal((byte)3, engine.EffectiveNoteFingerings[1]);

        // SetNoteFingerings defensively copies and filters invalid entries.
        var mutable = new Dictionary<int, byte> { [0] = 2, [1] = 4, [-1] = 1, [5] = 9 };
        engine.SetNoteFingerings(mutable);
        mutable[0] = 5;

        Assert.Equal(vAfterLoad + 1, engine.FingeringVersion);
        Assert.Equal(engine.FingeringVersion, engine.Snapshot.FingeringVersion);
        Assert.Equal(2, engine.EffectiveNoteFingerings!.Count);
        Assert.Equal((byte)2, engine.EffectiveNoteFingerings[0]);
        Assert.Equal((byte)4, engine.EffectiveNoteFingerings[1]);

        // ClearNoteFingerings suppresses even MusicXML fingerings cleanly.
        engine.ClearNoteFingerings();
        Assert.Equal(vAfterLoad + 2, engine.FingeringVersion);
        Assert.NotNull(engine.EffectiveNoteFingerings);
        Assert.Empty(engine.EffectiveNoteFingerings!);

        // SetNoteFingerings(null) reverts to SongModel.NoteFingerings.
        engine.SetNoteFingerings(null);
        Assert.Equal(vAfterLoad + 3, engine.FingeringVersion);
        Assert.Equal((byte)1, engine.EffectiveNoteFingerings![0]);
        Assert.Equal((byte)3, engine.EffectiveNoteFingerings[1]);

        // Verify PracticeEngine.Update allocates 0 bytes with effective fingerings active.
        engine.SetNoteFingerings(new Dictionary<int, byte> { [0] = 1, [1] = 2 });
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        engine.Update(clock.NowTicks); // warm up

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int frame = 0; frame < 60; frame++)
        {
            clock.AdvanceMs(16.0);
            engine.Update(clock.NowTicks);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfter - allocBefore);
    }

    [Fact]
    public void AppSettings_AutoFingeringDefaultsNormalizeAndJsonRoundTrip()
    {
        string settingsDir = Path.Combine(_scratchRoot, "settings");
        var store = new SettingsStore(settingsDir);

        AppSettings defaults = store.Load();
        Assert.True(defaults.ShowFingerings);
        Assert.Equal(HandSize.M, defaults.DefaultHandSize);
        Assert.Equal(0, defaults.DefaultAutoFingeringDepth);
        Assert.False(defaults.HasSeenAutoFingeringTip);

        AppSettings saved = store.Save(new AppSettings
        {
            ShowFingerings = false,
            DefaultHandSize = HandSize.XL,
            DefaultAutoFingeringDepth = 7,
            HasSeenAutoFingeringTip = true
        });
        AppSettings reloaded = new SettingsStore(settingsDir).Load();
        Assert.Equal(saved, reloaded);
        Assert.False(reloaded.ShowFingerings);
        Assert.Equal(HandSize.XL, reloaded.DefaultHandSize);
        Assert.Equal(7, reloaded.DefaultAutoFingeringDepth);
        Assert.True(reloaded.HasSeenAutoFingeringTip);

        // Partial legacy JSON preserves new defaults.
        File.WriteAllText(store.SettingsFilePath, """{"theme":"Dark"}""");
        AppSettings fromPartial = new SettingsStore(settingsDir).Load();
        Assert.True(fromPartial.ShowFingerings);
        Assert.Equal(HandSize.M, fromPartial.DefaultHandSize);
        Assert.Equal(0, fromPartial.DefaultAutoFingeringDepth);
        Assert.False(fromPartial.HasSeenAutoFingeringTip);

        // Normalize clamps invalid hand size and depth.
        AppSettings normalized = (new AppSettings
        {
            DefaultHandSize = (HandSize)99,
            DefaultAutoFingeringDepth = 3
        }).Normalize();
        Assert.Equal(HandSize.M, normalized.DefaultHandSize);
        Assert.Equal(5, normalized.DefaultAutoFingeringDepth);
        Assert.Equal(0, (new AppSettings { DefaultAutoFingeringDepth = -2 }).Normalize().DefaultAutoFingeringDepth);
        Assert.Equal(9, (new AppSettings { DefaultAutoFingeringDepth = 99 }).Normalize().DefaultAutoFingeringDepth);

        // Undefined enum integer throws JsonException consistently with existing enum converters.
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("""{"defaultHandSize":999}""", StavefallJsonContext.Default.AppSettings));
    }

    [Fact]
    public async Task LibraryService_FingeringSidecarCrudRemoveCorruptRecoveryAndDataExportRoundTrip()
    {
        string dataRoot = Path.Combine(_scratchRoot, "appdata");
        string libDir = Path.Combine(dataRoot, "Library");
        string histDir = Path.Combine(dataRoot, "History");
        string sourceMidi = CreateSampleMidi(Path.Combine(_scratchRoot, "sample_sidecar.mid"));

        var settingsStore = new SettingsStore(dataRoot);
        settingsStore.Save(new AppSettings { DefaultHandSize = HandSize.S, DefaultAutoFingeringDepth = 6 });

        var service = new LibraryService(libDir);
        SongModel imported = service.ImportFile(sourceMidi).Song!;
        string entryId = imported.Id;

        Assert.Null(service.LoadSongFingerings(entryId));

        // Save with valid + invalid entries (invalid entries filtered out).
        var input = new Dictionary<int, byte> { [0] = 1, [1] = 3, [-1] = 2, [2] = 9 };
        Assert.True(await service.SaveSongFingeringsAsync(entryId, input, HandSize.S, depth: 6));

        string sidecarPath = service.GetSongFingeringsFilePath(entryId);
        Assert.True(File.Exists(sidecarPath));

        LibraryEntry? entry = service.GetById(entryId);
        Assert.NotNull(entry);
        Assert.True(entry!.HasAutoFingerings);
        Assert.Equal(HandSize.S, entry.AutoFingeringHandSize);
        Assert.Equal(6, entry.AutoFingeringDepth);
        Assert.Equal(2, entry.AutoFingeringNoteCount);

        IReadOnlyDictionary<int, byte>? loaded = await service.LoadSongFingeringsAsync(entryId);
        Assert.NotNull(loaded);
        Assert.Equal(2, loaded!.Count);
        Assert.Equal((byte)1, loaded[0]);
        Assert.Equal((byte)3, loaded[1]);

        // DataExport backup & restore preserves both library metadata and sidecar JSON.
        string backupZip = Path.Combine(_scratchRoot, "backup.zip");
        using (var fs = File.Create(backupZip))
        {
            int fileCount = DataExport.WriteBackup(fs, settingsStore.SettingsFilePath, libDir, histDir);
            Assert.True(fileCount >= 3);
        }

        string restoredRoot = Path.Combine(_scratchRoot, "restored");
        RestoreResult restore = DataExport.RestoreDataBackup(backupZip, restoredRoot);
        Assert.Equal(1, restore.SongsRestored);
        Assert.True(restore.SettingsRestored);

        var restoredLib = new LibraryService(Path.Combine(restoredRoot, "Library"));
        LibraryEntry? restoredEntry = restoredLib.GetById(entryId);
        Assert.NotNull(restoredEntry);
        Assert.True(restoredEntry!.HasAutoFingerings);
        Assert.Equal(HandSize.S, restoredEntry.AutoFingeringHandSize);
        Assert.Equal(6, restoredEntry.AutoFingeringDepth);
        Assert.Equal(2, restoredEntry.AutoFingeringNoteCount);

        IReadOnlyDictionary<int, byte>? restoredFingerings = restoredLib.LoadSongFingerings(entryId);
        Assert.NotNull(restoredFingerings);
        Assert.Equal((byte)1, restoredFingerings![0]);
        Assert.Equal((byte)3, restoredFingerings[1]);

        // Corrupt sidecar JSON quarantines cleanly and returns null.
        File.WriteAllText(sidecarPath, "{ not valid json");
        Assert.Null(service.LoadSongFingerings(entryId));
        Assert.NotEmpty(Directory.GetFiles(Path.GetDirectoryName(sidecarPath)!, "*.corrupt.*.bak"));

        // Re-save, then ClearSongFingerings deletes sidecar and resets metadata.
        Assert.True(service.SaveSongFingerings(entryId, new Dictionary<int, byte> { [0] = 2 }, HandSize.L, 0));
        Assert.True(File.Exists(sidecarPath));
        Assert.True(await service.ClearSongFingeringsAsync(entryId));
        Assert.False(File.Exists(sidecarPath));

        LibraryEntry? clearedEntry = service.GetById(entryId);
        Assert.NotNull(clearedEntry);
        Assert.False(clearedEntry!.HasAutoFingerings);
        Assert.Null(clearedEntry.AutoFingeringHandSize);
        Assert.Null(clearedEntry.AutoFingeringDepth);
        Assert.Null(clearedEntry.AutoFingeringNoteCount);

        // Re-save, then Remove(entryId) automatically deletes the sidecar file too.
        Assert.True(service.SaveSongFingerings(entryId, new Dictionary<int, byte> { [0] = 4 }, HandSize.M, 5));
        Assert.True(File.Exists(sidecarPath));
        Assert.True(service.Remove(entryId, deleteFile: true));
        Assert.False(File.Exists(sidecarPath));

        // Traversal entry IDs are rejected.
        Assert.Throws<ArgumentException>(() => service.GetSongFingeringsFilePath("../escape"));
        Assert.Null(service.LoadSongFingerings("../escape"));
        Assert.False(service.SaveSongFingerings("../escape", new Dictionary<int, byte> { [0] = 1 }, HandSize.M, 0));
    }

    private static string CreateSampleMidi(string fullPath)
    {
        var track = new TrackChunk(
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)80),
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 480 },
            new NoteOnEvent((SevenBitNumber)64, (SevenBitNumber)80),
            new NoteOffEvent((SevenBitNumber)64, (SevenBitNumber)0) { DeltaTime = 480 });
        var midi = new MidiFile(track)
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision(480)
        };
        midi.Write(fullPath, overwriteFile: true, format: MidiFileFormat.SingleTrack);
        return fullPath;
    }
}
