using System.Buffers;
using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;

namespace Stavefall.Core.Storage;

/// <summary>Describes an in-memory or embedded song stream imported directly into <see cref="LibraryService"/> without creating temporary files.</summary>
/// <param name="FileName">Logical file name (including a supported extension such as <c>.mid</c> or <c>.musicxml</c>).</param>
/// <param name="Content">Readable stream containing the song payload.</param>
public readonly record struct SongStreamSource(string FileName, Stream Content);

/// <summary>Manages local song library storage, copying validated MIDI and MusicXML files and persisting metadata in <c>library.json</c>.</summary>
public sealed class LibraryService
{
    private const string IndexFileName = "library.json", FingeringsDirectoryName = "Fingerings", LogCategory = "Library";
    private const int CompactSidecarVersion = 2, MaxDenseSidecarLength = 262_144, MaxSanitizedBaseLength = 80, MaxSafeFileNameLength = 200;
    private static readonly string[] WindowsReservedDeviceNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    ];
    private readonly string _libraryDirectory, _indexFilePath;
    private readonly MidiFileImporter _importer;
    private readonly MusicXmlImporter _musicXmlImporter;
    private readonly StoragePathCoordinator _coordinator;

    /// <summary>Initializes a new instance of <see cref="LibraryService"/>.</summary>
    public LibraryService(string? libraryDirectory = null, MidiFileImporter? importer = null)
        : this(libraryDirectory, importer, null)
    {
    }

    /// <summary>Initializes a new instance of <see cref="LibraryService"/> with explicit MIDI and MusicXML importers.</summary>
    public LibraryService(string? libraryDirectory, MidiFileImporter? importer, MusicXmlImporter? musicXmlImporter)
    {
        _libraryDirectory = string.IsNullOrWhiteSpace(libraryDirectory) ? Path.Combine(StoragePathResolver.ResolveDefaultAppDataDirectory(), "Library") : Path.GetFullPath(libraryDirectory);
        _importer = importer ?? new MidiFileImporter();
        _musicXmlImporter = musicXmlImporter ?? new MusicXmlImporter();
        _indexFilePath = Path.Combine(_libraryDirectory, IndexFileName);
        _coordinator = StoragePathCoordinator.ForPath(_indexFilePath);
    }

    /// <summary>Gets the directory where copied MIDI files and <c>library.json</c> are stored.</summary>
    public string LibraryDirectory => _libraryDirectory;
    /// <summary>Gets the most recent corrupt-file recovery notice recorded for <c>library.json</c>, if any.</summary>
    public StorageRecoveryNotice? LastRecoveryNotice => _coordinator.LastRecoveryNotice;
    /// <summary>Clears <see cref="LastRecoveryNotice"/> after the UI has acknowledged it.</summary>
    public void ClearRecoveryNotice() => _coordinator.LastRecoveryNotice = null;
    /// <summary>Returns all entries currently persisted in <c>library.json</c>.</summary>
    public IReadOnlyList<LibraryEntry> GetAll() => _coordinator.ExecuteSync(this, static s => s.GetAllCore());
    /// <summary>Asynchronously returns all entries currently persisted in <c>library.json</c>.</summary>
    public Task<IReadOnlyList<LibraryEntry>> GetAllAsync(CancellationToken cancellationToken = default) => _coordinator.EnqueueAsync(GetAllCore, cancellationToken);
    /// <summary>Finds a library entry by its unique identifier.</summary>
    public LibraryEntry? GetById(string entryId) => string.IsNullOrWhiteSpace(entryId) ? null : _coordinator.ExecuteSync((this, entryId), static x => x.Item1.GetByIdCore(x.entryId));
    /// <summary>Asynchronously finds a library entry by its unique identifier.</summary>
    public Task<LibraryEntry?> GetByIdAsync(string entryId, CancellationToken cancellationToken = default) => string.IsNullOrWhiteSpace(entryId) ? Task.FromResult<LibraryEntry?>(null) : _coordinator.EnqueueAsync(() => GetByIdCore(entryId), cancellationToken);
    /// <summary>Blocks until all previously queued background library index operations complete.</summary>
    public void Flush() => _coordinator.Flush();
    /// <summary>Blocks until all previously queued background library index operations complete or <paramref name="timeout"/> elapses.</summary>
    public bool Flush(TimeSpan timeout) => _coordinator.Flush(timeout);
    /// <summary>Asynchronously waits until all previously queued background library index operations complete.</summary>
    public Task FlushAsync(CancellationToken cancellationToken = default) => _coordinator.FlushAsync(cancellationToken);

    /// <summary>Resolves the full file path of a stored song file inside <see cref="LibraryDirectory"/>.</summary>
    public string GetSongFilePath(LibraryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string safe = !string.IsNullOrWhiteSpace(entry.FileName) ? Path.GetFileName(entry.FileName) : throw new ArgumentException("Library entry file name cannot be empty.", nameof(entry));
        return IsSafeLibraryFileName(safe) ? Path.Combine(_libraryDirectory, safe) : throw new ArgumentException("Library entry file name is invalid.", nameof(entry));
    }

    /// <summary>Resolves the full path to the per-song fingering sidecar JSON file for <paramref name="entryId"/>.</summary>
    public string GetSongFingeringsFilePath(string entryId)
        => TryGetSongFingeringsFilePath(entryId, out string? path) ? path : throw new ArgumentException("Library entry identifier is invalid.", nameof(entryId));

    /// <summary>Returns <see langword="true"/> when <paramref name="extension"/> is an allowlisted MIDI or MusicXML extension.</summary>
    public static bool IsSupportedSongExtension(string? extension)
        => !string.IsNullOrEmpty(extension)
            && (extension.Equals(".mid", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".midi", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".musicxml", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".xml", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".mxl", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Validates that <paramref name="fileName"/> is a bare, safe library song file name with an allowlisted extension
    /// (rejecting path separators, drive/ADS colons, traversal segments, <c>library.json</c>, and Windows reserved device names).
    /// </summary>
    public static bool IsSafeLibraryFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > MaxSafeFileNameLength)
        {
            return false;
        }
        if (char.IsWhiteSpace(fileName[0]) || char.IsWhiteSpace(fileName[^1]) || fileName[^1] == '.')
        {
            return false;
        }
        if (fileName is "." or ".."
            || fileName.Contains('/', StringComparison.Ordinal)
            || fileName.Contains('\\', StringComparison.Ordinal)
            || fileName.Contains(':', StringComparison.Ordinal)
            || fileName.Contains('\0', StringComparison.Ordinal)
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || string.Equals(fileName, IndexFileName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!IsSupportedSongExtension(Path.GetExtension(fileName))
            || string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(fileName)))
        {
            return false;
        }
        return !IsWindowsReservedDeviceName(fileName);
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="filePath"/> has a MusicXML file extension (<c>.musicxml</c>, <c>.mxl</c>, or <c>.xml</c>).</summary>
    public static bool IsMusicXmlFile(string? filePath)
        => Path.GetExtension(filePath ?? string.Empty) is { } ext
            && (ext.Equals(".musicxml", StringComparison.OrdinalIgnoreCase) || ext.Equals(".mxl", StringComparison.OrdinalIgnoreCase) || ext.Equals(".xml", StringComparison.OrdinalIgnoreCase));

    /// <summary>Parses a song file using <see cref="MusicXmlImporter"/> for MusicXML files or <see cref="MidiFileImporter"/> for MIDI files.</summary>
    public SongImportResult ParseSongFile(string sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            return SongImportResult.Failure("Song file path cannot be empty.");
        }
        string ext = Path.GetExtension(sourceFilePath);
        if (!IsSupportedSongExtension(ext))
        {
            return SongImportResult.Failure($"Unsupported file format '{(string.IsNullOrEmpty(ext) ? "(none)" : ext)}'. Supported formats: MIDI (.mid, .midi) and MusicXML (.musicxml, .xml, .mxl).");
        }
        return IsMusicXmlFile(sourceFilePath) ? _musicXmlImporter.ImportFile(sourceFilePath) : _importer.Import(sourceFilePath);
    }

    /// <summary>Invalidates any cached index state so the next read re-loads from disk.</summary>
    public void InvalidateCache() => _coordinator.IndexCache = _coordinator.LastKnownGood = null;

    /// <summary>Validates and imports a MIDI or MusicXML file into the library.</summary>
    public SongImportResult ImportFile(string sourceFilePath)
    {
        SongImportResult parsed = ParseSongFile(sourceFilePath);
        return parsed.IsSuccess && parsed.Song is not null ? _coordinator.ExecuteSync(() => CommitBatchCore([sourceFilePath], [parsed])[0]) : parsed;
    }

    /// <summary>Validates and imports a batch of MIDI or MusicXML files sequentially into the library with a single index write.</summary>
    public IReadOnlyList<SongImportResult> ImportFiles(IReadOnlyList<string> sourceFilePaths)
    {
        ArgumentNullException.ThrowIfNull(sourceFilePaths);
        return sourceFilePaths.Count == 0 ? [] : _coordinator.ExecuteSync(() => CommitBatchCore(sourceFilePaths, ParseBatchSequential(sourceFilePaths, CancellationToken.None)));
    }

    /// <summary>Asynchronously validates and imports a batch of MIDI or MusicXML files sequentially into the library.</summary>
    public async Task<IReadOnlyList<SongImportResult>> ImportFilesAsync(IReadOnlyList<string> sourceFilePaths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceFilePaths);
        if (sourceFilePaths.Count == 0)
        {
            return [];
        }
        cancellationToken.ThrowIfCancellationRequested();
        SongImportResult[] parsed = await Task.Run(() => ParseBatchSequential(sourceFilePaths, cancellationToken), cancellationToken).ConfigureAwait(false);
        return await _coordinator.EnqueueAsync(() => CommitBatchCore(sourceFilePaths, parsed), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Validates and imports a batch of song streams directly into the library with a single index write and no temporary files.</summary>
    public IReadOnlyList<SongImportResult> ImportStreams(IReadOnlyList<SongStreamSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count == 0)
        {
            return [];
        }
        (byte[]? Bytes, string FileName, SongImportResult Parsed)[] prepared = PrepareStreamBatch(sources, CancellationToken.None);
        return _coordinator.ExecuteSync(() => CommitStreamBatchCore(prepared));
    }

    /// <summary>Asynchronously validates and imports a batch of song streams directly into the library with a single index write and no temporary files.</summary>
    public async Task<IReadOnlyList<SongImportResult>> ImportStreamsAsync(IReadOnlyList<SongStreamSource> sources, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count == 0)
        {
            return [];
        }
        cancellationToken.ThrowIfCancellationRequested();
        (byte[]? Bytes, string FileName, SongImportResult Parsed)[] prepared = await Task.Run(() => PrepareStreamBatch(sources, cancellationToken), cancellationToken).ConfigureAwait(false);
        return await _coordinator.EnqueueAsync(() => CommitStreamBatchCore(prepared), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes an entry from the library index and optionally deletes its copied MIDI file.</summary>
    public bool Remove(string entryId, bool deleteFile = true)
    {
        if (string.IsNullOrWhiteSpace(entryId) || _coordinator.ExecuteSync((this, entryId), static x => x.Item1.RemoveCore(x.entryId)) is not { } removed)
        {
            return false;
        }
        if (deleteFile)
        {
            AtomicFileHelper.TryDeleteFileBestEffort(GetSongFilePath(removed));
        }
        if (TryGetSongFingeringsFilePath(removed.Id, out string? sidecarPath))
        {
            AtomicFileHelper.TryDeleteFileBestEffort(sidecarPath);
        }
        return true;
    }

    /// <summary>Updates practice statistics for a song entry.</summary>
    public bool UpdatePracticeStats(string entryId, DateTime practicedUtc, double scorePercent)
        => !string.IsNullOrWhiteSpace(entryId) && double.IsFinite(scorePercent) && _coordinator.ExecuteSync(() => UpdatePracticeStatsCore(entryId, practicedUtc, scorePercent));

    /// <summary>Asynchronously updates practice statistics for a song entry.</summary>
    public Task<bool> UpdatePracticeStatsAsync(string entryId, DateTime practicedUtc, double scorePercent, CancellationToken cancellationToken = default)
        => !string.IsNullOrWhiteSpace(entryId) && double.IsFinite(scorePercent) ? _coordinator.EnqueueAsync(() => UpdatePracticeStatsCore(entryId, practicedUtc, scorePercent), cancellationToken) : Task.FromResult(false);

    /// <summary>Queues a non-blocking practice statistics update onto the single-writer library channel.</summary>
    public void EnqueueUpdatePracticeStats(string entryId, DateTime practicedUtc, double scorePercent)
    {
        if (!string.IsNullOrWhiteSpace(entryId) && double.IsFinite(scorePercent))
        {
            _coordinator.EnqueueFireAndForget(() => _ = UpdatePracticeStatsCore(entryId, practicedUtc, scorePercent));
        }
    }

    /// <summary>Persists user-configured hand assignment overrides and pitch split point for a song.</summary>
    public bool UpdateHandPreferences(string entryId, IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides, int? splitPoint)
        => !string.IsNullOrWhiteSpace(entryId) && _coordinator.ExecuteSync(() => UpdateHandPreferencesCore(entryId, trackHandOverrides, splitPoint));

    /// <summary>Asynchronously persists user-configured hand assignment overrides and pitch split point for a song.</summary>
    public Task<bool> UpdateHandPreferencesAsync(string entryId, IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides, int? splitPoint, CancellationToken cancellationToken = default)
        => !string.IsNullOrWhiteSpace(entryId) ? _coordinator.EnqueueAsync(() => UpdateHandPreferencesCore(entryId, trackHandOverrides, splitPoint), cancellationToken) : Task.FromResult(false);

    /// <summary>Loads persisted auto-generated per-note fingerings for <paramref name="entryId"/>, or <see langword="null"/> if none exist.</summary>
    public IReadOnlyDictionary<int, byte>? LoadSongFingerings(string entryId)
        => TryGetSongFingeringsFilePath(entryId, out _) ? _coordinator.ExecuteSync((this, entryId), static x => x.Item1.LoadSongFingeringsCore(x.entryId)) : null;

    /// <summary>Asynchronously loads persisted auto-generated per-note fingerings for <paramref name="entryId"/>.</summary>
    public Task<IReadOnlyDictionary<int, byte>?> LoadSongFingeringsAsync(string entryId, CancellationToken cancellationToken = default)
        => TryGetSongFingeringsFilePath(entryId, out _) ? _coordinator.EnqueueAsync<IReadOnlyDictionary<int, byte>?>(() => LoadSongFingeringsCore(entryId), cancellationToken) : Task.FromResult<IReadOnlyDictionary<int, byte>?>(null);

    /// <summary>Atomically persists per-note fingerings for <paramref name="entryId"/> in a sidecar JSON file and updates summary metadata in <c>library.json</c>.</summary>
    public bool SaveSongFingerings(string entryId, IReadOnlyDictionary<int, byte> fingerings, HandSize handSize, int depth, AutoFingeringHandScope? handScope = null)
    {
        ArgumentNullException.ThrowIfNull(fingerings);
        return TryGetSongFingeringsFilePath(entryId, out _) && _coordinator.ExecuteSync(() => SaveSongFingeringsCore(entryId, fingerings, handSize, depth, handScope));
    }

    /// <summary>Asynchronously persists per-note fingerings for <paramref name="entryId"/> in a sidecar JSON file and updates summary metadata in <c>library.json</c>.</summary>
    public Task<bool> SaveSongFingeringsAsync(string entryId, IReadOnlyDictionary<int, byte> fingerings, HandSize handSize, int depth, CancellationToken cancellationToken = default)
        => SaveSongFingeringsAsync(entryId, fingerings, handSize, depth, handScope: null, cancellationToken);

    /// <summary>Asynchronously persists per-note fingerings and hand-scope metadata for <paramref name="entryId"/> in a sidecar JSON file and updates summary metadata in <c>library.json</c>.</summary>
    public Task<bool> SaveSongFingeringsAsync(string entryId, IReadOnlyDictionary<int, byte> fingerings, HandSize handSize, int depth, AutoFingeringHandScope? handScope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fingerings);
        return TryGetSongFingeringsFilePath(entryId, out _) ? _coordinator.EnqueueAsync(() => SaveSongFingeringsCore(entryId, fingerings, handSize, depth, handScope), cancellationToken) : Task.FromResult(false);
    }

    /// <summary>Removes persisted auto-generated fingerings for <paramref name="entryId"/> and clears summary metadata in <c>library.json</c>.</summary>
    public bool ClearSongFingerings(string entryId)
        => TryGetSongFingeringsFilePath(entryId, out _) && _coordinator.ExecuteSync((this, entryId), static x => x.Item1.ClearSongFingeringsCore(x.entryId));

    /// <summary>Asynchronously removes persisted auto-generated fingerings for <paramref name="entryId"/> and clears summary metadata in <c>library.json</c>.</summary>
    public Task<bool> ClearSongFingeringsAsync(string entryId, CancellationToken cancellationToken = default)
        => TryGetSongFingeringsFilePath(entryId, out _) ? _coordinator.EnqueueAsync(() => ClearSongFingeringsCore(entryId), cancellationToken) : Task.FromResult(false);

    private SongImportResult[] ParseBatchSequential(IReadOnlyList<string> sourcePaths, CancellationToken ct)
    {
        var results = new SongImportResult[sourcePaths.Count];
        for (int i = 0; i < sourcePaths.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            results[i] = ParseSongFile(sourcePaths[i]);
        }
        return results;
    }

    private SongImportResult[] CommitBatchCore(IReadOnlyList<string> sourceFilePaths, SongImportResult[] parsedResults)
    {
        var finalResults = new SongImportResult[sourceFilePaths.Count];
        bool anySuccess = false;
        for (int i = 0; i < parsedResults.Length; i++)
        {
            if (parsedResults[i].IsSuccess && parsedResults[i].Song is not null)
            {
                anySuccess = true;
            }
            else
            {
                finalResults[i] = parsedResults[i];
            }
        }
        if (!anySuccess)
        {
            return finalResults;
        }
        if (!TryLoadIndex(out LibraryIndexState state))
        {
            for (int i = 0; i < finalResults.Length; i++)
            {
                finalResults[i] ??= SongImportResult.Failure("The library index file is currently locked by another process. Please try again.");
            }
            return finalResults;
        }

        Directory.CreateDirectory(_libraryDirectory);
        var working = new List<LibraryEntry>(state.Entries);
        var copied = new List<(int Index, string DestPath)>(sourceFilePaths.Count);
        DateTime importedUtc = DateTime.UtcNow;

        for (int i = 0; i < sourceFilePaths.Count; i++)
        {
            SongImportResult parsed = parsedResults[i];
            if (!parsed.IsSuccess || parsed.Song is not { } song)
            {
                continue;
            }
            int playableTracks = song.Tracks.Count(static t => t.NoteCount > 0);
            string entryId = Guid.NewGuid().ToString("N");
            (string safeBase, string ext) = PrepareUniqueFileNameParts(sourceFilePaths[i]);
            string destName, destPath;
            try
            {
                destName = AtomicFileHelper.CopyFileToUniqueAtomic(sourceFilePaths[i], _libraryDirectory, attempt => FormatUniqueCandidate(safeBase, ext, attempt));
                destPath = Path.Combine(_libraryDirectory, destName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                finalResults[i] = SongImportResult.Failure($"Could not copy the song file into the library: {ex.Message}");
                continue;
            }
            copied.Add((i, destPath));
            working.Add(new LibraryEntry(entryId, song.Title, destName, song.DurationMs, playableTracks > 0 ? playableTracks : song.Tracks.Count, song.Notes.Count, importedUtc));
            finalResults[i] = SongImportResult.Success(song with
            {
                Id = entryId,
                FilePath = destPath
            }, parsed.WarningMessage);
        }

        if (copied.Count > 0 && !TrySaveAndCache(working, "Could not update library.json after copying imported song file(s).", out Exception? saveEx))
        {
            for (int i = 0; i < copied.Count; i++)
            {
                AtomicFileHelper.TryDeleteFileBestEffort(copied[i].DestPath);
                finalResults[copied[i].Index] = SongImportResult.Failure($"Could not update the library index: {saveEx!.Message}");
            }
        }
        return finalResults;
    }

    private (byte[]? Bytes, string FileName, SongImportResult Parsed)[] PrepareStreamBatch(IReadOnlyList<SongStreamSource> sources, CancellationToken ct)
    {
        var prepared = new (byte[]? Bytes, string FileName, SongImportResult Parsed)[sources.Count];
        for (int i = 0; i < sources.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            SongStreamSource src = sources[i];
            string fileName = src.FileName ?? string.Empty;
            string ext = Path.GetExtension(fileName);
            if (!IsSupportedSongExtension(ext))
            {
                prepared[i] = (null, fileName, SongImportResult.Failure($"Unsupported file format '{(string.IsNullOrEmpty(ext) ? "(none)" : ext)}'. Supported formats: MIDI (.mid, .midi) and MusicXML (.musicxml, .xml, .mxl)."));
                continue;
            }
            if (src.Content is null || !src.Content.CanRead)
            {
                prepared[i] = (null, fileName, SongImportResult.Failure("Song stream is null or unreadable."));
                continue;
            }
            long maxBytes = IsMusicXmlFile(fileName) ? _musicXmlImporter.Limits.MaxFileSizeBytes : _importer.Limits.MaxFileSizeBytes;
            byte[]? rented = null;
            try
            {
                if (!SongTimelineBuilder.TryReadBoundedPooled(src.Content, maxBytes, out rented, out int len, out long observed))
                {
                    prepared[i] = (null, fileName, SongImportResult.Failure(observed == 0 ? "The song stream is empty (0 bytes)." : $"Song stream exceeds the maximum allowed size ({maxBytes:N0} bytes)."));
                    continue;
                }
                byte[] payload = rented!.AsSpan(0, len).ToArray();
                using var ms = new MemoryStream(payload, writable: false);
                SongImportResult parsed = IsMusicXmlFile(fileName)
                    ? _musicXmlImporter.ImportStream(ms, fileName)
                    : _importer.Import(ms, Path.GetFileNameWithoutExtension(fileName), fileName);
                prepared[i] = (parsed.IsSuccess && parsed.Song is not null ? payload : null, fileName, parsed);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                prepared[i] = (null, fileName, SongImportResult.Failure($"Could not read song stream: {ex.Message}"));
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
        return prepared;
    }

    private SongImportResult[] CommitStreamBatchCore((byte[]? Bytes, string FileName, SongImportResult Parsed)[] prepared)
    {
        var finalResults = new SongImportResult[prepared.Length];
        bool anySuccess = false;
        for (int i = 0; i < prepared.Length; i++)
        {
            if (prepared[i].Parsed.IsSuccess && prepared[i].Parsed.Song is not null && prepared[i].Bytes is not null)
            {
                anySuccess = true;
            }
            else
            {
                finalResults[i] = prepared[i].Parsed;
            }
        }
        if (!anySuccess)
        {
            return finalResults;
        }
        if (!TryLoadIndex(out LibraryIndexState state))
        {
            for (int i = 0; i < finalResults.Length; i++)
            {
                finalResults[i] ??= SongImportResult.Failure("The library index file is currently locked by another process. Please try again.");
            }
            return finalResults;
        }

        Directory.CreateDirectory(_libraryDirectory);
        var working = new List<LibraryEntry>(state.Entries);
        var written = new List<(int Index, string DestPath)>(prepared.Length);
        DateTime importedUtc = DateTime.UtcNow;

        for (int i = 0; i < prepared.Length; i++)
        {
            SongImportResult parsed = prepared[i].Parsed;
            byte[]? payload = prepared[i].Bytes;
            if (!parsed.IsSuccess || parsed.Song is not { } song || payload is null)
            {
                continue;
            }
            int playableTracks = song.Tracks.Count(static t => t.NoteCount > 0);
            string entryId = Guid.NewGuid().ToString("N");
            (string safeBase, string ext) = PrepareUniqueFileNameParts(prepared[i].FileName);
            string destName, destPath;
            try
            {
                using var ms = new MemoryStream(payload, writable: false);
                destName = AtomicFileHelper.WriteStreamToUniqueAtomic(ms, _libraryDirectory, attempt => FormatUniqueCandidate(safeBase, ext, attempt));
                destPath = Path.Combine(_libraryDirectory, destName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                finalResults[i] = SongImportResult.Failure($"Could not write the song file into the library: {ex.Message}");
                continue;
            }
            written.Add((i, destPath));
            working.Add(new LibraryEntry(entryId, song.Title, destName, song.DurationMs, playableTracks > 0 ? playableTracks : song.Tracks.Count, song.Notes.Count, importedUtc));
            finalResults[i] = SongImportResult.Success(song with
            {
                Id = entryId,
                FilePath = destPath
            }, parsed.WarningMessage);
        }

        if (written.Count > 0 && !TrySaveAndCache(working, "Could not update library.json after writing imported song stream(s).", out Exception? saveEx))
        {
            for (int i = 0; i < written.Count; i++)
            {
                AtomicFileHelper.TryDeleteFileBestEffort(written[i].DestPath);
                finalResults[written[i].Index] = SongImportResult.Failure($"Could not update the library index: {saveEx!.Message}");
            }
        }
        return finalResults;
    }

    private IReadOnlyList<LibraryEntry> GetAllCore() => TryLoadIndex(out LibraryIndexState state) ? state.ReadOnlyEntries : [];
    private LibraryEntry? GetByIdCore(string entryId) => TryLoadIndex(out LibraryIndexState state) && state.IndexById.TryGetValue(entryId, out int idx) ? state.Entries[idx] : null;

    private LibraryEntry? RemoveCore(string entryId)
    {
        if (!TryLoadIndex(out LibraryIndexState state) || !state.IndexById.TryGetValue(entryId, out int idx))
        {
            return null;
        }
        var working = new List<LibraryEntry>(state.Entries);
        LibraryEntry removed = working[idx];
        working.RemoveAt(idx);
        return TrySaveAndCache(working, $"Removing library entry '{entryId}' failed; library.json left unchanged.", out _) ? removed : null;
    }

    private bool MutateEntryCore(string entryId, Func<LibraryEntry, LibraryEntry> transform, string failureMessage)
    {
        if (!TryLoadIndex(out LibraryIndexState state) || !state.IndexById.TryGetValue(entryId, out int idx))
        {
            return false;
        }
        var working = new List<LibraryEntry>(state.Entries);
        working[idx] = transform(working[idx]);
        return TrySaveAndCache(working, failureMessage, out _);
    }

    private bool UpdatePracticeStatsCore(string entryId, DateTime practicedUtc, double scorePercent)
    {
        double clamped = Math.Clamp(scorePercent, 0.0, 100.0);
        return MutateEntryCore(entryId, cur => cur with
        {
            LastPracticedUtc = cur.LastPracticedUtc > practicedUtc ? cur.LastPracticedUtc : practicedUtc,
            BestScore = cur.BestScore.HasValue ? Math.Max(cur.BestScore.Value, clamped) : clamped
        }, $"Updating practice stats for library entry '{entryId}' failed.");
    }

    private bool UpdateHandPreferencesCore(string entryId, IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides, int? splitPoint)
    {
        Dictionary<int, HandAssignment>? sanitized = null;
        if (trackHandOverrides is not null)
        {
            sanitized = new Dictionary<int, HandAssignment>(trackHandOverrides.Count);
            foreach (KeyValuePair<int, HandAssignment> kvp in trackHandOverrides)
            {
                if (kvp.Key >= 0 && Enum.IsDefined(kvp.Value))
                {
                    sanitized[kvp.Key] = kvp.Value;
                }
            }
        }
        int? clampedSplit = splitPoint.HasValue ? Math.Clamp(splitPoint.Value, 0, 127) : null;
        return MutateEntryCore(entryId, cur => cur with { TrackHandOverrides = sanitized, SplitPoint = clampedSplit }, $"Updating hand preferences for library entry '{entryId}' failed.");
    }

    private IReadOnlyDictionary<int, byte>? LoadSongFingeringsCore(string entryId)
    {
        if (!TryGetSongFingeringsFilePath(entryId, out string? sidecarPath))
        {
            return null;
        }
        byte[] utf8Bytes;
        try
        {
            utf8Bytes = AtomicFileHelper.ReadAllBytesSharedWithRetry(sidecarPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn(LogCategory, $"Fingering sidecar for library entry '{entryId}' could not be read after retries.", ex);
            return null;
        }

        ReadOnlySpan<byte> span = utf8Bytes.Length >= 3 && utf8Bytes[0] == 0xEF && utf8Bytes[1] == 0xBB && utf8Bytes[2] == 0xBF ? utf8Bytes.AsSpan(3) : utf8Bytes;
        span = span.Trim(" \t\r\n"u8);
        if (span.IsEmpty)
        {
            return null;
        }
        try
        {
            IReadOnlyDictionary<int, byte>? parsed = DeserializeFingeringsSidecar(span);
            if (parsed is null)
            {
                AtomicFileHelper.TryQuarantineCorruptFile(sidecarPath);
            }
            return parsed;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or FormatException)
        {
            AtomicFileHelper.TryQuarantineCorruptFile(sidecarPath, ex);
            return null;
        }
    }

    private bool SaveSongFingeringsCore(string entryId, IReadOnlyDictionary<int, byte> fingerings, HandSize handSize, int depth, AutoFingeringHandScope? handScope)
    {
        if (!TryGetSongFingeringsFilePath(entryId, out string? sidecarPath) || !TryLoadIndex(out LibraryIndexState state) || !state.IndexById.TryGetValue(entryId, out int idx))
        {
            return false;
        }

        int validCount = 0, maxKey = -1;
        foreach (KeyValuePair<int, byte> kvp in fingerings)
        {
            if (kvp.Key >= 0 && kvp.Value is >= 1 and <= 5)
            {
                validCount++;
                maxKey = Math.Max(maxKey, kvp.Key);
            }
        }

        bool existedBefore = File.Exists(sidecarPath);
        byte[]? previousSidecar = null;
        if (existedBefore)
        {
            try
            {
                previousSidecar = AtomicFileHelper.ReadAllBytesSharedWithRetry(sidecarPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn(LogCategory, $"Reading existing fingering sidecar before update for '{entryId}' failed.", ex);
            }
        }
        try
        {
            WriteFingeringsSidecar(sidecarPath, fingerings, validCount, maxKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn(LogCategory, $"Writing fingering sidecar for library entry '{entryId}' failed.", ex);
            return false;
        }

        var working = new List<LibraryEntry>(state.Entries);
        working[idx] = working[idx] with
        {
            HasAutoFingerings = true,
            AutoFingeringHandSize = Enum.IsDefined(handSize) ? handSize : HandSize.M,
            AutoFingeringDepth = AutoFingeringOptions.NormalizeDepth(depth),
            AutoFingeringNoteCount = validCount,
            AutoFingeringHandScope = handScope.HasValue && Enum.IsDefined(handScope.Value) ? handScope.Value : AutoFingeringHandScope.BothHands
        };
        if (TrySaveAndCache(working, $"Updating auto-fingering metadata for library entry '{entryId}' failed.", out _))
        {
            return true;
        }

        if (!existedBefore)
        {
            AtomicFileHelper.TryDeleteFileBestEffort(sidecarPath);
        }
        else if (previousSidecar is not null)
        {
            try
            {
                AtomicFileHelper.WriteAllBytesAtomic(sidecarPath, previousSidecar);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn(LogCategory, $"Rolling back fingering sidecar for '{entryId}' failed.", ex);
            }
        }
        return false;
    }

    private bool ClearSongFingeringsCore(string entryId)
    {
        if (!TryGetSongFingeringsFilePath(entryId, out string? sidecarPath)
            || !MutateEntryCore(entryId, static e => e with { HasAutoFingerings = false, AutoFingeringHandSize = null, AutoFingeringDepth = null, AutoFingeringNoteCount = null, AutoFingeringHandScope = null }, $"Clearing auto-fingering metadata for library entry '{entryId}' failed."))
        {
            return false;
        }
        AtomicFileHelper.TryDeleteFileBestEffort(sidecarPath);
        return true;
    }

    private static void WriteFingeringsSidecar(string sidecarPath, IReadOnlyDictionary<int, byte> fingerings, int validCount, int maxKey)
    {
        if (validCount == 0 || (maxKey < MaxDenseSidecarLength && (long)(maxKey + 1) <= Math.Max(64L, validCount * 4L)))
        {
            int denseLen = validCount == 0 ? 0 : maxKey + 1;
            byte[] dense = denseLen > 0 ? ArrayPool<byte>.Shared.Rent(denseLen) : [];
            try
            {
                if (denseLen > 0)
                {
                    Array.Clear(dense, 0, denseLen);
                    foreach (KeyValuePair<int, byte> kvp in fingerings)
                    {
                        if (kvp.Key >= 0 && kvp.Value is >= 1 and <= 5)
                        {
                            dense[kvp.Key] = kvp.Value;
                        }
                    }
                }
                string b64 = denseLen > 0 ? Convert.ToBase64String(dense, 0, denseLen) : string.Empty;
                AtomicFileHelper.WriteAllTextAtomic(sidecarPath, string.Create(CultureInfo.InvariantCulture, $"{{\"v\":{CompactSidecarVersion},\"n\":{denseLen},\"d\":\"{b64}\"}}"));
            }
            finally
            {
                if (dense.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(dense);
                }
            }
            return;
        }

        var sanitized = new Dictionary<int, byte>(validCount);
        foreach (KeyValuePair<int, byte> kvp in fingerings)
        {
            if (kvp.Key >= 0 && kvp.Value is >= 1 and <= 5)
            {
                sanitized[kvp.Key] = kvp.Value;
            }
        }
        AtomicFileHelper.WriteAllTextAtomic(sidecarPath, JsonSerializer.Serialize(sanitized, StavefallJsonContext.Default.DictionaryInt32Byte));
    }

    private static IReadOnlyDictionary<int, byte>? DeserializeFingeringsSidecar(ReadOnlySpan<byte> utf8)
    {
        var peek = new Utf8JsonReader(utf8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!peek.Read() || peek.TokenType == JsonTokenType.Null)
        {
            return null;
        }
        if (peek.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected JSON object for fingering sidecar.");
        }
        if (peek.Read() && peek.TokenType == JsonTokenType.PropertyName
            && (peek.ValueTextEquals("v"u8) || peek.ValueTextEquals("n"u8) || peek.ValueTextEquals("d"u8)))
        {
            CompactFingeringSidecar? compact = JsonSerializer.Deserialize(utf8, StavefallJsonContext.Default.CompactFingeringSidecar);
            if (compact is null || compact.V != CompactSidecarVersion || compact.D is null || compact.N < 0 || compact.N > MaxDenseSidecarLength || compact.D.Length != compact.N)
            {
                throw new JsonException("Invalid compact fingering sidecar payload.");
            }
            return new CompactFingeringMap(compact.D);
        }

        Dictionary<int, byte>? legacy = JsonSerializer.Deserialize(utf8, StavefallJsonContext.Default.DictionaryInt32Byte);
        if (legacy is null)
        {
            return null;
        }
        var filtered = new Dictionary<int, byte>(legacy.Count);
        foreach (KeyValuePair<int, byte> kvp in legacy)
        {
            if (kvp.Key >= 0 && kvp.Value is >= 1 and <= 5)
            {
                filtered[kvp.Key] = kvp.Value;
            }
        }
        return filtered;
    }

    private sealed class CompactFingeringMap : IReadOnlyDictionary<int, byte>
    {
        private readonly byte[] _data;
        private readonly int _count;

        public CompactFingeringMap(byte[] data)
        {
            _data = data;
            int count = 0;
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] is >= 1 and <= 5)
                {
                    count++;
                }
                else
                {
                    data[i] = 0;
                }
            }
            _count = count;
        }

        public int Count => _count;
        public byte this[int key] => TryGetValue(key, out byte value) ? value : throw new KeyNotFoundException();
        public IEnumerable<int> Keys => Enumerate().Select(static kvp => kvp.Key);
        public IEnumerable<byte> Values => Enumerate().Select(static kvp => kvp.Value);
        public bool ContainsKey(int key) => (uint)key < (uint)_data.Length && _data[key] != 0;
        public bool TryGetValue(int key, out byte value)
        {
            if ((uint)key < (uint)_data.Length && _data[key] is > 0 and byte f)
            {
                value = f;
                return true;
            }
            value = 0;
            return false;
        }
        public IEnumerator<KeyValuePair<int, byte>> GetEnumerator() => Enumerate().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        private IEnumerable<KeyValuePair<int, byte>> Enumerate()
        {
            for (int i = 0; i < _data.Length; i++)
            {
                if (_data[i] != 0)
                {
                    yield return new KeyValuePair<int, byte>(i, _data[i]);
                }
            }
        }
    }

    private bool TryGetSongFingeringsFilePath(string? entryId, [NotNullWhen(true)] out string? sidecarPath)
    {
        if (string.IsNullOrWhiteSpace(entryId))
        {
            sidecarPath = null;
            return false;
        }
        string trimmed = entryId.Trim();
        if (trimmed is "." or ".." || trimmed.Contains('/', StringComparison.Ordinal) || trimmed.Contains('\\', StringComparison.Ordinal) || trimmed.Contains(':', StringComparison.Ordinal) || trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || IsWindowsReservedDeviceName(trimmed))
        {
            sidecarPath = null;
            return false;
        }
        sidecarPath = Path.Combine(_libraryDirectory, FingeringsDirectoryName, $"{trimmed}.fingerings.json");
        return true;
    }

    private bool TryLoadIndex(out LibraryIndexState state)
        => JsonIndexStore.TryLoadCachedList(
            _coordinator, _indexFilePath, requireReadHandleProbe: true,
            StavefallJsonContext.Default.ListLibraryEntry, StavefallJsonContext.Default.IReadOnlyListLibraryEntry,
            IsValidEntry, NormalizeEntry, BuildIndexState, static s => s.Stamp,
            LogCategory, "library.json could not be accessed after retries; existing library metadata left untouched.", out state);

    private bool TrySaveAndCache(List<LibraryEntry> entries, string failureMessage, out Exception? error)
    {
        try
        {
            JsonIndexStore.SaveList(_indexFilePath, entries, StavefallJsonContext.Default.IReadOnlyListLibraryEntry, out FileStamp stamp);
            _coordinator.IndexCache = stamp != default ? BuildIndexState(entries, stamp) : null;
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _coordinator.IndexCache = null;
            AppLog.Warn(LogCategory, failureMessage, ex);
            error = ex;
            return false;
        }
    }

    private static LibraryEntry NormalizeEntry(LibraryEntry e)
    {
        string sf = Path.GetFileName(e.FileName);
        return e with
        {
            FileName = sf,
            Title = string.IsNullOrWhiteSpace(e.Title) ? Path.GetFileNameWithoutExtension(sf) : e.Title
        };
    }

    private static LibraryIndexState BuildIndexState(List<LibraryEntry> entries, FileStamp stamp)
    {
        var byId = new Dictionary<string, int>(entries.Count, StringComparer.Ordinal);
        for (int i = 0; i < entries.Count; i++)
        {
            byId.TryAdd(entries[i].Id, i);
        }
        return new LibraryIndexState(entries, new ReadOnlyCollection<LibraryEntry>(entries), byId, stamp);
    }

    internal static bool IsValidEntry([NotNullWhen(true)] LibraryEntry? entry)
        => entry is not null && !string.IsNullOrWhiteSpace(entry.Id) && IsSafeLibraryFileName(entry.FileName)
            && double.IsFinite(entry.DurationMs) && entry.DurationMs >= 0.0 && entry.TrackCount >= 0 && entry.NoteCount >= 0
            && (!entry.BestScore.HasValue || (double.IsFinite(entry.BestScore.Value) && entry.BestScore.Value is >= 0.0 and <= 100.0))
            && (!entry.SplitPoint.HasValue || entry.SplitPoint.Value is >= 0 and <= 127)
            && (!entry.AutoFingeringHandSize.HasValue || Enum.IsDefined(entry.AutoFingeringHandSize.Value))
            && (!entry.AutoFingeringDepth.HasValue || entry.AutoFingeringDepth.Value == 0 || entry.AutoFingeringDepth.Value is >= AutoFingeringOptions.MinManualDepth and <= AutoFingeringOptions.MaxManualDepth)
            && (!entry.AutoFingeringNoteCount.HasValue || entry.AutoFingeringNoteCount.Value >= 0)
            && (!entry.AutoFingeringHandScope.HasValue || Enum.IsDefined(entry.AutoFingeringHandScope.Value))
            && (entry.TrackHandOverrides is null || entry.TrackHandOverrides.All(static kvp => kvp.Key >= 0 && Enum.IsDefined(kvp.Value)));

    private static (string SafeBase, string Extension) PrepareUniqueFileNameParts(string sourceFilePath)
    {
        string ext = Path.GetExtension(sourceFilePath);
        if (!IsSupportedSongExtension(ext))
        {
            ext = ".mid";
        }
        return (SanitizeFileNamePart(Path.GetFileNameWithoutExtension(sourceFilePath)), ext);
    }

    private static string FormatUniqueCandidate(string safeBase, string ext, int attempt)
        => attempt == 1 ? $"{safeBase}{ext}" : string.Create(CultureInfo.InvariantCulture, $"{safeBase} ({attempt}){ext}");

    private static string SanitizeFileNamePart(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return "untitled";
        }
        char[] invalid = Path.GetInvalidFileNameChars(), buf = rawName.Trim().ToCharArray();
        for (int i = 0; i < buf.Length; i++)
        {
            if (buf[i] == ':' || Array.IndexOf(invalid, buf[i]) >= 0)
            {
                buf[i] = '_';
            }
        }
        string sanitized = new string(buf).Trim(' ', '.');
        if (sanitized.Length > MaxSanitizedBaseLength)
        {
            sanitized = sanitized[..MaxSanitizedBaseLength].TrimEnd(' ', '.');
        }
        if (string.IsNullOrEmpty(sanitized))
        {
            return "untitled";
        }
        return IsWindowsReservedDeviceName(sanitized) ? "_" + sanitized : sanitized;
    }

    internal static bool IsWindowsReservedDeviceName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }
        int dot = name.IndexOf('.', StringComparison.Ordinal);
        ReadOnlySpan<char> stem = dot >= 0 ? name.AsSpan(0, dot) : name.AsSpan();
        stem = stem.TrimEnd(' ');
        for (int i = 0; i < WindowsReservedDeviceNames.Length; i++)
        {
            if (stem.Equals(WindowsReservedDeviceNames[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private sealed record LibraryIndexState(List<LibraryEntry> Entries, ReadOnlyCollection<LibraryEntry> ReadOnlyEntries, Dictionary<string, int> IndexById, FileStamp Stamp);
}
