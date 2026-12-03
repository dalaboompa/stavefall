using Stavefall.App;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests;

/// <summary>The bundled starter songs: well-formed, two clean hands, and added to an empty library exactly once.</summary>
public sealed class StarterSongsTests : IDisposable
{
    private static readonly string[] ExpectedTitles =
    [
        "1. Mary Had a Little Lamb", "2. Twinkle Twinkle Little Star", "3. Ode to Joy (Beethoven)", "4. Jingle Bells",
        "5. Minuet in G (Petzold)", "6. Greensleeves", "7. Prelude in C (Bach, simplified)", "8. Für Elise (Beethoven, opening)",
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
    public void FirstLaunch_AddsEightGradedSongs_WithRightHandMelodyOverASlowerLeftHand()
    {
        var library = new LibraryService(Path.Combine(_root, "Library"));
        var settings = new SettingsStore(_root);

        Assert.Equal(8, StarterSongs.AddOnFirstLaunch(library, settings));
        Assert.True(settings.Load().StarterSongsOffered);

        IReadOnlyList<LibraryEntry> entries = library.GetAll();
        Assert.Equal(ExpectedTitles, entries.Select(static e => e.Title).ToArray());

        var importer = new MidiFileImporter();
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
            Assert.True(left.NoteCount < right.NoteCount, $"{entry.Title}: the left hand should be the simpler part.");
            Assert.All(song.Notes, n => Assert.InRange(n.NoteNumber, 21, 108));
            Assert.InRange(song.Bars.Count, 8, 17);
            Assert.InRange(song.DurationMs, 10_000.0, 60_000.0);

            QuantizedScore score = SheetMusicQuantizer.Quantize(song, HandSplitter.Split(song).NoteHands, QuantizationGrid.Sixteenth);
            Assert.NotEmpty(score.Measures);
        }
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
