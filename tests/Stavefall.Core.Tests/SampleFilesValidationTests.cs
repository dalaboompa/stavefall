using Stavefall.Core.Midi;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class SampleFilesValidationTests
{
    private static readonly string[] ExpectedSamples =
    [
        "c_major_scale.mid",
        "simple_two_hands.mid",
        "tempo_and_meter_changes.mid"
    ];

    [Fact]
    public void SamplesDirectory_ContainsOnlyExpectedSelfGeneratedMidiFiles()
    {
        string samplesDir = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples");
        Assert.True(Directory.Exists(samplesDir), $"Expected samples directory at '{samplesDir}'.");

        string[] actualFiles = Directory.GetFiles(samplesDir)
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Cast<string>()
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        string[] expectedSorted = ExpectedSamples
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.Equal(expectedSorted, actualFiles);
    }

    [Theory]
    [InlineData("c_major_scale.mid")]
    [InlineData("simple_two_hands.mid")]
    [InlineData("tempo_and_meter_changes.mid")]
    public void SampleMidiFile_ImportsCleanlyWithZeroWarningsAndZeroDrumNotes(string fileName)
    {
        string filePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", fileName);
        var importer = new MidiFileImporter();

        var result = importer.Import(filePath);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Null(result.WarningMessage);
        Assert.NotNull(result.Song);
        Assert.Equal(0, result.Song.ExcludedDrumNoteCount);
        Assert.True(result.Song.Notes.Count > 0);
    }
}

internal static class TestRepoPaths
{
    public static string GetRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "Stavefall.sln")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate Stavefall.sln from test base directory.");
    }
}
