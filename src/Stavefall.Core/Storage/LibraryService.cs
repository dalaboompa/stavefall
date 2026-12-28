using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;

namespace Stavefall.Core.Storage;

/// <summary>Manages local song library storage, copying validated MIDI and MusicXML files and persisting metadata in <c>library.json</c>.</summary>
public sealed class LibraryService
{
    private const string IndexFileName = "library.json", FingeringsDirectoryName = "Fingerings", LogCategory = "Library";
    private readonly MidiFileImporter _importer;
    private readonly MusicXmlImporter _musicXmlImporter;
    private readonly string _indexFilePath;
    private readonly StoragePathCoordinator _coordinator;

    /// <summary>Initializes a new instance of <see cref="LibraryService"/>.</summary>
    public LibraryService(string? libraryDirectory = null, MidiFileImporter? importer = null)
        : this(libraryDirectory, importer, null)
    {
    }

    /// <summary>Initializes a new instance of <see cref="LibraryService"/> with explicit MIDI and MusicXML importers.</summary>
    public LibraryService(string? libraryDirectory, MidiFileImporter? importer, MusicXmlImporter? musicXmlImporter)
    {
        LibraryDirectory = string.IsNullOrWhiteSpace(libraryDirectory) ? Path.Combine(StoragePathResolver.ResolveDefaultAppDataDirectory(), "Library") : Path.GetFullPath(libraryDirectory);
        _importer = importer ?? new MidiFileImporter();
        _musicXmlImporter = musicXmlImporter ?? new MusicXmlImporter();
        _indexFilePath = Path.Combine(LibraryDirectory, IndexFileName);
        _coordinator = StoragePathCoordinator.ForPath(_indexFilePath);
    }

    /// <summary>Gets the directory where copied MIDI files and <c>library.json</c> are stored.</summary>
    public string LibraryDirectory
    {
        get;
    }
    /// <summary>Returns all entries currently persisted in <c>library.json</c>.</summary>
    public IReadOnlyList<LibraryEntry> GetAll() => _coordinator.ExecuteSync(GetAllCore);
    /// <summary>Asynchronously returns all entries currently persisted in <c>library.json</c>.</summary>
    public async Task<IReadOnlyList<LibraryEntry>> GetAllAsync(CancellationToken cancellationToken = default) => await _coordinator.EnqueueAsync(GetAllCore, cancellationToken).ConfigureAwait(false);
    /// <summary>Finds a library entry by its unique identifier.</summary>
    public LibraryEntry? GetById(string entryId) => string.IsNullOrWhiteSpace(entryId) ? null : _coordinator.ExecuteSync(() => GetByIdCore(entryId));
    /// <summary>Asynchronously finds a library entry by its unique identifier.</summary>
    public async Task<LibraryEntry?> GetByIdAsync(string entryId, CancellationToken cancellationToken = default) => string.IsNullOrWhiteSpace(entryId) ? null : await _coordinator.EnqueueAsync(() => GetByIdCore(entryId), cancellationToken).ConfigureAwait(false);
    /// <summary>Blocks until all previously queued background library index operations complete.</summary>
    public void Flush() => _coordinator.Flush();
    /// <summary>Blocks until all previously queued background library index operations complete or <paramref name="timeout"/> elapses.</summary>
    public bool Flush(TimeSpan timeout) => _coordinator.Flush(timeout);
    /// <summary>Asynchronously waits until all previously queued background library index operations complete.</summary>
    public Task FlushAsync(CancellationToken cancellationToken = default) => _coordinator.FlushAsync(cancellationToken);

