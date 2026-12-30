using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Win32.SafeHandles;
using Stavefall.Core.Diagnostics;

namespace Stavefall.Core.Storage;

/// <summary>Describes a corrupt-file recovery performed by a storage service so the UI can surface a recovery notice.</summary>
/// <param name="FileName">The file name that experienced corruption (for example, <c>library.json</c>).</param>
/// <param name="QuarantinedBackupPath">Full path to the quarantined backup file, or <see langword="null"/> if quarantine failed and the original file was left untouched.</param>
/// <param name="Reason">Short diagnostic description of the recovery event.</param>
/// <param name="RecoveredUtc">UTC timestamp when recovery occurred.</param>
public sealed record StorageRecoveryNotice(string FileName, string? QuarantinedBackupPath, string Reason, DateTime RecoveredUtc);

internal readonly record struct FileStamp(bool Exists, long Length, long LastWriteUtcTicks);

internal static class JsonIndexStore
{
    internal static bool TryProbeFastStat(string path, out FileStamp stamp)
    {
        try
        {
            var info = new FileInfo(path);
            stamp = info.Exists ? new FileStamp(true, info.Length, info.LastWriteTimeUtc.Ticks) : default;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            stamp = default;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stamp = default;
            return false;
        }
    }

    internal static bool TryProbeStamp(string path, out FileStamp stamp)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                stamp = new FileStamp(true, RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(handle).Ticks);
                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                stamp = default;
                return true;
            }
            catch (Exception ex) when (AtomicFileHelper.IsRetryableIoFailure(ex))
            {
                if (attempt >= AtomicFileHelper.ReadRetryDelaysMs.Length)
                {
                    AppLog.Warn(AtomicFileHelper.LogCategory, $"Probing '{Path.GetFileName(path)}' failed after {attempt + 1} attempts.", ex);
                    stamp = default;
                    return false;
                }
                Thread.Sleep(AtomicFileHelper.ReadRetryDelaysMs[attempt]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                stamp = default;
                return false;
            }
        }
    }

    internal static bool TryLoadCachedList<TItem, TState>(
        StoragePathCoordinator coordinator, string path, bool requireReadHandleProbe,
        JsonTypeInfo<List<TItem>> listTypeInfo, JsonTypeInfo<IReadOnlyList<TItem>> writeTypeInfo,
        Func<TItem?, bool> isValid, Func<TItem, TItem> normalize,
        Func<List<TItem>, FileStamp, TState> buildState, Func<TState, FileStamp> getStamp,
        string logCategory, string inaccessibleWarning, out TState state)
        where TState : class
    {
        if (!(requireReadHandleProbe ? TryProbeStamp(path, out FileStamp stamp) : TryProbeFastStat(path, out stamp)))
        {
            AppLog.Warn(logCategory, inaccessibleWarning);
            state = null!;
            return false;
        }
        if (coordinator.IndexCache is TState cached && getStamp(cached) == stamp)
        {
            state = cached;
            return true;
        }
        if (!stamp.Exists)
        {
            coordinator.IndexCache = state = buildState([], stamp);
            return true;
        }
        if (!LoadList(path, listTypeInfo, writeTypeInfo, isValid, normalize, logCategory, out List<TItem> items, out FileStamp loadedStamp, coordinator))
        {
            state = null!;
            return false;
        }
        state = buildState(items, loadedStamp);
        if (loadedStamp != default)
        {
            coordinator.IndexCache = state;
        }
        return true;
    }

    internal static bool LoadList<T>(
        string path, JsonTypeInfo<List<T>> listTypeInfo, JsonTypeInfo<IReadOnlyList<T>> writeTypeInfo,
        Func<T?, bool> isValid, Func<T, T> normalize, string logCategory, out List<T> items, out FileStamp stamp,
        StoragePathCoordinator? coordinator = null)
    {
        items = [];
        stamp = default;
        string json;
        try
        {
            json = AtomicFileHelper.ReadAllTextSharedWithRetry(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn(logCategory, $"{Path.GetFileName(path)} could not be read after retries; existing metadata left untouched.", ex);
            return false;
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            _ = TryProbeStamp(path, out stamp);
            return true;
        }

        List<T>? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(json, listTypeInfo);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            string? bakPath = AtomicFileHelper.TryQuarantineCorruptFile(path, ex);
            RecordRecovery(coordinator, path, bakPath, "Corrupt JSON index quarantined and reset.");
            if (bakPath is null)
            {
                AppLog.Error(logCategory, $"Quarantine of corrupt {Path.GetFileName(path)} failed; refusing destructive overwrite.");
                return false;
            }
            return true;
        }
        if (parsed is null)
        {
            string? bakPath = AtomicFileHelper.TryQuarantineCorruptFile(path);
            RecordRecovery(coordinator, path, bakPath, "Null JSON index quarantined and reset.");
            if (bakPath is null)
            {
                AppLog.Error(logCategory, $"Quarantine of null {Path.GetFileName(path)} failed; refusing destructive overwrite.");
                return false;
            }
            return true;
        }

        bool hasCorrupt = false;
        var valid = new List<T>(parsed.Count);
        foreach (T? item in parsed)
        {
            if (isValid(item))
            {
                valid.Add(normalize(item));
            }
            else
            {
                hasCorrupt = true;
            }
        }
        if (hasCorrupt)
        {
            string? bakPath = AtomicFileHelper.TryQuarantineCorruptFile(path);
            RecordRecovery(coordinator, path, bakPath, "Invalid entries quarantined and removed from storage index.");
            if (bakPath is null)
            {
                AppLog.Error(logCategory, $"Quarantine of partially corrupt {Path.GetFileName(path)} failed; refusing destructive rewrite.");
                return false;
            }
            try
            {
                SaveList(path, valid, writeTypeInfo, out stamp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn(logCategory, $"Rewriting {Path.GetFileName(path)} after dropping corrupt entries failed.", ex);
                stamp = default;
            }
        }
        else
        {
            _ = TryProbeStamp(path, out stamp);
        }

        items = valid;
        return true;
    }

    private static void RecordRecovery(StoragePathCoordinator? coordinator, string path, string? bakPath, string reason)
    {
        if (coordinator is not null)
        {
            coordinator.LastRecoveryNotice = new StorageRecoveryNotice(Path.GetFileName(path), bakPath, reason, DateTime.UtcNow);
        }
    }

    internal static void SaveList<T>(string path, IReadOnlyList<T> items, JsonTypeInfo<IReadOnlyList<T>> writeTypeInfo, out FileStamp stamp)
    {
        AtomicFileHelper.WriteAllTextAtomic(path, JsonSerializer.Serialize(items, writeTypeInfo));
        _ = TryProbeFastStat(path, out stamp);
    }
}
