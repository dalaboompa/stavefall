namespace Stavefall.Core.Storage;

internal static class StoragePathResolver
{
    internal const string DataDirEnvVar = "STAVEFALL_DATA_DIR";

    internal static string ResolveDefaultAppDataDirectory()
    {
        string? overrideDir = Environment.GetEnvironmentVariable(DataDirEnvVar);
        return !string.IsNullOrWhiteSpace(overrideDir)
            ? Path.GetFullPath(overrideDir.Trim())
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Stavefall");
    }
}
