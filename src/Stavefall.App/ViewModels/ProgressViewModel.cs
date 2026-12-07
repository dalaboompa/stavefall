using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stavefall.App.Localization;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;

namespace Stavefall.App.ViewModels;

/// <summary>Filter dropdown item representing either all songs or a single song in the Progress view.</summary>
public sealed record ProgressSongFilterItem(string? SongId, string DisplayName)
{
    /// <inheritdoc />
    public override string ToString() => DisplayName;
}

/// <summary>Display row representing a persisted practice run in the Progress history list.</summary>
public sealed class ProgressRunItemViewModel
{
    /// <summary>Initializes a new instance of <see cref="ProgressRunItemViewModel"/> from <paramref name="run"/>.</summary>
    public ProgressRunItemViewModel(PracticeRunResult run)
    {
        ArgumentNullException.ThrowIfNull(run);
        Run = run;
        DateText = run.CompletedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        SongTitle = run.SongTitle;
        ModeText = run.Mode switch
        {
            PracticeMode.PlayAlong => LocalizationService.GetString("ProgressModePlayAlong"),
            PracticeMode.Wait => LocalizationService.GetString("ProgressModeWaitMode"),
            PracticeMode.Listen => LocalizationService.GetString("ProgressModeListen"),
            _ => run.Mode.ToString()
        };
        HandText = PracticeHandDisplayConverter.Format(run.Hand);
        SectionText = run.IsLoop
            ? LocalizationService.Format("Summary_BarsRangeFormat", run.LoopStartBar ?? 1, run.LoopEndBar ?? 1)
            : LocalizationService.GetString("ProgressScopeFullSong");
        TempoText = string.Create(CultureInfo.CurrentCulture, $"{run.TempoPercent}%");
        AccuracyText = $"{run.AccuracyPercent.ToString("F1", CultureInfo.CurrentCulture)}%";
        DetailsText = LocalizationService.Format(
            "Progress_RunDetailsFormat",
            run.PerfectCount,
            run.GoodCount,
            run.OkCount,
            run.MissCount,
            run.WrongNoteCount,
            run.MaxCombo);
    }

    /// <summary>Gets the underlying run result.</summary>
    public PracticeRunResult Run
    {
        get;
    }
    /// <summary>Gets the formatted local completion date/time.</summary>
    public string DateText
    {
        get;
    }
    /// <summary>Gets the song title.</summary>
    public string SongTitle
    {
        get;
    }
    /// <summary>Gets the practice mode label.</summary>
    public string ModeText
    {
        get;
    }
    /// <summary>Gets the practice hand label.</summary>
    public string HandText
    {
        get;
    }
    /// <summary>Gets the practiced section label.</summary>
    public string SectionText
    {
        get;
    }
    /// <summary>Gets the formatted tempo percentage.</summary>
    public string TempoText
    {
        get;
    }
    /// <summary>Gets the formatted accuracy percentage.</summary>
    public string AccuracyText
    {
        get;
    }
    /// <summary>Gets the formatted grade counts, wrong notes, and max combo summary.</summary>
    public string DetailsText
    {
        get;
    }
}

/// <summary>View model for the Progress workspace, providing song filtering, KPI summaries, chart series, and run history.</summary>
public sealed partial class ProgressViewModel : ObservableObject, IDisposable
{
    private readonly RunHistoryStore _runHistoryStore;
    private readonly LibraryService _libraryService;
    private readonly BatchObservableCollection<ProgressSongFilterItem> _songFilters = [];
    private readonly BatchObservableCollection<ProgressRunItemViewModel> _runHistoryItems = [];
    private CtsSlot _loadCts;
    private int _loadVersion;
    private bool _suppressFilterApply;
    private volatile bool _disposed;

    /// <summary>Initializes a new instance of <see cref="ProgressViewModel"/>.</summary>
    public ProgressViewModel(RunHistoryStore runHistoryStore, LibraryService libraryService)
    {
        _runHistoryStore = runHistoryStore ?? throw new ArgumentNullException(nameof(runHistoryStore));
        _libraryService = libraryService ?? throw new ArgumentNullException(nameof(libraryService));
    }

    internal bool UseAsyncBackgroundWork
    {
        get; set;
    }

    /// <summary>Gets a value indicating whether initial history data has been loaded.</summary>
    public bool HasLoaded
    {
        get; private set;
    }

    /// <summary>Ensures progress data has been loaded at least once without forcing redundant reloads.</summary>
    public void EnsureLoaded()
    {
        if (!HasLoaded)
        {
            Refresh();
        }
    }

