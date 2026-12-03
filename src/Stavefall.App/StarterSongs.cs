using Stavefall.Core.Diagnostics;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;

namespace Stavefall.App;

/// <summary>
/// Eight graded public-domain pieces (arranged for Stavefall: right-hand melody, slow left hand) that are added to an
/// empty library on the first launch, so a new user can start practising before importing anything.
/// </summary>
internal static class StarterSongs
{
    internal const string ResourcePrefix = "Stavefall.StarterSongs.";
    private const string LogCategory = "Library";

    /// <summary>Gets the embedded starter song resource names, easiest first.</summary>
    public static IReadOnlyList<string> ResourceNames
    {
        get;
    } =
        typeof(StarterSongs).Assembly.GetManifestResourceNames().Where(static n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Adds the starter songs when the library is empty and they have not been offered before, then records that they
    /// were offered, so songs the user deletes do not come back. Returns the number of songs added.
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
        if (library.GetAll().Count == 0)
        {
            string folder = Directory.CreateTempSubdirectory("stavefall-starter-").FullName;
            try
            {
                var paths = new List<string>(ResourceNames.Count);
                foreach (string name in ResourceNames)
                {
                    // The file name becomes the song title ("1. Mary Had a Little Lamb").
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
        }

        settingsStore.Update(static s => s with { StarterSongsOffered = true });
        return added;
    }
}
