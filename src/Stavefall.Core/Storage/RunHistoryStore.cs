using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Models;

namespace Stavefall.Core.Storage;

/// <summary>Persists completed <see cref="PracticeRunResult"/> records as JSON and updates linked <see cref="LibraryService"/> stats.</summary>
public sealed class RunHistoryStore
{
    private const string RunsFileName = "runs.json", LogCategory = "RunHistory";
    private readonly string _historyDirectory, _runsFilePath;
    private readonly StoragePathCoordinator _coordinator;
    private readonly LibraryService? _libraryService;
    private readonly Lock _pendingLock = new();
    private readonly List<PendingRunEntry> _pendingRuns = [], _coalescedQueue = [];
    private bool _coalescedFlushScheduled;

    /// <summary>Initializes a new instance of <see cref="RunHistoryStore"/>.</summary>
    public RunHistoryStore(string? historyDirectory = null, LibraryService? libraryService = null)
    {
        _historyDirectory = string.IsNullOrWhiteSpace(historyDirectory) ? Path.Combine(StoragePathResolver.ResolveDefaultAppDataDirectory(), "History") : Path.GetFullPath(historyDirectory);
        _runsFilePath = Path.Combine(_historyDirectory, RunsFileName);
        _coordinator = StoragePathCoordinator.ForPath(_runsFilePath);
        _libraryService = libraryService;
    }

    /// <summary>Gets the directory containing <c>runs.json</c>.</summary>
    public string HistoryDirectory => _historyDirectory;
    /// <summary>Gets the full path to <c>runs.json</c>.</summary>
    public string RunsFilePath => _runsFilePath;
    /// <summary>Gets the most recent corrupt-file recovery notice recorded for <c>runs.json</c>, if any.</summary>
    public StorageRecoveryNotice? LastRecoveryNotice => _coordinator.LastRecoveryNotice;
    /// <summary>Clears <see cref="LastRecoveryNotice"/> after the UI has acknowledged it.</summary>
    public void ClearRecoveryNotice() => _coordinator.LastRecoveryNotice = null;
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
        if (drained && PendingRunCount > 0)
        {
            TimeSpan beforePending = ComputeRemainingTimeout(timeout, start);
            if (beforePending == Timeout.InfiniteTimeSpan)
            {
                PersistPendingAfterFlush();
            }
            else if (beforePending > TimeSpan.Zero)
            {
                Task<bool> retryTask = _coordinator.EnqueueAsync(() => TryPersistPendingCore(asyncLibraryUpdate: false));
                if (!retryTask.Wait(beforePending))
                {
                    drained = false;
                }
            }
            else
            {
                drained = false;
            }
        }
        TimeSpan remaining = ComputeRemainingTimeout(timeout, start);
        bool ok = drained && (_libraryService is null || _libraryService.Flush(remaining)) && PendingRunCount == 0;
        if (!ok)
        {
            AppLog.Error(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Bounded flush incomplete (drained={drained}, pendingRuns={PendingRunCount})."));
        }
        return ok;
    }

