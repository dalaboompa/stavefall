using Stavefall.Core.Diagnostics;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;

namespace Stavefall.App;

/// <summary>
/// Forty-eight graded public-domain pieces (12 Beginner, 12 Elementary, 12 Intermediate, 12 Advanced; arranged for
/// Stavefall with separated right-hand and left-hand parts) added to an empty library on first launch.
/// </summary>
internal static class StarterSongs
{
    internal const string ResourcePrefix = "Stavefall.StarterSongs.";
    private const string LogCategory = "Library";

    /// <summary>Gets the embedded starter song resource names, ordered from easiest to hardest.</summary>
    public static IReadOnlyList<string> ResourceNames
    {
        get;
    } =
        typeof(StarterSongs).Assembly.GetManifestResourceNames().Where(static n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Adds the starter songs when the library is empty and they have not been offered before, then records that they
    /// were offered when all starter pieces succeed (or the library already had songs) so failed launches can retry.
    /// Returns the number of songs added.
    /// </summary>
    public static int AddOnFirstLaunch(LibraryService library, SettingsStore settingsStore)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(settingsStore);
        if (settingsStore.Load().StarterSongsOffered)
        {
            return 0;
        }

        int added = 0;
        bool shouldMarkOffered;
        if (library.GetAll().Count > 0)
        {
            shouldMarkOffered = true;
        }
        else
        {
            bool succeeded = true;
            string folder = Directory.CreateTempSubdirectory("stavefall-starter-").FullName;
            try
            {
                var paths = new List<string>(ResourceNames.Count);
                foreach (string name in ResourceNames)
                {
                    // The file name becomes the song title ("01. Mary Had a Little Lamb").
                    string path = Path.Combine(folder, name[ResourcePrefix.Length..]);
                    using (Stream source = typeof(StarterSongs).Assembly.GetManifestResourceStream(name)!)
                    using (FileStream target = File.Create(path))
                    {
                        source.CopyTo(target);
                    }

                    paths.Add(path);
                }

                foreach (SongImportResult result in library.ImportFiles(paths))
                {
                    if (result.IsSuccess)
                    {
                        added++;
                    }
                    else
                    {
                        AppLog.Warn(LogCategory, $"Starter song not added: {result.ErrorMessage}");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                succeeded = false;
                AppLog.Warn(LogCategory, "Could not add the starter songs.", ex);
            }
            finally
            {
                try
                {
                    Directory.Delete(folder, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Warn(LogCategory, $"Could not remove '{folder}'.", ex); }
            }

            shouldMarkOffered = succeeded && added == ResourceNames.Count;
        }

        if (shouldMarkOffered)
        {
            settingsStore.Update(static s => s with { StarterSongsOffered = true });
        }

        return added;
    }
}
