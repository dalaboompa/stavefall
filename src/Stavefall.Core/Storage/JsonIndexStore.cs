using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Win32.SafeHandles;
using Stavefall.Core.Diagnostics;

namespace Stavefall.Core.Storage;

internal readonly record struct FileStamp(bool Exists, long Length, long LastWriteUtcTicks);

internal static class JsonIndexStore
{
    internal static bool TryProbeStamp(string path, out FileStamp stamp)
    {
        try
        {
            stamp = AtomicFileHelper.RetryIo(() =>
            {
                using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return new FileStamp(true, RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(handle).Ticks);
            }, AtomicFileHelper.ReadRetryDelaysMs, $"Probing '{Path.GetFileName(path)}' failed");
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { stamp = new FileStamp(false, 0, 0); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { stamp = default; return false; }
    }

    internal static bool LoadList<T>(
        string path, JsonTypeInfo<List<T>> listTypeInfo, JsonTypeInfo<IReadOnlyList<T>> writeTypeInfo,
        Func<T?, bool> isValid, Func<T, T> normalize, string logCategory, out List<T> items, out FileStamp stamp)
    {
        string json;
        try
        {
            json = AtomicFileHelper.ReadAllTextSharedWithRetry(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { items = []; stamp = new FileStamp(false, 0, 0); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn(logCategory, $"{Path.GetFileName(path)} could not be read after retries; existing metadata left untouched.", ex);
            items = [];
            stamp = default;
            return false;
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            items = [];
            _ = TryProbeStamp(path, out stamp);
            return true;
        }

        List<T>? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(json, listTypeInfo);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { AtomicFileHelper.TryQuarantineCorruptFile(path, ex); items = []; stamp = new FileStamp(false, 0, 0); return true; }
        if (parsed is null)
        {
            AtomicFileHelper.TryQuarantineCorruptFile(path);
            items = [];
            stamp = new FileStamp(false, 0, 0);
            return true;
        }

        bool hasCorrupt = false;
        var valid = new List<T>(parsed.Count);
        foreach (T? item in parsed)
        {
            if (!isValid(item))
            {
                hasCorrupt = true;
                continue;
            }
            valid.Add(normalize(item));
        }

        if (hasCorrupt)
        {
            AtomicFileHelper.TryQuarantineCorruptFile(path);
            try
            {
                SaveList(path, valid, writeTypeInfo, out stamp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Warn(logCategory, $"Rewriting {Path.GetFileName(path)} after dropping corrupt entries failed.", ex); stamp = default; }
        }
        else
        {
            _ = TryProbeStamp(path, out stamp);
        }

        items = valid;
        return true;
    }

    internal static void SaveList<T>(string path, IReadOnlyList<T> items, JsonTypeInfo<IReadOnlyList<T>> writeTypeInfo, out FileStamp stamp)
    {
        AtomicFileHelper.WriteAllTextAtomic(path, JsonSerializer.Serialize(items, writeTypeInfo));
        _ = TryProbeStamp(path, out stamp);
    }
}
