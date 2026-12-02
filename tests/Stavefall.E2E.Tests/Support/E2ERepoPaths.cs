namespace Stavefall.E2E.Tests.Support;

internal static class E2ERepoPaths
{
    public const string DearlyBelovedFileName =
        "Composed by_ Yoko Shimonura_Arranged by_ Daniel Major - Dearly Beloved.mid";

    public const string AliciaFileName =
        "Lorien Testard_Alice Duport-Percier_arr. Caliko - Alicia.mid";

    public static string RepoRoot { get; } = FindRepoRoot();

    public static string SamplesDirectory => Path.Combine(RepoRoot, "samples");

    public static string GetSamplePath(string fileName)
        => Path.Combine(SamplesDirectory, fileName);

    /// <summary>
    /// Folder for optional third-party MIDI files used only for local verification. It is git-ignored because
    /// those files are not redistributable; tests that use them are skipped silently when they are absent.
    /// </summary>
    public static string LocalFixturesDirectory => Path.Combine(RepoRoot, "local-fixtures");

    public static string GetRepoRootFilePath(string fileName)
        => Path.Combine(RepoRoot, fileName);

    public static string GetLocalVerificationFilePath(string fileName)
        => Path.Combine(LocalFixturesDirectory, fileName);

    private static string FindRepoRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Stavefall.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate Stavefall.sln starting from '{AppContext.BaseDirectory}'.");
    }
}
