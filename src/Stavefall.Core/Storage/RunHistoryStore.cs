using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Models;

namespace Stavefall.Core.Storage;

/// <summary>Persists completed <see cref="PracticeRunResult"/> records as JSON and updates linked <see cref="LibraryService"/> stats.</summary>
public sealed class RunHistoryStore
{
    private const string RunsFileName = "runs.json", LogCategory = "RunHistory";
    private readonly StoragePathCoordinator _coordinator;
    private readonly LibraryService? _libraryService;
    private readonly Lock _pendingLock = new();
    private readonly List<PendingRunEntry> _pendingRuns = [], _coalescedQueue = [];
    private bool _coalescedFlushScheduled;

    /// <summary>Initializes a new instance of <see cref="RunHistoryStore"/>.</summary>
    public RunHistoryStore(string? historyDirectory = null, LibraryService? libraryService = null)
    {
        HistoryDirectory = string.IsNullOrWhiteSpace(historyDirectory) ? Path.Combine(StoragePathResolver.ResolveDefaultAppDataDirectory(), "History") : Path.GetFullPath(historyDirectory);
        RunsFilePath = Path.Combine(HistoryDirectory, RunsFileName);
        _coordinator = StoragePathCoordinator.ForPath(RunsFilePath);
        _libraryService = libraryService;
    }

    /// <summary>Gets the directory containing <c>runs.json</c>.</summary>
    public string HistoryDirectory
    {
        get;
    }
    /// <summary>Gets the full path to <c>runs.json</c>.</summary>
    public string RunsFilePath
    {
        get;
    }
    internal bool HasLibraryService => _libraryService is not null;
    /// <summary>Gets the number of recorded runs queued in memory after a transient file lock.</summary>
    public int PendingRunCount
    {
        get
        {
            lock (_pendingLock)
            {
                return _pendingRuns.Count;
            }
        }
    }

    /// <summary>Normalizes, appends, and atomically persists a practice run result.</summary>
    public PracticeRunResult RecordRun(PracticeRunResult run)
    {
        PracticeRunResult normalized = ValidateAndNormalizeRun(run);
        bool needsLib = NeedsLibraryUpdate(normalized);
        if (_coordinator.ExecuteSync(() => PersistRunCore(normalized, needsLib)) && needsLib)
        {
            _libraryService!.UpdatePracticeStats(normalized.SongId, normalized.CompletedUtc, normalized.AccuracyPercent);
        }

        return normalized;
    }

    /// <summary>Normalizes <paramref name="run"/> synchronously and queues a coalesced background write.</summary>
    public PracticeRunResult EnqueueRecordRun(PracticeRunResult run)
    {
        PracticeRunResult normalized = ValidateAndNormalizeRun(run);
        lock (_pendingLock)
        {
            _coalescedQueue.Add(new PendingRunEntry(normalized, NeedsLibraryUpdate(normalized)));
            if (!_coalescedFlushScheduled)
            {
                _coalescedFlushScheduled = true;
                _coordinator.EnqueueFireAndForget(FlushCoalescedBatchCore);
            }
        }

        return normalized;
    }

    /// <summary>Asynchronously records a completed practice run and updates linked library statistics when applicable.</summary>
    public async Task<PracticeRunResult> RecordRunAsync(PracticeRunResult run, CancellationToken cancellationToken = default)
    {
        PracticeRunResult normalized = ValidateAndNormalizeRun(run);
        bool needsLib = NeedsLibraryUpdate(normalized);
        if (await _coordinator.EnqueueAsync(() => PersistRunCore(normalized, needsLib), cancellationToken).ConfigureAwait(false) && needsLib)
        {
            await _libraryService!.UpdatePracticeStatsAsync(normalized.SongId, normalized.CompletedUtc, normalized.AccuracyPercent, cancellationToken).ConfigureAwait(false);
        }

        return normalized;
    }