    /// <summary>Resolves the full file path of a stored MIDI file inside <see cref="LibraryDirectory"/>.</summary>
    public string GetSongFilePath(LibraryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.FileName))
        {
            throw new ArgumentException("Library entry file name cannot be empty.", nameof(entry));
        }
        string safeFileName = Path.GetFileName(entry.FileName);
        if (string.IsNullOrWhiteSpace(safeFileName) || safeFileName is "." or "..")
        {
            throw new ArgumentException("Library entry file name is invalid.", nameof(entry));
        }
        return Path.Combine(LibraryDirectory, safeFileName);
    }

    /// <summary>Resolves the full path to the per-song fingering sidecar JSON file for <paramref name="entryId"/>.</summary>
    public string GetSongFingeringsFilePath(string entryId)
    {
        string safeId = ValidateEntryIdForFileName(entryId);
        return Path.Combine(LibraryDirectory, FingeringsDirectoryName, $"{safeId}.fingerings.json");
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="filePath"/> has a MusicXML file extension (<c>.musicxml</c>, <c>.mxl</c>, or <c>.xml</c>).</summary>
    public static bool IsMusicXmlFile(string? filePath)
    {
        string ext = Path.GetExtension(filePath ?? string.Empty);
        return ext.Equals(".musicxml", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mxl", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".xml", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Parses a song file using <see cref="MusicXmlImporter"/> for MusicXML files or <see cref="MidiFileImporter"/> for MIDI files.</summary>
    public SongImportResult ParseSongFile(string sourceFilePath)
        => IsMusicXmlFile(sourceFilePath) ? _musicXmlImporter.ImportFile(sourceFilePath) : _importer.Import(sourceFilePath);

    /// <summary>Invalidates any cached index state so the next read re-loads from disk.</summary>
    public void InvalidateCache()
    {
        _coordinator.IndexCache = null;
        _coordinator.LastKnownGood = null;
    }

    /// <summary>Validates and imports a MIDI or MusicXML file into the library.</summary>
    public SongImportResult ImportFile(string sourceFilePath)
    {
        SongImportResult parsed = ParseSongFile(sourceFilePath);
        return !parsed.IsSuccess || parsed.Song is null ? parsed : _coordinator.ExecuteSync(() => CommitBatchCore([sourceFilePath], [parsed])[0]);
    }

    /// <summary>Validates and imports a batch of MIDI files sequentially into the library with a single index write.</summary>
    public IReadOnlyList<SongImportResult> ImportFiles(IReadOnlyList<string> sourceFilePaths)
    {
        ArgumentNullException.ThrowIfNull(sourceFilePaths);
        if (sourceFilePaths.Count == 0)
        {
            return [];
        }
        SongImportResult[] parsed = ParseBatchSequential(sourceFilePaths, CancellationToken.None);
        return _coordinator.ExecuteSync(() => CommitBatchCore(sourceFilePaths, parsed));
    }

    /// <summary>Asynchronously validates and imports a batch of MIDI files sequentially into the library.</summary>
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

    /// <summary>Removes an entry from the library index and optionally deletes its copied MIDI file.</summary>
    public bool Remove(string entryId, bool deleteFile = true)
    {
        if (string.IsNullOrWhiteSpace(entryId))
        {
            return false;
        }
        LibraryEntry? removed = _coordinator.ExecuteSync(() => RemoveCore(entryId));
        if (removed is null)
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
    public async Task<bool> UpdatePracticeStatsAsync(string entryId, DateTime practicedUtc, double scorePercent, CancellationToken cancellationToken = default)
        => !string.IsNullOrWhiteSpace(entryId) && double.IsFinite(scorePercent) && await _coordinator.EnqueueAsync(() => UpdatePracticeStatsCore(entryId, practicedUtc, scorePercent), cancellationToken).ConfigureAwait(false);

    /// <summary>Queues a non-blocking practice statistics update onto the single-writer library channel.</summary>
    public void EnqueueUpdatePracticeStats(string entryId, DateTime practicedUtc, double scorePercent)
    {
        if (!string.IsNullOrWhiteSpace(entryId) && double.IsFinite(scorePercent))
        {
            _coordinator.EnqueueFireAndForget(() => _ = UpdatePracticeStatsCore(entryId, practicedUtc, scorePercent));
        }
    }

    internal void EnqueueGatedUpdatePracticeStats(string entryId, DateTime practicedUtc, double scorePercent, Task<bool> shouldApplyTask)
    {
        if (!string.IsNullOrWhiteSpace(entryId) && double.IsFinite(scorePercent))
        {
            _coordinator.EnqueueGated(shouldApplyTask, () => _ = UpdatePracticeStatsCore(entryId, practicedUtc, scorePercent));
        }
    }

    /// <summary>Persists user-configured hand assignment overrides and pitch split point for a song.</summary>
    public bool UpdateHandPreferences(string entryId, IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides, int? splitPoint)
        => !string.IsNullOrWhiteSpace(entryId) && _coordinator.ExecuteSync(() => UpdateHandPreferencesCore(entryId, trackHandOverrides, splitPoint));

    /// <summary>Asynchronously persists user-configured hand assignment overrides and pitch split point for a song.</summary>
    public async Task<bool> UpdateHandPreferencesAsync(string entryId, IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides, int? splitPoint, CancellationToken cancellationToken = default)
        => !string.IsNullOrWhiteSpace(entryId) && await _coordinator.EnqueueAsync(() => UpdateHandPreferencesCore(entryId, trackHandOverrides, splitPoint), cancellationToken).ConfigureAwait(false);

    /// <summary>Loads persisted auto-generated per-note fingerings for <paramref name="entryId"/>, or <see langword="null"/> if none exist.</summary>
    public IReadOnlyDictionary<int, byte>? LoadSongFingerings(string entryId)
        => !TryGetSongFingeringsFilePath(entryId, out _) ? null : _coordinator.ExecuteSync(() => LoadSongFingeringsCore(entryId));

    /// <summary>Asynchronously loads persisted auto-generated per-note fingerings for <paramref name="entryId"/>.</summary>
    public async Task<IReadOnlyDictionary<int, byte>?> LoadSongFingeringsAsync(string entryId, CancellationToken cancellationToken = default)
        => !TryGetSongFingeringsFilePath(entryId, out _) ? null : await _coordinator.EnqueueAsync(() => LoadSongFingeringsCore(entryId), cancellationToken).ConfigureAwait(false);

    /// <summary>Atomically persists per-note fingerings for <paramref name="entryId"/> in a sidecar JSON file and updates summary metadata in <c>library.json</c>.</summary>
    public bool SaveSongFingerings(string entryId, IReadOnlyDictionary<int, byte> fingerings, HandSize handSize, int depth)
    {
        ArgumentNullException.ThrowIfNull(fingerings);
        return TryGetSongFingeringsFilePath(entryId, out _) && _coordinator.ExecuteSync(() => SaveSongFingeringsCore(entryId, fingerings, handSize, depth));
    }

    /// <summary>Asynchronously persists per-note fingerings for <paramref name="entryId"/> in a sidecar JSON file and updates summary metadata in <c>library.json</c>.</summary>
    public async Task<bool> SaveSongFingeringsAsync(string entryId, IReadOnlyDictionary<int, byte> fingerings, HandSize handSize, int depth, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fingerings);
        return TryGetSongFingeringsFilePath(entryId, out _) && await _coordinator.EnqueueAsync(() => SaveSongFingeringsCore(entryId, fingerings, handSize, depth), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes persisted auto-generated fingerings for <paramref name="entryId"/> and clears summary metadata in <c>library.json</c>.</summary>
    public bool ClearSongFingerings(string entryId)
        => TryGetSongFingeringsFilePath(entryId, out _) && _coordinator.ExecuteSync(() => ClearSongFingeringsCore(entryId));

    /// <summary>Asynchronously removes persisted auto-generated fingerings for <paramref name="entryId"/> and clears summary metadata in <c>library.json</c>.</summary>
    public async Task<bool> ClearSongFingeringsAsync(string entryId, CancellationToken cancellationToken = default)
        => TryGetSongFingeringsFilePath(entryId, out _) && await _coordinator.EnqueueAsync(() => ClearSongFingeringsCore(entryId), cancellationToken).ConfigureAwait(false);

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

        Directory.CreateDirectory(LibraryDirectory);
        var working = new List<LibraryEntry>(state.Entries);
        var copiedPaths = new List<(int Index, string DestPath)>(sourceFilePaths.Count);
        DateTime importedUtc = DateTime.UtcNow;

        for (int i = 0; i < sourceFilePaths.Count; i++)
        {
            SongImportResult parsed = parsedResults[i];
            if (!parsed.IsSuccess || parsed.Song is null)
            {
                continue;
            }
            SongModel song = parsed.Song;
            int playableTracks = song.Tracks.Count(static t => t.NoteCount > 0);
            if (playableTracks == 0)
            {
                playableTracks = song.Tracks.Count;
            }

            string entryId = Guid.NewGuid().ToString("N"), destName = ResolveUniqueFileName(sourceFilePaths[i]), destPath = Path.Combine(LibraryDirectory, destName);
            try
            {
                File.Copy(sourceFilePaths[i], destPath, overwrite: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { finalResults[i] = SongImportResult.Failure($"Could not copy the MIDI file into the library: {ex.Message}"); continue; }

            copiedPaths.Add((i, destPath));
            working.Add(new LibraryEntry(entryId, song.Title, destName, song.DurationMs, playableTracks, song.Notes.Count, importedUtc));
            finalResults[i] = SongImportResult.Success(song with
            {
                Id = entryId,
                FilePath = destPath
            }, parsed.WarningMessage);
        }

        if (copiedPaths.Count > 0 && !TrySaveAndCache(working, "Could not update library.json after copying imported MIDI file(s).", out Exception? saveEx))
        {
            for (int i = 0; i < copiedPaths.Count; i++)
            {
                AtomicFileHelper.TryDeleteFileBestEffort(copiedPaths[i].DestPath);
                finalResults[copiedPaths[i].Index] = SongImportResult.Failure($"Could not update the library index: {saveEx!.Message}");
            }
        }

        return finalResults;
    }

    private List<LibraryEntry> GetAllCore() => TryLoadIndex(out LibraryIndexState state) ? new List<LibraryEntry>(state.Entries) : [];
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

    private bool UpdatePracticeStatsCore(string entryId, DateTime practicedUtc, double scorePercent)
    {
        if (!TryLoadIndex(out LibraryIndexState state) || !state.IndexById.TryGetValue(entryId, out int idx))
        {
            return false;
        }
        var working = new List<LibraryEntry>(state.Entries);
        LibraryEntry cur = working[idx];
        double clamped = Math.Clamp(scorePercent, 0.0, 100.0);
        working[idx] = cur with
        {
            LastPracticedUtc = cur.LastPracticedUtc.HasValue && cur.LastPracticedUtc.Value > practicedUtc ? cur.LastPracticedUtc.Value : practicedUtc,
            BestScore = cur.BestScore.HasValue ? Math.Max(cur.BestScore.Value, clamped) : clamped
        };
        return TrySaveAndCache(working, $"Updating practice stats for library entry '{entryId}' failed.", out _);
    }

    private bool UpdateHandPreferencesCore(string entryId, IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides, int? splitPoint)
    {
        if (!TryLoadIndex(out LibraryIndexState state) || !state.IndexById.TryGetValue(entryId, out int idx))
        {
            return false;
        }
        var working = new List<LibraryEntry>(state.Entries);
        working[idx] = working[idx] with
        {
            TrackHandOverrides = trackHandOverrides is null ? null : new Dictionary<int, HandAssignment>(trackHandOverrides),
            SplitPoint = splitPoint.HasValue ? Math.Clamp(splitPoint.Value, 0, 127) : null
        };
        return TrySaveAndCache(working, $"Updating hand preferences for library entry '{entryId}' failed.", out _);
    }

    private Dictionary<int, byte>? LoadSongFingeringsCore(string entryId)
    {
        if (!TryGetSongFingeringsFilePath(entryId, out string? sidecarPath) || !File.Exists(sidecarPath))
        {
            return null;
        }

        string json;
        try
        {
            json = AtomicFileHelper.ReadAllTextSharedWithRetry(sidecarPath);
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

        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            Dictionary<int, byte>? parsed = JsonSerializer.Deserialize(json, StavefallJsonContext.Default.DictionaryInt32Byte);
            if (parsed is null)
            {
                AtomicFileHelper.TryQuarantineCorruptFile(sidecarPath);
                return null;
            }

            var sanitized = new Dictionary<int, byte>(parsed.Count);
            foreach (KeyValuePair<int, byte> kvp in parsed)
            {
                if (kvp.Key >= 0 && kvp.Value is >= 1 and <= 5)
                {
                    sanitized[kvp.Key] = kvp.Value;
                }
            }
            return sanitized;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            AtomicFileHelper.TryQuarantineCorruptFile(sidecarPath, ex);
            return null;
        }
    }

    private bool SaveSongFingeringsCore(string entryId, IReadOnlyDictionary<int, byte> fingerings, HandSize handSize, int depth)
    {
        if (!TryGetSongFingeringsFilePath(entryId, out string? sidecarPath)
            || !TryLoadIndex(out LibraryIndexState state)
            || !state.IndexById.TryGetValue(entryId, out int idx))
        {
            return false;
        }

        HandSize normalizedHandSize = Enum.IsDefined(handSize) ? handSize : HandSize.M;
        int normalizedDepth = AutoFingeringOptions.NormalizeDepth(depth);
        var sanitized = new Dictionary<int, byte>(fingerings.Count);
        foreach (KeyValuePair<int, byte> kvp in fingerings)
        {
            if (kvp.Key >= 0 && kvp.Value is >= 1 and <= 5)
            {
                sanitized[kvp.Key] = kvp.Value;
            }
        }

        bool existedBefore = File.Exists(sidecarPath);
        try
        {
            string json = JsonSerializer.Serialize(sanitized, StavefallJsonContext.Default.DictionaryInt32Byte);
            AtomicFileHelper.WriteAllTextAtomic(sidecarPath, json);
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
            AutoFingeringHandSize = normalizedHandSize,
            AutoFingeringDepth = normalizedDepth,
            AutoFingeringNoteCount = sanitized.Count
        };

        if (!TrySaveAndCache(working, $"Updating auto-fingering metadata for library entry '{entryId}' failed.", out _))
        {
            if (!existedBefore)
            {
                AtomicFileHelper.TryDeleteFileBestEffort(sidecarPath);
            }
            return false;
        }

        return true;
    }

    private bool ClearSongFingeringsCore(string entryId)
    {
        if (!TryGetSongFingeringsFilePath(entryId, out string? sidecarPath)
            || !TryLoadIndex(out LibraryIndexState state)
            || !state.IndexById.TryGetValue(entryId, out int idx))
        {
            return false;
        }

        var working = new List<LibraryEntry>(state.Entries);
        working[idx] = working[idx] with
        {
            HasAutoFingerings = false,
            AutoFingeringHandSize = null,
            AutoFingeringDepth = null,
            AutoFingeringNoteCount = null
        };

        if (!TrySaveAndCache(working, $"Clearing auto-fingering metadata for library entry '{entryId}' failed.", out _))
        {
            return false;
        }

        AtomicFileHelper.TryDeleteFileBestEffort(sidecarPath);
        return true;
    }

    private bool TryGetSongFingeringsFilePath(string? entryId, [NotNullWhen(true)] out string? sidecarPath)
    {
        if (!IsSafeEntryId(entryId, out string safeId))
        {
            sidecarPath = null;
            return false;
        }
        sidecarPath = Path.Combine(LibraryDirectory, FingeringsDirectoryName, $"{safeId}.fingerings.json");
        return true;
    }

    private static string ValidateEntryIdForFileName(string entryId)
    {
        if (!IsSafeEntryId(entryId, out string safeId))
        {
            throw new ArgumentException("Library entry identifier is invalid.", nameof(entryId));
        }
        return safeId;
    }

    private static bool IsSafeEntryId(string? entryId, out string safeId)
    {
        safeId = string.Empty;
        if (string.IsNullOrWhiteSpace(entryId))
        {
            return false;
        }
        string trimmed = entryId.Trim();
        if (trimmed is "." or ".." || trimmed.Contains('/', StringComparison.Ordinal) || trimmed.Contains('\\', StringComparison.Ordinal))
        {
            return false;
        }
        char[] invalid = Path.GetInvalidFileNameChars();
        for (int i = 0; i < trimmed.Length; i++)
        {
            if (Array.IndexOf(invalid, trimmed[i]) >= 0)
            {
                return false;
            }
        }
        safeId = trimmed;
        return true;
    }

    private bool TryLoadIndex(out LibraryIndexState state)
    {
        if (!JsonIndexStore.TryProbeStamp(_indexFilePath, out FileStamp stamp))
        {
            AppLog.Warn(LogCategory, "library.json could not be accessed after retries; existing library metadata left untouched.");
            state = null!;
            return false;
        }
        if (_coordinator.IndexCache is LibraryIndexState cached && cached.Stamp == stamp)
        {
            state = cached;
            return true;
        }
        if (!stamp.Exists)
        {
            state = BuildIndexState([], stamp);
            _coordinator.IndexCache = state;
            return true;
        }

        if (!JsonIndexStore.LoadList(_indexFilePath, StavefallJsonContext.Default.ListLibraryEntry, StavefallJsonContext.Default.IReadOnlyListLibraryEntry, IsValidEntry,
            static e => { string sf = Path.GetFileName(e.FileName); return e with { FileName = sf, Title = string.IsNullOrWhiteSpace(e.Title) ? Path.GetFileNameWithoutExtension(sf) : e.Title }; },
            LogCategory, out List<LibraryEntry> entries, out FileStamp loadedStamp))
        {
            state = null!;
            return false;
        }

        state = BuildIndexState(entries, loadedStamp);
        if (loadedStamp != default)
        {
            _coordinator.IndexCache = state;
        }
        return true;
    }

    private bool TrySaveAndCache(List<LibraryEntry> entries, string failureMessage, out Exception? error)
    {
        try
        {
            JsonIndexStore.SaveList(_indexFilePath, entries, StavefallJsonContext.Default.IReadOnlyListLibraryEntry, out FileStamp stamp);
            _coordinator.IndexCache = stamp != default ? BuildIndexState(entries, stamp) : null;
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _coordinator.IndexCache = null; AppLog.Warn(LogCategory, failureMessage, ex); error = ex; return false; }
    }

    private static LibraryIndexState BuildIndexState(List<LibraryEntry> entries, FileStamp stamp)
    {
        var byId = new Dictionary<string, int>(entries.Count, StringComparer.Ordinal);
        for (int i = 0; i < entries.Count; i++)
        {
            byId.TryAdd(entries[i].Id, i);
        }
        return new LibraryIndexState(entries, byId, stamp);
    }

    private static bool IsValidEntry([NotNullWhen(true)] LibraryEntry? entry)
        => entry is not null && !string.IsNullOrWhiteSpace(entry.Id) && !string.IsNullOrWhiteSpace(entry.FileName)
            && double.IsFinite(entry.DurationMs) && entry.DurationMs >= 0.0 && entry.TrackCount >= 0 && entry.NoteCount >= 0
            && (!entry.BestScore.HasValue || (double.IsFinite(entry.BestScore.Value) && entry.BestScore.Value is >= 0.0 and <= 100.0))
            && (!entry.SplitPoint.HasValue || entry.SplitPoint.Value is >= 0 and <= 127)
            && (!entry.AutoFingeringHandSize.HasValue || Enum.IsDefined(entry.AutoFingeringHandSize.Value))
            && (!entry.AutoFingeringDepth.HasValue || entry.AutoFingeringDepth.Value == 0 || entry.AutoFingeringDepth.Value is >= AutoFingeringOptions.MinManualDepth and <= AutoFingeringOptions.MaxManualDepth)
            && (!entry.AutoFingeringNoteCount.HasValue || entry.AutoFingeringNoteCount.Value >= 0)
            && (entry.TrackHandOverrides is null || entry.TrackHandOverrides.All(static kvp => kvp.Key >= 0 && Enum.IsDefined(kvp.Value)))
            && Path.GetFileName(entry.FileName) is { Length: > 0 } safe && safe is not ("." or "..") && !string.IsNullOrWhiteSpace(safe);

    private string ResolveUniqueFileName(string sourceFilePath)
    {
        string ext = Path.GetExtension(sourceFilePath);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = ".mid";
        }
        string safeBase = SanitizeFileNamePart(Path.GetFileNameWithoutExtension(sourceFilePath));
        string candidate = $"{safeBase}{ext}";
        if (!File.Exists(Path.Combine(LibraryDirectory, candidate)))
        {
            return candidate;
        }
        for (int s = 2; ; s++)
        {
            candidate = string.Create(CultureInfo.InvariantCulture, $"{safeBase} ({s}){ext}");
            if (!File.Exists(Path.Combine(LibraryDirectory, candidate)))
            {
                return candidate;
            }
        }
    }

    private static string SanitizeFileNamePart(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return "untitled";
        }
        char[] invalid = Path.GetInvalidFileNameChars(), buf = rawName.Trim().ToCharArray();
        for (int i = 0; i < buf.Length; i++)
        {
            if (Array.IndexOf(invalid, buf[i]) >= 0)
            {
                buf[i] = '_';
            }
        }
        string sanitized = new string(buf).Trim(' ', '.');
        return string.IsNullOrEmpty(sanitized) ? "untitled" : sanitized;
    }

    private sealed record LibraryIndexState(List<LibraryEntry> Entries, Dictionary<string, int> IndexById, FileStamp Stamp);
}