    private static TimeSpan ComputeRemainingTimeout(TimeSpan timeout, long startTickMs)
        => timeout == Timeout.InfiniteTimeSpan
            ? timeout
            : TimeSpan.FromMilliseconds(Math.Max(0L, (long)timeout.TotalMilliseconds - (Environment.TickCount64 - startTickMs)));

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
    public IReadOnlyList<PracticeRunResult> GetAll() => _coordinator.ExecuteSync(this, static s => s.LoadEffectiveState().ReadOnlyRuns);
    /// <summary>Asynchronously returns all persisted practice runs ordered chronologically ascending.</summary>
    public Task<IReadOnlyList<PracticeRunResult>> GetAllAsync(CancellationToken cancellationToken = default) => _coordinator.EnqueueAsync<IReadOnlyList<PracticeRunResult>>(() => LoadEffectiveState().ReadOnlyRuns, cancellationToken);
    /// <summary>Returns all persisted runs for <paramref name="songId"/> ordered chronologically ascending.</summary>
    public IReadOnlyList<PracticeRunResult> GetBySong(string songId) => string.IsNullOrWhiteSpace(songId) ? [] : _coordinator.ExecuteSync((this, songId), static x => x.Item1.LoadEffectiveState().BySong.GetValueOrDefault(x.songId) ?? (IReadOnlyList<PracticeRunResult>)[]);
    /// <summary>Asynchronously returns all persisted runs for <paramref name="songId"/> ordered chronologically ascending.</summary>
    public Task<IReadOnlyList<PracticeRunResult>> GetBySongAsync(string songId, CancellationToken cancellationToken = default) => string.IsNullOrWhiteSpace(songId) ? Task.FromResult<IReadOnlyList<PracticeRunResult>>([]) : _coordinator.EnqueueAsync<IReadOnlyList<PracticeRunResult>>(() => LoadEffectiveState().BySong.GetValueOrDefault(songId) ?? (IReadOnlyList<PracticeRunResult>)[], cancellationToken);
    /// <summary>Returns the highest recorded <see cref="PracticeRunResult.AccuracyPercent"/> for <paramref name="songId"/>.</summary>
    public double? GetBestScoreForSong(string songId) => string.IsNullOrWhiteSpace(songId) ? null : _coordinator.ExecuteSync((this, songId), static x => x.Item1.LoadEffectiveState().BestScoreBySong.TryGetValue(x.songId, out double b) ? b : (double?)null);
    /// <summary>Removes all recorded runs belonging to <paramref name="songId"/>.</summary>
    public int RemoveRunsForSong(string songId) => string.IsNullOrWhiteSpace(songId) ? 0 : _coordinator.ExecuteSync((this, songId), static x => x.Item1.RemoveRunsForSongCore(x.songId));

    /// <summary>Clears all persisted run history records.</summary>
    public void Clear() => _coordinator.ExecuteSync(() =>
    {
        lock (_pendingLock)
        {
            _pendingRuns.Clear();
            _coalescedQueue.Clear();
            _coalescedFlushScheduled = false;
        }
        AtomicFileHelper.DeleteWithRetry(_runsFilePath);
        _coordinator.IndexCache = null;
    });

    private bool NeedsLibraryUpdate(PracticeRunResult run) => _libraryService is not null && run.Mode != PracticeMode.Listen && run.TotalExpectedNotes > 0;

    private void PersistPendingAfterFlush()
    {
        if (PendingRunCount > 0 && !_coordinator.ExecuteSync(() => TryPersistPendingCore(asyncLibraryUpdate: false)))
        {
            AppLog.Error(LogCategory, string.Create(CultureInfo.InvariantCulture, $"{PendingRunCount} recorded run(s) could not be written to runs.json yet (file locked or inaccessible)."));
        }
    }

    private static PracticeRunResult ValidateAndNormalizeRun(PracticeRunResult run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return string.IsNullOrWhiteSpace(run.SongId) ? throw new ArgumentException("Run SongId cannot be empty.", nameof(run)) : NormalizeRun(run);
    }

