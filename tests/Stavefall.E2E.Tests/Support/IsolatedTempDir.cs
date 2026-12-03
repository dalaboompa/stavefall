namespace Stavefall.E2E.Tests.Support;

internal sealed class IsolatedTempDir : IDisposable
{
    public IsolatedTempDir(string? prefix = null)
    {
        string folderName = string.IsNullOrWhiteSpace(prefix)
            ? Guid.NewGuid().ToString("N")
            : $"{prefix}_{Guid.NewGuid():N}";

        RootPath = Path.Combine(AppContext.BaseDirectory, ".e2e-sandbox", folderName);
        Directory.CreateDirectory(RootPath);
    }

    public string RootPath
    {
        get;
    }

    public string GetPath(params string[] relativeSegments)
    {
        string[] allSegments = new string[relativeSegments.Length + 1];
        allSegments[0] = RootPath;
        Array.Copy(relativeSegments, 0, allSegments, 1, relativeSegments.Length);
        return Path.Combine(allSegments);
    }

    public string WriteBytes(string relativePath, byte[] bytes)
    {
        string fullPath = GetPath(relativePath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllBytes(fullPath, bytes);
        return fullPath;
    }

    public string WriteText(string relativePath, string content)
    {
        string fullPath = GetPath(relativePath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(fullPath, content);
        return fullPath;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(RootPath))
            {
                Directory.Delete(RootPath, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of test sandbox directory.
        }
    }
}
