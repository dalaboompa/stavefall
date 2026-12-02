using System.Diagnostics;
using HandsFree.Core.Storage;
using Xunit;

namespace HandsFree.Core.Tests;

public sealed class AtomicFileHelperTests : IDisposable
{
    private readonly string _scratchDir;

    public AtomicFileHelperTests()
    {
        _scratchDir = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_atomic",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchDir))
        {
            Directory.Delete(_scratchDir, recursive: true);
        }
    }

    [Fact]
    public void ReadAllTextSharedWithRetry_RecoversAfterTransientLock()
    {
        string filePath = Path.Combine(_scratchDir, "transient_read.json");
        const string expected = "{\"hello\":\"world\"}";
        File.WriteAllText(filePath, expected);

        var exclusiveLock = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Thread releaseThread = StartTimedLockRelease(exclusiveLock, delayMs: 60);

        string actual;
        try
        {
            actual = AtomicFileHelper.ReadAllTextSharedWithRetry(filePath);
        }
        finally
        {
            releaseThread.Join();
            exclusiveLock.Dispose();
        }

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ReadAllTextSharedWithRetry_MissingFile_ThrowsFileNotFoundImmediately()
    {
        string missingPath = Path.Combine(_scratchDir, "does_not_exist.json");
        var sw = Stopwatch.StartNew();

        Assert.Throws<FileNotFoundException>(() => AtomicFileHelper.ReadAllTextSharedWithRetry(missingPath));

        sw.Stop();
        Assert.True(
            sw.ElapsedMilliseconds < AtomicFileHelper.ReadRetryBudgetMs,
            $"Expected missing file to fail fast without retry sleep, elapsed={sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public void ReadAllTextSharedWithRetry_PersistentLock_ThrowsIoException()
    {
        string filePath = Path.Combine(_scratchDir, "persistent_read.json");
        File.WriteAllText(filePath, "{}");

        using var exclusiveLock = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Exception ex = Assert.ThrowsAny<Exception>(() => AtomicFileHelper.ReadAllTextSharedWithRetry(filePath));
        Assert.True(ex is IOException or UnauthorizedAccessException);
    }

    [Fact]
    public void WriteAllTextAtomic_RecoversAfterTransientLockAndLeavesNoTempFiles()
    {
        string filePath = Path.Combine(_scratchDir, "transient_write.json");
        File.WriteAllText(filePath, "{\"v\":1}");

        var exclusiveLock = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Thread releaseThread = StartTimedLockRelease(exclusiveLock, delayMs: 60);

        try
        {
            AtomicFileHelper.WriteAllTextAtomic(filePath, "{\"v\":2}");
        }
        finally
        {
            releaseThread.Join();
            exclusiveLock.Dispose();
        }

        Assert.Equal("{\"v\":2}", File.ReadAllText(filePath));
        Assert.Empty(Directory.GetFiles(_scratchDir, "*.tmp"));
    }

    [Fact]
    public void DeleteWithRetry_RecoversAfterTransientLock()
    {
        string filePath = Path.Combine(_scratchDir, "transient_delete.json");
        File.WriteAllText(filePath, "delete-me");

        var exclusiveLock = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Thread releaseThread = StartTimedLockRelease(exclusiveLock, delayMs: 60);

        try
        {
            AtomicFileHelper.DeleteWithRetry(filePath);
        }
        finally
        {
            releaseThread.Join();
            exclusiveLock.Dispose();
        }

        Assert.False(File.Exists(filePath));
    }

    [Fact]
    public void TryQuarantineCorruptFile_MovesFileAsideToCorruptBackup()
    {
        string filePath = Path.Combine(_scratchDir, "broken.json");
        File.WriteAllText(filePath, "{ not json");

        string? backupPath = AtomicFileHelper.TryQuarantineCorruptFile(filePath, new InvalidDataException("corrupt"));

        Assert.NotNull(backupPath);
        Assert.False(File.Exists(filePath));
        Assert.True(File.Exists(backupPath));
        Assert.Equal("{ not json", File.ReadAllText(backupPath));
        Assert.Single(Directory.GetFiles(_scratchDir, "broken.json.corrupt.*.bak"));
    }

    [Fact]
    public void TryDeleteFileBestEffort_WhenMissingOrLocked_DoesNotThrow()
    {
        string missingPath = Path.Combine(_scratchDir, "missing.tmp");
        AtomicFileHelper.TryDeleteFileBestEffort(missingPath);

        string lockedPath = Path.Combine(_scratchDir, "locked.tmp");
        File.WriteAllText(lockedPath, "held");
        using (var exclusiveLock = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            AtomicFileHelper.TryDeleteFileBestEffort(lockedPath);
        }

        Assert.True(File.Exists(lockedPath));
    }

    private static Thread StartTimedLockRelease(FileStream lockStream, int delayMs)
    {
        var releaseThread = new Thread(() =>
        {
            Thread.Sleep(delayMs);
            lockStream.Dispose();
        })
        {
            IsBackground = true,
            Name = "TransientLockReleaser"
        };
        releaseThread.Start();
        return releaseThread;
    }
}