    /// <summary>Blocks until all queued writes and deferred pending runs persist and linked library updates complete.</summary>
    public void Flush()
    {
        _coordinator.Flush();
        PersistPendingAfterFlush();
        _libraryService?.Flush();
    }

    /// <summary>Bounded variant of <see cref="Flush()"/> suitable for application shutdown.</summary>
    public bool Flush(TimeSpan timeout)
    {
        long start = Environment.TickCount64;
        bool drained = _coordinator.Flush(timeout);
        if (drained)
        {
            PersistPendingAfterFlush();
        }
        bool libDrained = _libraryService is null || _libraryService.Flush(RemainingTimeout(timeout, start));
        bool ok = drained && libDrained && PendingRunCount == 0;
        if (!ok)
        {
            AppLog.Error(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Bounded flush incomplete (drained={drained}, libraryDrained={libDrained}, pendingRuns={PendingRunCount})."));
        }
        return ok;
    }

    /// <summary>Asynchronously waits until all previously queued writes complete.</summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        await _coordinator.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (PendingRunCount > 0)
        {
            _ = await _coordinator.EnqueueAsync(() => TryPersistPendingCore(asyncLibraryUpdate: false), cancellationToken).ConfigureAwait(false);
        }
        if (_libraryService is not null)
        {
            await _libraryService.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Returns all persisted practice runs ordered chronologically ascending.</summary>
    public IReadOnlyList<PracticeRunResult> GetAll() => _coordinator.ExecuteSync(GetAllCore);
    /// <summary>Asynchronously returns all persisted practice runs ordered chronologically ascending.</summary>
    public async Task<IReadOnlyList<PracticeRunResult>> GetAllAsync(CancellationToken cancellationToken = default) => await _coordinator.EnqueueAsync(GetAllCore, cancellationToken).ConfigureAwait(false);
    /// <summary>Returns all persisted runs for <paramref name="songId"/> ordered chronologically ascending.</summary>
    public IReadOnlyList<PracticeRunResult> GetBySong(string songId) => string.IsNullOrWhiteSpace(songId) ? [] : _coordinator.ExecuteSync(() => GetBySongCore(songId));
    /// <summary>Asynchronously returns all persisted runs for <paramref name="songId"/> ordered chronologically ascending.</summary>
    public async Task<IReadOnlyList<PracticeRunResult>> GetBySongAsync(string songId, CancellationToken cancellationToken = default) => string.IsNullOrWhiteSpace(songId) ? [] : await _coordinator.EnqueueAsync(() => GetBySongCore(songId), cancellationToken).ConfigureAwait(false);
    /// <summary>Returns the highest recorded <see cref="PracticeRunResult.AccuracyPercent"/> for <paramref name="songId"/>.</summary>
    public double? GetBestScoreForSong(string songId) => string.IsNullOrWhiteSpace(songId) ? null : _coordinator.ExecuteSync(() => GetBestScoreForSongCore(songId));
    /// <summary>Removes all recorded runs belonging to <paramref name="songId"/>.</summary>
    public int RemoveRunsForSong(string songId) => string.IsNullOrWhiteSpace(songId) ? 0 : _coordinator.ExecuteSync(() => RemoveRunsForSongCore(songId));

    /// <summary>Clears all persisted run history records.</summary>
    public void Clear()
    {
        _coordinator.ExecuteSync(() =>
        {
            lock (_pendingLock)
            {
                _pendingRuns.Clear();
                _coalescedQueue.Clear();
                _coalescedFlushScheduled = false;
            }
            AtomicFileHelper.DeleteWithRetry(RunsFilePath);
            _coordinator.IndexCache = null;
        });
    }

    private bool NeedsLibraryUpdate(PracticeRunResult run) => _libraryService is not null && run.Mode != PracticeMode.Listen && run.TotalExpectedNotes > 0;

    private void PersistPendingAfterFlush()
    {
        if (PendingRunCount > 0 && !_coordinator.ExecuteSync(() => TryPersistPendingCore(asyncLibraryUpdate: false)))
        {
            AppLog.Error(LogCategory, string.Create(CultureInfo.InvariantCulture, $"{PendingRunCount} recorded run(s) could not be written to runs.json yet (file locked or inaccessible)."));
        }
    }

    private static TimeSpan RemainingTimeout(TimeSpan timeout, long startTicks)
        => timeout == Timeout.InfiniteTimeSpan ? timeout : TimeSpan.FromMilliseconds(Math.Max(0L, (long)timeout.TotalMilliseconds - (Environment.TickCount64 - startTicks)));

    private static PracticeRunResult ValidateAndNormalizeRun(PracticeRunResult run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (string.IsNullOrWhiteSpace(run.SongId))
        {
            throw new ArgumentException("Run SongId cannot be empty.", nameof(run));
        }
        return NormalizeRun(run);
    }

    private void FlushCoalescedBatchCore()
    {
        List<PendingRunEntry> drained = DrainAllQueued();
        if (drained.Count > 0 && !TryPersistEntries(drained, true, drained.Count))
        {
            AppLog.Error(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Writing runs.json failed; {drained.Count} run(s) queued in memory ({PendingRunCount} pending)."));
        }
    }

    private bool PersistRunCore(PracticeRunResult normalized, bool needsCurrentLib)
    {
        List<PendingRunEntry> entries = DrainAllQueued();
        int priorCount = entries.Count;
        entries.Add(new PendingRunEntry(normalized, needsCurrentLib));
        if (!TryPersistEntries(entries, false, priorCount))
        {
            AppLog.Error(LogCategory, string.Create(CultureInfo.InvariantCulture, $"runs.json is locked or unreadable; run '{normalized.Id}' is queued in memory ({PendingRunCount} pending)."));
            return false;
        }

        return true;
    }

    private bool TryPersistPendingCore(bool asyncLibraryUpdate)
    {
        List<PendingRunEntry> drained = DrainAllQueued();
        if (drained.Count == 0)
        {
            return true;
        }
        if (TryPersistEntries(drained, asyncLibraryUpdate, drained.Count))
        {
            AppLog.Info(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Persisted {drained.Count} previously queued run(s) to runs.json."));
            return true;
        }
        AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Retrying persistence of {drained.Count} queued run(s) failed."));
        return false;
    }

    private bool TryPersistEntries(List<PendingRunEntry> entries, bool asyncLibraryUpdate, int propagateCount)
    {
        if (!TryLoadIndex(out RunHistoryIndexState state))
        {
            RequeuePending(entries);
            return false;
        }
        var working = new List<PracticeRunResult>(state.SortedRuns);
        AppendMissing(working, entries, state.RunIds);
        try
        {
            _ = SaveAndCacheRuns(working);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _coordinator.IndexCache = null; RequeuePending(entries); AppLog.Warn(LogCategory, "Saving runs.json failed.", ex); return false; }

        PropagateLibraryUpdates(entries, propagateCount, asyncLibraryUpdate);
        return true;
    }

    private void PropagateLibraryUpdates(List<PendingRunEntry> entries, int count, bool asyncLibraryUpdate)
    {
        if (_libraryService is null || count <= 0)
        {
            return;
        }
        Dictionary<string, (DateTime Utc, double Best)>? bySong = null;
        for (int i = 0; i < count; i++)
        {
            if (!entries[i].NeedsLibraryUpdate)
            {
                continue;
            }
            PracticeRunResult r = entries[i].Run;
            bySong ??= new Dictionary<string, (DateTime, double)>(StringComparer.Ordinal);
            bySong[r.SongId] = bySong.TryGetValue(r.SongId, out (DateTime Utc, double Best) agg)
                ? (r.CompletedUtc > agg.Utc ? r.CompletedUtc : agg.Utc, Math.Max(agg.Best, r.AccuracyPercent))
                : (r.CompletedUtc, r.AccuracyPercent);
        }

        if (bySong is null)
        {
            return;
        }
        foreach (KeyValuePair<string, (DateTime Utc, double Best)> kvp in bySong)
        {
            if (asyncLibraryUpdate)
            {
                _libraryService.EnqueueUpdatePracticeStats(kvp.Key, kvp.Value.Utc, kvp.Value.Best);
            }
            else
            {
                _ = _libraryService.UpdatePracticeStats(kvp.Key, kvp.Value.Utc, kvp.Value.Best);
            }
        }
    }

    private List<PendingRunEntry> DrainAllQueued()
    {
        lock (_pendingLock)
        {
            var drained = new List<PendingRunEntry>(_pendingRuns.Count + _coalescedQueue.Count);
            drained.AddRange(_pendingRuns);
            _pendingRuns.Clear();
            if (_coalescedQueue.Count > 0)
            {
                drained.AddRange(_coalescedQueue);
                _coalescedQueue.Clear();
                _coalescedFlushScheduled = false;
            }
            return drained;
        }
    }

    private void RequeuePending(List<PendingRunEntry> entries)
    {
        lock (_pendingLock)
        {
            _pendingRuns.InsertRange(0, entries);
        }
    }

    private bool TryLoadForQuery(out RunHistoryIndexState? state)
    {
        if (!TryLoadIndex(out RunHistoryIndexState loaded))
        {
            state = null;
            return false;
        }
        List<PendingRunEntry> drained = DrainAllQueued();
        if (drained.Count > 0)
        {
            var working = new List<PracticeRunResult>(loaded.SortedRuns);
            AppendMissing(working, drained, loaded.RunIds);
            try
            {
                loaded = SaveAndCacheRuns(working);
                PropagateLibraryUpdates(drained, drained.Count, false);
                AppLog.Info(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Persisted {drained.Count} previously queued run(s) to runs.json."));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _coordinator.IndexCache = null;
                RequeuePending(drained);
                AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Retrying persistence of {drained.Count} queued run(s) failed."), ex);
                loaded = BuildIndexState(working, default);
            }
        }

        state = loaded;
        return true;
    }

    private List<PracticeRunResult> GetAllCore()
    {
        if (TryLoadForQuery(out RunHistoryIndexState? state))
        {
            return new List<PracticeRunResult>(state!.SortedRuns);
        }
        List<PracticeRunResult> pending = SnapshotPendingOnly();
        pending.Sort(CompareByCompletedUtc);
        return pending;
    }

    private List<PracticeRunResult> GetBySongCore(string songId)
    {
        if (TryLoadForQuery(out RunHistoryIndexState? state))
        {
            return state!.BySong.TryGetValue(songId, out List<PracticeRunResult>? list) ? new List<PracticeRunResult>(list) : [];
        }
        List<PracticeRunResult> filtered = SnapshotPendingOnly().Where(r => string.Equals(r.SongId, songId, StringComparison.Ordinal)).ToList();
        filtered.Sort(CompareByCompletedUtc);
        return filtered;
    }

    private double? GetBestScoreForSongCore(string songId)
    {
        if (TryLoadForQuery(out RunHistoryIndexState? state))
        {
            return state!.BestScoreBySong.TryGetValue(songId, out double best) ? best : null;
        }
        double? bestPending = null;
        foreach (PracticeRunResult r in SnapshotPendingOnly())
        {
            if (string.Equals(r.SongId, songId, StringComparison.Ordinal) && (!bestPending.HasValue || r.AccuracyPercent > bestPending.Value))
            {
                bestPending = r.AccuracyPercent;
            }
        }
        return bestPending;
    }

    private List<PracticeRunResult> SnapshotPendingOnly()
    {
        lock (_pendingLock)
        {
            var list = new List<PracticeRunResult>(_pendingRuns.Count + _coalescedQueue.Count);
            for (int i = 0; i < _pendingRuns.Count; i++)
            {
                list.Add(_pendingRuns[i].Run);
            }
            for (int i = 0; i < _coalescedQueue.Count; i++)
            {
                list.Add(_coalescedQueue[i].Run);
            }
            return list;
        }
    }

    private int RemoveRunsForSongCore(string songId)
    {
        int removedPending;
        lock (_pendingLock)
        {
            removedPending = _pendingRuns.RemoveAll(e => string.Equals(e.Run.SongId, songId, StringComparison.Ordinal))
                + _coalescedQueue.RemoveAll(e => string.Equals(e.Run.SongId, songId, StringComparison.Ordinal));
        }
        if (!TryLoadIndex(out RunHistoryIndexState state))
        {
            _coordinator.IndexCache = null;
            return removedPending;
        }

        List<PendingRunEntry> remainingPending = DrainAllQueued();
        var working = new List<PracticeRunResult>(state.SortedRuns);
        if (remainingPending.Count > 0)
        {
            AppendMissing(working, remainingPending, state.RunIds);
        }

        int removed = working.RemoveAll(r => string.Equals(r.SongId, songId, StringComparison.Ordinal));
        if (removed > 0 || remainingPending.Count > 0)
        {
            try
            {
                _ = SaveAndCacheRuns(working);
                if (remainingPending.Count > 0)
                {
                    PropagateLibraryUpdates(remainingPending, remainingPending.Count, asyncLibraryUpdate: false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _coordinator.IndexCache = null;
                if (remainingPending.Count > 0)
                {
                    RequeuePending(remainingPending);
                }
                AppLog.Warn(LogCategory, $"Removing runs for song '{songId}' failed; history left unchanged.", ex);
                return removedPending;
            }
        }

        return removed + removedPending;
    }

    private bool TryLoadIndex(out RunHistoryIndexState state)
    {
        if (!JsonIndexStore.TryProbeStamp(RunsFilePath, out FileStamp stamp))
        {
            AppLog.Warn(LogCategory, "runs.json could not be accessed after retries; existing history left untouched.");
            state = null!;
            return false;
        }
        if (_coordinator.IndexCache is RunHistoryIndexState cached && cached.Stamp == stamp)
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

        if (!JsonIndexStore.LoadList(RunsFilePath, StavefallJsonContext.Default.ListPracticeRunResult, StavefallJsonContext.Default.IReadOnlyListPracticeRunResult, IsValidRun, NormalizeRun, LogCategory, out List<PracticeRunResult> runs, out FileStamp loadedStamp))
        {
            state = null!;
            return false;
        }

        state = BuildIndexState(runs, loadedStamp);
        if (loadedStamp != default)
        {
            _coordinator.IndexCache = state;
        }
        return true;
    }

    private RunHistoryIndexState SaveAndCacheRuns(List<PracticeRunResult> runs)
    {
        JsonIndexStore.SaveList(RunsFilePath, runs, StavefallJsonContext.Default.IReadOnlyListPracticeRunResult, out FileStamp stamp);
        RunHistoryIndexState state = BuildIndexState(runs, stamp);
        _coordinator.IndexCache = stamp != default ? state : null;
        return state;
    }

    private static void AppendMissing(List<PracticeRunResult> target, List<PendingRunEntry> additions, HashSet<string> existingIds)
    {
        var seenIds = new HashSet<string>(existingIds, StringComparer.Ordinal);
        for (int i = 0; i < additions.Count; i++)
        {
            PracticeRunResult r = additions[i].Run;
            if (seenIds.Add(r.Id))
            {
                target.Add(r);
            }
        }
    }

    private static RunHistoryIndexState BuildIndexState(List<PracticeRunResult> runs, FileStamp stamp)
    {
        runs.Sort(CompareByCompletedUtc);
        var bySong = new Dictionary<string, List<PracticeRunResult>>(StringComparer.Ordinal);
        var bestBySong = new Dictionary<string, double>(StringComparer.Ordinal);
        var runIds = new HashSet<string>(runs.Count, StringComparer.Ordinal);

        for (int i = 0; i < runs.Count; i++)
        {
            PracticeRunResult r = runs[i];
            runIds.Add(r.Id);
            if (!bySong.TryGetValue(r.SongId, out List<PracticeRunResult>? songRuns))
            {
                songRuns = [];
                bySong[r.SongId] = songRuns;
            }
            songRuns.Add(r);
            if (!bestBySong.TryGetValue(r.SongId, out double best) || r.AccuracyPercent > best)
            {
                bestBySong[r.SongId] = r.AccuracyPercent;
            }
        }

        return new RunHistoryIndexState(runs, bySong, bestBySong, runIds, stamp);
    }

    private static bool IsValidRun([NotNullWhen(true)] PracticeRunResult? run)
        => run is not null && !string.IsNullOrWhiteSpace(run.Id) && !string.IsNullOrWhiteSpace(run.SongId)
            && Enum.IsDefined(run.Mode) && Enum.IsDefined(run.Hand) && double.IsFinite(run.AccuracyPercent)
            && run.TotalExpectedNotes >= 0 && run.PerfectCount >= 0 && run.GoodCount >= 0 && run.OkCount >= 0
            && run.MissCount >= 0 && run.WrongNoteCount >= 0 && run.MaxCombo >= 0;

    private static PracticeRunResult NormalizeRun(PracticeRunResult run)
    {
        DateTime completedUtc = run.CompletedUtc.Kind switch
        {
            DateTimeKind.Utc => run.CompletedUtc,
            DateTimeKind.Local => run.CompletedUtc.ToUniversalTime(),
            _ => DateTime.SpecifyKind(run.CompletedUtc, DateTimeKind.Utc)
        };
        var mistakes = new Dictionary<int, int>();
        if (run.BarMistakeCounts is not null)
        {
            foreach (KeyValuePair<int, int> kvp in run.BarMistakeCounts)
            {
                if (kvp.Key > 0 && kvp.Value > 0)
                {
                    mistakes[kvp.Key] = kvp.Value;
                }
            }
        }
        return run with
        {
            Id = string.IsNullOrWhiteSpace(run.Id) ? Guid.NewGuid().ToString("N") : run.Id.Trim(),
            SongTitle = string.IsNullOrWhiteSpace(run.SongTitle) ? "Untitled" : run.SongTitle,
            CompletedUtc = completedUtc,
            TempoPercent = Math.Clamp(run.TempoPercent, 25, 150),
            AccuracyPercent = double.IsFinite(run.AccuracyPercent) ? Math.Clamp(run.AccuracyPercent, 0.0, 100.0) : 0.0,
            TotalExpectedNotes = Math.Max(0, run.TotalExpectedNotes),
            PerfectCount = Math.Max(0, run.PerfectCount),
            GoodCount = Math.Max(0, run.GoodCount),
            OkCount = Math.Max(0, run.OkCount),
            MissCount = Math.Max(0, run.MissCount),
            WrongNoteCount = Math.Max(0, run.WrongNoteCount),
            MaxCombo = Math.Max(0, run.MaxCombo),
            BarMistakeCounts = mistakes
        };
    }

    private static int CompareByCompletedUtc(PracticeRunResult a, PracticeRunResult b)
        => a.CompletedUtc.CompareTo(b.CompletedUtc) is int cmp && cmp != 0 ? cmp : string.CompareOrdinal(a.Id, b.Id);

    private readonly record struct PendingRunEntry(PracticeRunResult Run, bool NeedsLibraryUpdate);
    private sealed record RunHistoryIndexState(List<PracticeRunResult> SortedRuns, Dictionary<string, List<PracticeRunResult>> BySong, Dictionary<string, double> BestScoreBySong, HashSet<string> RunIds, FileStamp Stamp);
}