    /// <summary>Raised when filtered chart runs or best score change.</summary>
    public event Action? ChartDataChanged;

    /// <summary>Gets the available song filter choices.</summary>
    public ObservableCollection<ProgressSongFilterItem> SongFilters => _songFilters;
    /// <summary>Gets the filtered run history items ordered newest-first.</summary>
    public ObservableCollection<ProgressRunItemViewModel> RunHistoryItems => _runHistoryItems;
    /// <summary>Gets the filtered runs ordered chronologically (oldest-first) for charting.</summary>
    public IReadOnlyList<PracticeRunResult> ChronologicalRuns { get; private set; } = [];
    /// <summary>Gets the numeric best accuracy score for the active filter, if any runs exist.</summary>
    public double? BestScoreValue
    {
        get; private set;
    }

    /// <summary>Gets or sets the active song filter.</summary>
    [ObservableProperty] private ProgressSongFilterItem? _selectedSongFilter;
    /// <summary>Gets the formatted total runs KPI string.</summary>
    [ObservableProperty] private string _totalRunsText = "0";
    /// <summary>Gets the formatted best score KPI string.</summary>
    [ObservableProperty] private string _bestScoreText = "—";
    /// <summary>Gets the formatted latest score KPI string.</summary>
    [ObservableProperty] private string _latestScoreText = "—";
    /// <summary>Gets the formatted average score KPI string.</summary>
    [ObservableProperty] private string _averageScoreText = "—";
    /// <summary>Gets the formatted best combo KPI string.</summary>
    [ObservableProperty] private string _bestComboText = "—";
    /// <summary>Gets the localized best-accuracy benchmark label for the Accuracy Trend header.</summary>
    [ObservableProperty] private string _bestChartLabel = string.Empty;
    /// <summary>Gets a value indicating whether <see cref="BestChartLabel"/> should be shown in the Accuracy Trend header.</summary>
    [ObservableProperty] private bool _hasBestChartLabel;
    /// <summary>Gets a value indicating whether any runs match the active filter.</summary>
    [ObservableProperty] private bool _hasRuns;
    /// <summary>Gets the empty-state guidance message when no runs match.</summary>
    [ObservableProperty] private string _emptyStateText = LocalizationService.GetString("Progress_EmptyDefault");

    /// <summary>Refreshes localized labels and culture-formatted KPIs, run history rows, and chart series after a runtime language change.</summary>
    public void RefreshLocalizedStrings()
    {
        if (_disposed)
        {
            return;
        }
        if (HasLoaded)
        {
            string? selectedSongId = SelectedSongFilter?.SongId;
            if (UseAsyncBackgroundWork)
            {
                _ = RefreshAsync(selectedSongId);
            }
            else
            {
                RefreshCore(selectedSongId);
            }
        }
        else
        {
            EmptyStateText = LocalizationService.GetString("Progress_EmptyDefault");
            ChartDataChanged?.Invoke();
        }
    }

    /// <summary>Reloads songs and persisted run history from disk.</summary>
    [RelayCommand]
    public void Refresh(string? preferredSongId = null)
    {
        if (UseAsyncBackgroundWork)
        {
            _ = RefreshAsync(preferredSongId);
            return;
        }
        RefreshCore(preferredSongId ?? SelectedSongFilter?.SongId);
    }

    /// <summary>Asynchronously reloads songs and persisted run history off the UI thread.</summary>
    public Task RefreshAsync(string? preferredSongId = null, CancellationToken cancellationToken = default)
        => SelectSongAsync(preferredSongId ?? SelectedSongFilter?.SongId, cancellationToken);

    private void RefreshCore(string? targetSongId)
    {
        _loadCts.Cancel();
        _loadVersion++;
        HasLoaded = true;
        IReadOnlyList<LibraryEntry> libraryEntries = _libraryService.GetAll();
        IReadOnlyList<PracticeRunResult> allRuns = _runHistoryStore.GetAll();
        ApplySongFilters(BuildSongFilterItems(libraryEntries, allRuns), targetSongId);
        string? songId = SelectedSongFilter?.SongId;
        PublishRunSummary(ComputeRunSummary(FilterRunsBySong(allRuns, songId), songId));
    }

    /// <summary>Filters the Progress view to <paramref name="songId"/>.</summary>
    public void SelectSong(string? songId)
    {
        if (UseAsyncBackgroundWork)
        {
            _ = SelectSongAsync(songId);
            return;
        }
        RefreshCore(songId);
    }

