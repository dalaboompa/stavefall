using Stavefall.Core.Diagnostics;

namespace Stavefall.Core.Storage;

internal static class StoragePathResolver
{
    internal const string DataDirEnvVar = "STAVEFALL_DATA_DIR";

    internal static string ResolveDefaultAppDataDirectory()
    {
        string? overrideDir = Environment.GetEnvironmentVariable(DataDirEnvVar);
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            try
            {
                return Path.GetFullPath(overrideDir.Trim());
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
            {
                AppLog.Warn(AtomicFileHelper.LogCategory, $"Ignoring invalid {DataDirEnvVar} override path; falling back to default LocalApplicationData folder.", ex);
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Stavefall");
    }
}