    private void FlushCoalescedBatchCore()
    {
        List<PendingRunEntry> drained = DrainAllQueued();
        if (drained.Count > 0 && !TryPersistEntries(drained, true, drained.Count, out _))
        {
            AppLog.Error(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Writing runs.json failed; {drained.Count} run(s) queued in memory ({PendingRunCount} pending)."));
        }
    }

    private bool PersistRunCore(PracticeRunResult normalized, bool needsCurrentLib)
    {
        List<PendingRunEntry> entries = DrainAllQueued();
        int priorCount = entries.Count;
        entries.Add(new PendingRunEntry(normalized, needsCurrentLib));
        if (!TryPersistEntries(entries, false, priorCount, out _))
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
        bool ok = TryPersistEntries(drained, asyncLibraryUpdate, drained.Count, out _);
        if (ok)
        {
            AppLog.Info(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Persisted {drained.Count} previously queued run(s) to runs.json."));
        }
        else
        {
            AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Retrying persistence of {drained.Count} queued run(s) failed."));
        }
        return ok;
    }

    private bool TryPersistEntries(List<PendingRunEntry> entries, bool asyncLibraryUpdate, int propagateCount, out RunHistoryIndexState? saved)
    {
        saved = null;
        if (!TryLoadIndex(out RunHistoryIndexState state))
        {
            RequeuePending(entries);
            return false;
        }
        var working = new List<PracticeRunResult>(state.SortedRuns);
        AppendMissing(working, entries, state.RunIds);
        try
        {
            saved = SaveAndCacheRuns(working);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _coordinator.IndexCache = null;
            RequeuePending(entries);
            AppLog.Warn(LogCategory, "Saving runs.json failed.", ex);
            return false;
        }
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
            if (_pendingRuns.Count == 0 && _coalescedQueue.Count == 0)
            {
                return [];
            }
            var drained = new List<PendingRunEntry>(_pendingRuns.Count + _coalescedQueue.Count);
            drained.AddRange(_pendingRuns);
            drained.AddRange(_coalescedQueue);
            _pendingRuns.Clear();
            _coalescedQueue.Clear();
            _coalescedFlushScheduled = false;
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

    private RunHistoryIndexState LoadEffectiveState()
    {
        if (!TryLoadIndex(out RunHistoryIndexState loaded))
        {
            List<PracticeRunResult> pending;
            lock (_pendingLock)
            {
                pending = new List<PracticeRunResult>(_pendingRuns.Count + _coalescedQueue.Count);
                for (int i = 0; i < _pendingRuns.Count; i++)
                {
                    pending.Add(_pendingRuns[i].Run);
                }
                for (int i = 0; i < _coalescedQueue.Count; i++)
                {
                    pending.Add(_coalescedQueue[i].Run);
                }
            }
            return BuildIndexState(pending, default);
        }

        List<PendingRunEntry> drained = DrainAllQueued();
        if (drained.Count == 0)
        {
            return loaded;
        }
        var working = new List<PracticeRunResult>(loaded.SortedRuns);
        AppendMissing(working, drained, loaded.RunIds);
        try
        {
            loaded = SaveAndCacheRuns(working);
            PropagateLibraryUpdates(drained, drained.Count, false);
            AppLog.Info(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Persisted {drained.Count} previously queued run(s) to runs.json."));
            return loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _coordinator.IndexCache = null;
            RequeuePending(drained);
            AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Retrying persistence of {drained.Count} queued run(s) failed."), ex);
            return BuildIndexState(working, default);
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

        List<PendingRunEntry> remaining = DrainAllQueued();
        var working = new List<PracticeRunResult>(state.SortedRuns);
        if (remaining.Count > 0)
        {
            AppendMissing(working, remaining, state.RunIds);
        }
        int removed = working.RemoveAll(r => string.Equals(r.SongId, songId, StringComparison.Ordinal));
        if (removed > 0 || remaining.Count > 0)
        {
            try
            {
                _ = SaveAndCacheRuns(working);
                PropagateLibraryUpdates(remaining, remaining.Count, false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _coordinator.IndexCache = null;
                if (remaining.Count > 0)
                {
                    RequeuePending(remaining);
                }
                AppLog.Warn(LogCategory, $"Removing runs for song '{songId}' failed; history left unchanged.", ex);
                return removedPending;
            }
        }
        return removed + removedPending;
    }

    private bool TryLoadIndex(out RunHistoryIndexState state)
        => JsonIndexStore.TryLoadCachedList(
            _coordinator, _runsFilePath, requireReadHandleProbe: true,
            StavefallJsonContext.Default.ListPracticeRunResult, StavefallJsonContext.Default.IReadOnlyListPracticeRunResult,
            IsValidRun, NormalizeRun, BuildIndexState, static s => s.Stamp,
            LogCategory, "runs.json could not be accessed after retries; existing history left untouched.", out state);

    private RunHistoryIndexState SaveAndCacheRuns(List<PracticeRunResult> runs)
    {
        JsonIndexStore.SaveList(_runsFilePath, runs, StavefallJsonContext.Default.IReadOnlyListPracticeRunResult, out FileStamp stamp);
        RunHistoryIndexState state = BuildIndexState(runs, stamp);
        _coordinator.IndexCache = stamp != default ? state : null;
        return state;
    }

    private static void AppendMissing(List<PracticeRunResult> target, List<PendingRunEntry> additions, HashSet<string> existingIds)
    {
        var seen = new HashSet<string>(existingIds, StringComparer.Ordinal);
        for (int i = 0; i < additions.Count; i++)
        {
            if (seen.Add(additions[i].Run.Id))
            {
                target.Add(additions[i].Run);
            }
        }
    }

    private static RunHistoryIndexState BuildIndexState(List<PracticeRunResult> runs, FileStamp stamp)
    {
        runs.Sort(static (a, b) => a.CompletedUtc.CompareTo(b.CompletedUtc) is int cmp && cmp != 0 ? cmp : string.CompareOrdinal(a.Id, b.Id));
        var bySongMut = new Dictionary<string, List<PracticeRunResult>>(StringComparer.Ordinal);
        var bestBySong = new Dictionary<string, double>(StringComparer.Ordinal);
        var runIds = new HashSet<string>(runs.Count, StringComparer.Ordinal);
        for (int i = 0; i < runs.Count; i++)
        {
            PracticeRunResult r = runs[i];
            runIds.Add(r.Id);
            if (!bySongMut.TryGetValue(r.SongId, out List<PracticeRunResult>? songRuns))
            {
                bySongMut[r.SongId] = songRuns = [];
            }
            songRuns.Add(r);
            if (!bestBySong.TryGetValue(r.SongId, out double best) || r.AccuracyPercent > best)
            {
                bestBySong[r.SongId] = r.AccuracyPercent;
            }
        }
        var bySong = new Dictionary<string, ReadOnlyCollection<PracticeRunResult>>(bySongMut.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, List<PracticeRunResult>> kvp in bySongMut)
        {
            bySong[kvp.Key] = new ReadOnlyCollection<PracticeRunResult>(kvp.Value);
        }
        return new RunHistoryIndexState(runs, new ReadOnlyCollection<PracticeRunResult>(runs), bySong, bestBySong, runIds, stamp);
    }

    internal static bool IsValidRun([NotNullWhen(true)] PracticeRunResult? r)
        => r is not null && !string.IsNullOrWhiteSpace(r.Id) && !string.IsNullOrWhiteSpace(r.SongId)
            && Enum.IsDefined(r.Mode) && Enum.IsDefined(r.Hand) && double.IsFinite(r.AccuracyPercent)
            && r.TotalExpectedNotes >= 0 && r.PerfectCount >= 0 && r.GoodCount >= 0 && r.OkCount >= 0
            && r.MissCount >= 0 && r.WrongNoteCount >= 0 && r.MaxCombo >= 0;

    private static PracticeRunResult NormalizeRun(PracticeRunResult run)
    {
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
            CompletedUtc = run.CompletedUtc.Kind switch
            {
                DateTimeKind.Utc => run.CompletedUtc,
                DateTimeKind.Local => run.CompletedUtc.ToUniversalTime(),
                _ => DateTime.SpecifyKind(run.CompletedUtc, DateTimeKind.Utc)
            },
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

    private readonly record struct PendingRunEntry(PracticeRunResult Run, bool NeedsLibraryUpdate);
    private sealed record RunHistoryIndexState(
        List<PracticeRunResult> SortedRuns, ReadOnlyCollection<PracticeRunResult> ReadOnlyRuns,
        Dictionary<string, ReadOnlyCollection<PracticeRunResult>> BySong, Dictionary<string, double> BestScoreBySong,
        HashSet<string> RunIds, FileStamp Stamp);
}
