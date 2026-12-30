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
    /// Streams embedded resources directly into <see cref="LibraryService"/> without creating temporary files.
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
            (int count, bool succeeded) = ImportEmbeddedStreams(library);
            added = count;
            shouldMarkOffered = succeeded && added == ResourceNames.Count;
        }

        if (shouldMarkOffered)
        {
            settingsStore.Update(static s => s with { StarterSongsOffered = true });
        }

        return added;
    }

    /// <summary>
    /// Asynchronously adds the starter songs directly from embedded resource streams when the library is empty and
    /// they have not been offered before, avoiding temporary files and UI-thread blocking.
    /// </summary>
    public static async Task<int> AddOnFirstLaunchAsync(
        LibraryService library,
        SettingsStore settingsStore,
        bool? starterSongsAlreadyOffered = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(settingsStore);
        cancellationToken.ThrowIfCancellationRequested();

        bool alreadyOffered = starterSongsAlreadyOffered ?? (await settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false)).StarterSongsOffered;
        if (alreadyOffered)
        {
            return 0;
        }

        int added = 0;
        bool shouldMarkOffered;
        if ((await library.GetAllAsync(cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            shouldMarkOffered = true;
        }
        else
        {
            (int count, bool succeeded) = await ImportEmbeddedStreamsAsync(library, cancellationToken).ConfigureAwait(false);
            added = count;
            shouldMarkOffered = succeeded && added == ResourceNames.Count;
        }

        if (shouldMarkOffered)
        {
            _ = await settingsStore.UpdateAsync(static s => s with { StarterSongsOffered = true }, cancellationToken).ConfigureAwait(false);
        }

        return added;
    }

    private static (int Added, bool Succeeded) ImportEmbeddedStreams(LibraryService library)
    {
        var streams = new List<Stream>(ResourceNames.Count);
        var sources = new List<SongStreamSource>(ResourceNames.Count);
        try
        {
            OpenEmbeddedSources(streams, sources);
            return CountSuccesses(library.ImportStreams(sources));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn(LogCategory, "Could not add the starter songs.", ex);
            return (0, false);
        }
        finally
        {
            DisposeStreams(streams);
        }
    }

    private static async Task<(int Added, bool Succeeded)> ImportEmbeddedStreamsAsync(LibraryService library, CancellationToken cancellationToken)
    {
        var streams = new List<Stream>(ResourceNames.Count);
        var sources = new List<SongStreamSource>(ResourceNames.Count);
        try
        {
            OpenEmbeddedSources(streams, sources);
            IReadOnlyList<SongImportResult> results = await library.ImportStreamsAsync(sources, cancellationToken).ConfigureAwait(false);
            return CountSuccesses(results);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn(LogCategory, "Could not add the starter songs.", ex);
            return (0, false);
        }
        finally
        {
            DisposeStreams(streams);
        }
    }

    private static void OpenEmbeddedSources(List<Stream> streams, List<SongStreamSource> sources)
    {
        foreach (string name in ResourceNames)
        {
            Stream? source = typeof(StarterSongs).Assembly.GetManifestResourceStream(name);
            if (source is null)
            {
                continue;
            }
            streams.Add(source);
            // The file name becomes the song title ("01. Mary Had a Little Lamb").
            sources.Add(new SongStreamSource(name[ResourcePrefix.Length..], source));
        }
    }

    private static (int Added, bool Succeeded) CountSuccesses(IReadOnlyList<SongImportResult> results)
    {
        int added = 0;
        for (int i = 0; i < results.Count; i++)
        {
            if (results[i].IsSuccess)
            {
                added++;
            }
            else
            {
                AppLog.Warn(LogCategory, $"Starter song not added: {results[i].ErrorMessage}");
            }
        }
        return (added, true);
    }

    private static void DisposeStreams(List<Stream> streams)
    {
        for (int i = 0; i < streams.Count; i++)
        {
            streams[i].Dispose();
        }
    }
}