    /// <summary>Asynchronously reloads and filters the Progress view to <paramref name="songId"/> off the UI thread.</summary>
    public async Task SelectSongAsync(string? songId, CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }
        CancellationTokenSource cts = _loadCts.Begin(cancellationToken, out CancellationToken ct);
        int version = ++_loadVersion;
        HasLoaded = true;
        try
        {
            if (_disposed)
            {
                cts.Cancel();
                return;
            }
            Task<IReadOnlyList<LibraryEntry>> libTask = _libraryService.GetAllAsync(ct);
            Task<IReadOnlyList<PracticeRunResult>> runsTask = _runHistoryStore.GetAllAsync(ct);
            await Task.WhenAll(libTask, runsTask).ConfigureAwait(true);

            IReadOnlyList<LibraryEntry> lib = libTask.Result;
            IReadOnlyList<PracticeRunResult> runs = runsTask.Result;
            (List<ProgressSongFilterItem> filters, ComputedRunSummary summary) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return (BuildSongFilterItems(lib, runs), ComputeRunSummary(FilterRunsBySong(runs, songId), songId));
            }, ct).ConfigureAwait(true);

            if (_disposed || ct.IsCancellationRequested || version != _loadVersion)
            {
                return;
            }
            ApplySongFilters(filters, songId);
            PublishRunSummary(summary);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ReportLoadFailure("Loading practice history", ex, version); }
        finally { _loadCts.Complete(cts); }
    }

    private void ReportLoadFailure(string operation, Exception exception, int version)
    {
        AppLog.Warn("Progress", $"{operation} failed; keeping the last displayed history.", exception);
        if (_disposed || version != _loadVersion || HasRuns)
        {
            return;
        }
        EmptyStateText = $"Practice history could not be loaded ({exception.Message}). Use Refresh to try again.";
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _loadCts.Cancel();
    }

    partial void OnSelectedSongFilterChanged(ProgressSongFilterItem? value)
    {
        if (_suppressFilterApply)
        {
            return;
        }
        if (UseAsyncBackgroundWork)
        {
            _ = ApplyFilterAsync(value?.SongId);
            return;
        }
        string? songId = value?.SongId;
        IReadOnlyList<PracticeRunResult> runs = string.IsNullOrWhiteSpace(songId) ? _runHistoryStore.GetAll() : _runHistoryStore.GetBySong(songId);
        PublishRunSummary(ComputeRunSummary(runs, songId));
    }

    private async Task ApplyFilterAsync(string? songId, CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }
        CancellationTokenSource cts = _loadCts.Begin(cancellationToken, out CancellationToken ct);
        int version = ++_loadVersion;
        try
        {
            if (_disposed)
            {
                cts.Cancel();
                return;
            }
            IReadOnlyList<PracticeRunResult> runs = string.IsNullOrWhiteSpace(songId)
                ? await _runHistoryStore.GetAllAsync(ct).ConfigureAwait(true)
                : await _runHistoryStore.GetBySongAsync(songId, ct).ConfigureAwait(true);
            ComputedRunSummary summary = await Task.Run(() => { ct.ThrowIfCancellationRequested(); return ComputeRunSummary(runs, songId); }, ct).ConfigureAwait(true);
            if (_disposed || ct.IsCancellationRequested || version != _loadVersion)
            {
                return;
            }
            PublishRunSummary(summary);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ReportLoadFailure("Filtering practice history", ex, version); }
        finally { _loadCts.Complete(cts); }
    }

    private void ApplySongFilters(List<ProgressSongFilterItem> items, string? targetSongId)
    {
        _suppressFilterApply = true;
        try
        {
            bool unchanged = _songFilters.Count == items.Count;
            for (int i = 0; unchanged && i < items.Count; i++)
            {
                if (!string.Equals(_songFilters[i].SongId, items[i].SongId, StringComparison.Ordinal)
                    || !string.Equals(_songFilters[i].DisplayName, items[i].DisplayName, StringComparison.Ordinal))
                {
                    unchanged = false;
                }
            }
            if (!unchanged)
            {
                _songFilters.ReplaceAll(items);
            }
            ProgressSongFilterItem? selected = targetSongId is null
                ? null
                : _songFilters.FirstOrDefault(f => string.Equals(f.SongId, targetSongId, StringComparison.Ordinal));
            SelectedSongFilter = selected ?? (_songFilters.Count > 0 ? _songFilters[0] : null);
        }
        finally { _suppressFilterApply = false; }
    }

    private void PublishRunSummary(ComputedRunSummary summary)
    {
        ChronologicalRuns = summary.Runs;
        _runHistoryItems.ReplaceAll(summary.RunItems);
        HasRuns = summary.Runs.Count > 0;
        BestScoreValue = summary.BestScoreValue;
        TotalRunsText = summary.TotalRunsText;
        BestScoreText = summary.BestScoreText;
        LatestScoreText = summary.LatestScoreText;
        AverageScoreText = summary.AverageScoreText;
        BestComboText = summary.BestComboText;
        if (summary.BestScoreValue.HasValue)
        {
            double clampedBest = Math.Clamp(summary.BestScoreValue.Value, 0.0, 100.0);
            string fmt = LocalizationService.GetString("ProgressChartBestFormat");
            if (string.IsNullOrWhiteSpace(fmt) || string.Equals(fmt, "ProgressChartBestFormat", StringComparison.Ordinal))
            {
                fmt = "Best {0}%";
            }
            BestChartLabel = string.Format(CultureInfo.CurrentCulture, fmt, clampedBest.ToString("F1", CultureInfo.CurrentCulture));
            HasBestChartLabel = true;
        }
        else
        {
            BestChartLabel = string.Empty;
            HasBestChartLabel = false;
        }
        if (!HasRuns)
        {
            EmptyStateText = summary.EmptyStateText;
        }
        ChartDataChanged?.Invoke();
    }

    private static List<ProgressSongFilterItem> BuildSongFilterItems(IReadOnlyList<LibraryEntry> libraryEntries, IReadOnlyList<PracticeRunResult> allRuns)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<ProgressSongFilterItem>(libraryEntries.Count + 1)
        {
            new(null, LocalizationService.GetString("ProgressFilterAllSongs"))
        };
        for (int i = 0; i < libraryEntries.Count; i++)
        {
            if (seen.Add(libraryEntries[i].Id))
            {
                items.Add(new(libraryEntries[i].Id, libraryEntries[i].Title));
            }
        }
        for (int i = 0; i < allRuns.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(allRuns[i].SongId) && seen.Add(allRuns[i].SongId))
            {
                items.Add(new(allRuns[i].SongId, allRuns[i].SongTitle));
            }
        }
        return items;
    }

    private static IReadOnlyList<PracticeRunResult> FilterRunsBySong(IReadOnlyList<PracticeRunResult> allRuns, string? songId)
    {
        if (string.IsNullOrWhiteSpace(songId))
        {
            return allRuns;
        }
        var filtered = new List<PracticeRunResult>();
        for (int i = 0; i < allRuns.Count; i++)
        {
            if (string.Equals(allRuns[i].SongId, songId, StringComparison.Ordinal))
            {
                filtered.Add(allRuns[i]);
            }
        }
        return filtered;
    }

    private static ComputedRunSummary ComputeRunSummary(IReadOnlyList<PracticeRunResult> runs, string? songId)
    {
        if (runs.Count == 0)
        {
            return new(
                runs,
                [],
                null,
                "0",
                "—",
                "—",
                "—",
                "—",
                string.IsNullOrWhiteSpace(songId)
                    ? LocalizationService.GetString("Progress_EmptyDefault")
                    : LocalizationService.GetString("Progress_EmptyForSong"));
        }

        double maxAcc = double.MinValue, sumAcc = 0.0;
        int bestCombo = 0;
        var runItems = new ProgressRunItemViewModel[runs.Count];
        for (int i = 0; i < runs.Count; i++)
        {
            PracticeRunResult run = runs[i];
            if (run.AccuracyPercent > maxAcc)
            {
                maxAcc = run.AccuracyPercent;
            }
            if (run.MaxCombo > bestCombo)
            {
                bestCombo = run.MaxCombo;
            }
            sumAcc += run.AccuracyPercent;
            runItems[runs.Count - 1 - i] = new ProgressRunItemViewModel(run);
        }

        return new(
            runs, runItems, maxAcc, runs.Count.ToString(CultureInfo.CurrentCulture),
            $"{maxAcc.ToString("F1", CultureInfo.CurrentCulture)}%",
            $"{runs[^1].AccuracyPercent.ToString("F1", CultureInfo.CurrentCulture)}%",
            $"{(sumAcc / runs.Count).ToString("F1", CultureInfo.CurrentCulture)}%",
            string.Create(CultureInfo.CurrentCulture, $"{bestCombo}x"), string.Empty);
    }

    private readonly record struct ComputedRunSummary(
        IReadOnlyList<PracticeRunResult> Runs, ProgressRunItemViewModel[] RunItems, double? BestScoreValue,
        string TotalRunsText, string BestScoreText, string LatestScoreText, string AverageScoreText, string BestComboText, string EmptyStateText);
}
