using Stavefall.App;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests;

/// <summary>The 48 bundled graded starter songs: well-formed, separated hands, and added to an empty library once.</summary>
public sealed class StarterSongsTests : IDisposable
{
    private static readonly string[] ExpectedTitles =
    [
        // Beginner (01-12)
        "01. Mary Had a Little Lamb",
        "02. Hot Cross Buns",
        "03. Au Clair de la Lune",
        "04. Twinkle Twinkle Little Star",
        "05. Ode to Joy (Beethoven)",
        "06. Frère Jacques",
        "07. Lightly Row",
        "08. London Bridge Is Falling Down",
        "09. Go Tell Aunt Rhody",
        "10. Jingle Bells",
        "11. Brahms's Lullaby",
        "12. Scarborough Fair",

        // Elementary (13-24)
        "13. Minuet in G (Petzold)",
        "14. Minuet in G minor (Petzold)",
        "15. Musette in D (Bach)",
        "16. Greensleeves",
        "17. Arabesque (Burgmüller, Op. 100 No. 2)",
        "18. Innocence (Burgmüller, Op. 100 No. 5)",
        "19. Pastorale (Burgmüller, Op. 100 No. 3)",
        "20. Sonatina in C (Clementi, Op. 36 No. 1)",
        "21. Melody (Schumann, Op. 68 No. 1)",
        "22. The Wild Rider (Schumann, Op. 68 No. 8)",
        "23. Ecossaise in G (Beethoven)",
        "24. March in D (C.P.E. Bach)",

        // Intermediate (25-36)
        "25. Prelude in C (Bach, BWV 846)",
        "26. Für Elise (Beethoven)",
        "27. Sonata in C (Mozart, K. 545)",
        "28. The Happy Farmer (Schumann, Op. 68 No. 10)",
        "29. Prelude in E minor (Chopin, Op. 28 No. 4)",
        "30. Prelude in A major (Chopin, Op. 28 No. 7)",
        "31. Invention No. 1 in C (Bach, BWV 772)",
        "32. Invention No. 4 in D minor (Bach, BWV 775)",
        "33. Arietta (Grieg, Op. 12 No. 1)",
        "34. To a Wild Rose (MacDowell, Op. 51 No. 1)",
        "35. Morning Prayer (Tchaikovsky, Op. 39 No. 1)",
        "36. Gymnopédie No. 1 (Satie)",

        // Advanced (37-48)
        "37. Moonlight Sonata (Beethoven, Op. 27 No. 2, I)",
        "38. Pathétique Sonata (Beethoven, Op. 13, II)",
        "39. Nocturne in Eb (Chopin, Op. 9 No. 2)",
        "40. Waltz in C# minor (Chopin, Op. 64 No. 2)",
        "41. Prelude in C minor (Bach, BWV 847)",
        "42. Solfeggietto (C.P.E. Bach, H. 220)",
        "43. Turkish March (Mozart, K. 331, III)",
        "44. Arabesque No. 1 (Debussy)",
        "45. Clair de Lune (Debussy)",
        "46. Prelude in C# minor (Rachmaninoff, Op. 3 No. 2)",
        "47. Consolation No. 3 (Liszt)",
        "48. Fantaisie-Impromptu (Chopin, Op. 66)"
    ];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "stavefall-starter-tests-" + Guid.NewGuid().ToString("N"));

    public StarterSongsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void FirstLaunch_AddsFortyEightGradedSongs_AcrossFourTiersWithValidMidiAndNotation()
    {
        Assert.Equal(48, StarterSongs.ResourceNames.Count);

        var library = new LibraryService(Path.Combine(_root, "Library"));
        var settings = new SettingsStore(_root);

        Assert.Equal(48, StarterSongs.AddOnFirstLaunch(library, settings));
        Assert.True(settings.Load().StarterSongsOffered);

        IReadOnlyList<LibraryEntry> entries = library.GetAll();
        Assert.Equal(48, entries.Count);
        Assert.Equal(ExpectedTitles, entries.Select(static e => e.Title).ToArray());

        // Verify 12 pieces per tier (Beginner 01-12, Elementary 13-24, Intermediate 25-36, Advanced 37-48).
        Assert.Equal(12, entries.Take(12).Count());
        Assert.Equal(12, entries.Skip(12).Take(12).Count());
        Assert.Equal(12, entries.Skip(24).Take(12).Count());
        Assert.Equal(12, entries.Skip(36).Take(12).Count());

        var importer = new MidiFileImporter();
        var distinctKeys = new HashSet<(sbyte Fifths, bool IsMinor)>();
        foreach (LibraryEntry entry in entries)
        {
            SongImportResult result = importer.Import(library.GetSongFilePath(entry));
            Assert.True(result.IsSuccess, $"{entry.Title}: {result.ErrorMessage}");
            SongModel song = result.Song!;

            SongTrack right = Assert.Single(song.Tracks, static t => t.Name == "Right Hand");
            SongTrack left = Assert.Single(song.Tracks, static t => t.Name == "Left Hand");
            Assert.Equal(HandAssignment.Right, right.DefaultHand);
            Assert.Equal(HandAssignment.Left, left.DefaultHand);
            Assert.True(right.MinPitch > left.MaxPitch, $"{entry.Title}: the hands overlap ({left.MaxPitch} >= {right.MinPitch}).");
            Assert.NotEmpty(song.Notes);
            Assert.All(song.Notes, n => Assert.InRange(n.NoteNumber, 21, 108));
            Assert.InRange(song.Bars.Count, 8, 24);
            Assert.InRange(song.DurationMs, 10_000.0, 90_000.0);
            distinctKeys.Add((song.KeySignatures[0].Fifths, song.KeySignatures[0].IsMinor));

            QuantizedScore score = SheetMusicQuantizer.Quantize(song, HandSplitter.Split(song).NoteHands, QuantizationGrid.Sixteenth);
            Assert.NotEmpty(score.Measures);
        }

        Assert.Contains(distinctKeys, static k => k.IsMinor);
        Assert.Contains(distinctKeys, static k => !k.IsMinor);
        Assert.True(distinctKeys.Count >= 10, $"Expected broad key-signature coverage, found {distinctKeys.Count}.");
    }

    [Fact]
    public void StarterSongs_AreOfferedOnce_AndNeverAddedToAnExistingLibrary()
    {
        var library = new LibraryService(Path.Combine(_root, "Library"));
        var settings = new SettingsStore(_root);
        library.ImportFile(Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid"));

        Assert.Equal(0, StarterSongs.AddOnFirstLaunch(library, settings));
        Assert.True(settings.Load().StarterSongsOffered);
        Assert.Single(library.GetAll());

        Assert.True(library.Remove(library.GetAll()[0].Id));
        Assert.Equal(0, StarterSongs.AddOnFirstLaunch(library, settings));
        Assert.Empty(library.GetAll());
    }
}
