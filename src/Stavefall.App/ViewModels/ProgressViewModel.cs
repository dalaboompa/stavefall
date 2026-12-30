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

/// <summary>Aggregated mistake-hotspot bar row displayed on the Progress workspace.</summary>
/// <param name="BarNumber">1-based bar number with recorded mistakes.</param>
/// <param name="MistakeCount">Total accumulated mistakes across matching runs for this bar.</param>
/// <param name="DisplayText">Localized human-readable summary label (e.g., <c>"Bar 12: 7 mistakes"</c>).</param>
public sealed record BarHotspotItem(int BarNumber, int MistakeCount, string DisplayText);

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
        SectionText = run.IsLoop ? LocalizationService.Format("Summary_BarsRangeFormat", run.LoopStartBar ?? 1, run.LoopEndBar ?? 1) : LocalizationService.GetString("ProgressScopeFullSong");
        TempoText = string.Create(CultureInfo.CurrentCulture, $"{run.TempoPercent}%");
        AccuracyText = $"{run.AccuracyPercent.ToString("F1", CultureInfo.CurrentCulture)}%";
        DetailsText = LocalizationService.Format("Progress_RunDetailsFormat", run.PerfectCount, run.GoodCount, run.OkCount, run.MissCount, run.WrongNoteCount, run.MaxCombo);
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

/// <summary>View model for the Progress workspace, providing song/mode filtering, KPI summaries, mistake hotspots, chart series, and run history.</summary>
public sealed partial class ProgressViewModel : ObservableObject, IDisposable
{
    private const int MaxHotspotBars = 5;

    private readonly RunHistoryStore _runHistoryStore;
    private readonly LibraryService _libraryService;
    private readonly Action<string?, int>? _onPracticeHotspotBar;
    private readonly Action? _onNavigateToLibrary;
    private readonly BatchObservableCollection<ProgressSongFilterItem> _songFilters = [];
    private readonly BatchObservableCollection<ProgressRunItemViewModel> _runHistoryItems = [];
    private readonly BatchObservableCollection<BarHotspotItem> _mistakeHotspots = [];
    private CtsSlot _loadCts;
    private int _loadVersion;
    private bool _suppressFilterApply;
    private volatile bool _disposed;

    /// <summary>Initializes a new instance of <see cref="ProgressViewModel"/>.</summary>
    public ProgressViewModel(
        RunHistoryStore runHistoryStore,
        LibraryService libraryService,
        Action<string?, int>? onPracticeHotspotBar = null,
        Action? onNavigateToLibrary = null)
    {
        _runHistoryStore = runHistoryStore ?? throw new ArgumentNullException(nameof(runHistoryStore));
        _libraryService = libraryService ?? throw new ArgumentNullException(nameof(libraryService));
        _onPracticeHotspotBar = onPracticeHotspotBar;
        _onNavigateToLibrary = onNavigateToLibrary;
        ModeFilterOptions = BuildModeFilterOptions();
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
    /// <summary>Raised when filtered chart runs or best score change.</summary>
    public event Action? ChartDataChanged;

    /// <summary>Gets the available song filter choices.</summary>
    public ObservableCollection<ProgressSongFilterItem> SongFilters => _songFilters;
    /// <summary>Gets the filtered run history items ordered newest-first.</summary>
    public ObservableCollection<ProgressRunItemViewModel> RunHistoryItems => _runHistoryItems;
    /// <summary>Gets the top mistake-hotspot bars aggregated across the active filtered runs.</summary>
    public ObservableCollection<BarHotspotItem> MistakeHotspots => _mistakeHotspots;
    /// <summary>Gets the localized mode/scope filter choices (<c>0</c>=All, <c>1</c>=Play Along, <c>2</c>=Wait Mode, <c>3</c>=Full Song).</summary>
    public IReadOnlyList<string> ModeFilterOptions
    {
        get; private set;
    }
    /// <summary>Gets the filtered runs ordered chronologically (oldest-first) for charting.</summary>
    public IReadOnlyList<PracticeRunResult> ChronologicalRuns { get; private set; } = [];
    /// <summary>Gets the numeric best accuracy score for the active filter, if any runs exist.</summary>
    public double? BestScoreValue
    {
        get; private set;
    }

    /// <summary>Gets or sets the active song filter.</summary>
    [ObservableProperty]
    public partial ProgressSongFilterItem? SelectedSongFilter
    {
        get; set;
    }
    /// <summary>Gets or sets the active mode/scope filter index (<c>0</c>=All, <c>1</c>=Play Along, <c>2</c>=Wait Mode, <c>3</c>=Full Song).</summary>
    [ObservableProperty]
    public partial int SelectedModeFilterIndex
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether any mistake hotspot bars exist for the current filter.</summary>
    [ObservableProperty]
    public partial bool HasMistakeHotspots
    {
        get; set;
    }
    /// <summary>Gets the formatted total runs KPI string.</summary>
    [ObservableProperty]
    public partial string TotalRunsText { get; set; } = "0";
    /// <summary>Gets the formatted best score KPI string.</summary>
    [ObservableProperty]
    public partial string BestScoreText { get; set; } = "—";
    /// <summary>Gets the formatted latest score KPI string.</summary>
    [ObservableProperty]
    public partial string LatestScoreText { get; set; } = "—";
    /// <summary>Gets the formatted average score KPI string.</summary>
    [ObservableProperty]
    public partial string AverageScoreText { get; set; } = "—";
    /// <summary>Gets the formatted best combo KPI string.</summary>
    [ObservableProperty]
    public partial string BestComboText { get; set; } = "—";
    /// <summary>Gets the localized best-accuracy benchmark label for the Accuracy Trend header.</summary>
    [ObservableProperty]
    public partial string BestChartLabel { get; set; } = string.Empty;
    /// <summary>Gets a value indicating whether <see cref="BestChartLabel"/> should be shown in the Accuracy Trend header.</summary>
    [ObservableProperty]
    public partial bool HasBestChartLabel
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether any runs match the active filter.</summary>
    [ObservableProperty]
    public partial bool HasRuns
    {
        get; set;
    }
    /// <summary>Gets the empty-state guidance message when no runs match.</summary>
    [ObservableProperty]
    public partial string EmptyStateText { get; set; } = LocalizationService.GetString("Progress_EmptyDefault");

    /// <summary>Ensures progress data has been loaded at least once without forcing redundant reloads.</summary>
    public void EnsureLoaded()
    {
        if (!HasLoaded)
        {
            Refresh();
        }
    }

    /// <summary>Refreshes localized labels and culture-formatted KPIs, run history rows, hotspots, and chart series after a runtime language change.</summary>
    public void RefreshLocalizedStrings()
    {
        if (_disposed)
        {
            return;
        }
        int currentModeIdx = SelectedModeFilterIndex;
        _suppressFilterApply = true;
        try
        {
            ModeFilterOptions = BuildModeFilterOptions();
            OnPropertyChanged(nameof(ModeFilterOptions));
            SelectedModeFilterIndex = Math.Clamp(currentModeIdx, 0, ModeFilterOptions.Count - 1);
            OnPropertyChanged(nameof(SelectedModeFilterIndex));
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SelectedModeFilterIndex)));
        }
        finally
        {
            _suppressFilterApply = false;
        }

        if (HasLoaded)
        {
            SelectSong(SelectedSongFilter?.SongId);
        }
        else
        {
            EmptyStateText = LocalizationService.GetString("Progress_EmptyDefault");
            ChartDataChanged?.Invoke();
        }
    }

    /// <summary>Reloads songs and persisted run history from disk.</summary>
    [RelayCommand] public void Refresh(string? preferredSongId = null) => SelectSong(preferredSongId ?? SelectedSongFilter?.SongId);

    /// <summary>Opens the Practice workspace looped onto hotspot <paramref name="barNumber"/>.</summary>
    [RelayCommand]
    public void PracticeHotspotBar(int barNumber)
    {
        if (barNumber >= 1)
        {
            _onPracticeHotspotBar?.Invoke(SelectedSongFilter?.SongId, barNumber);
        }
    }

    /// <summary>Navigates back to the Song Library workspace from the empty Progress state.</summary>
    [RelayCommand]
    public void GoToLibrary() => _onNavigateToLibrary?.Invoke();

    /// <summary>Asynchronously reloads songs and persisted run history off the UI thread.</summary>
    public Task RefreshAsync(string? preferredSongId = null, CancellationToken cancellationToken = default) => SelectSongAsync(preferredSongId ?? SelectedSongFilter?.SongId, cancellationToken);

    /// <summary>Filters the Progress view to <paramref name="songId"/>.</summary>
    public void SelectSong(string? songId)
    {
        if (UseAsyncBackgroundWork)
        {
            _ = SelectSongAsync(songId);
            return;
        }
        _loadCts.Cancel();
        _loadVersion++;
        HasLoaded = true;
        IReadOnlyList<LibraryEntry> libraryEntries = _libraryService.GetAll();
        IReadOnlyList<PracticeRunResult> allRuns = _runHistoryStore.GetAll();
        ApplySongFilters(BuildSongFilterItems(libraryEntries, allRuns), songId);
        string? activeId = SelectedSongFilter?.SongId;
        int modeIndex = SelectedModeFilterIndex;
        PublishRunSummary(ComputeRunSummary(FilterRuns(allRuns, activeId, modeIndex), activeId));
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
        int modeIndex = SelectedModeFilterIndex;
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
            (List<ProgressSongFilterItem> filters, string? effectiveId, ComputedRunSummary summary) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                List<ProgressSongFilterItem> builtFilters = BuildSongFilterItems(libTask.Result, runsTask.Result);
                // MS-10: resolve effective song ID against available filters before computing summary so deleted 0-run songs fall back cleanly to "All Songs".
                string? resolvedId = songId is not null && builtFilters.Exists(f => string.Equals(f.SongId, songId, StringComparison.Ordinal))
                    ? songId
                    : null;
                return (builtFilters, resolvedId, ComputeRunSummary(FilterRuns(runsTask.Result, resolvedId, modeIndex), resolvedId));
            }, ct).ConfigureAwait(true);
            if (!_disposed && !ct.IsCancellationRequested && version == _loadVersion)
            {
                ApplySongFilters(filters, effectiveId);
                PublishRunSummary(summary);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ReportLoadFailure("Loading practice history", ex, version); }
        finally { _loadCts.Complete(cts); }
    }

    private void ReportLoadFailure(string operation, Exception exception, int version)
    {
        AppLog.Warn("Progress", $"{operation} failed; keeping the last displayed history.", exception);
        if (!_disposed && version == _loadVersion && !HasRuns)
        {
            EmptyStateText = LocalizationService.Format("Progress_HistoryLoadFailedFormat", exception.Message);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _loadCts.Dispose();
        }
    }

    partial void OnSelectedSongFilterChanged(ProgressSongFilterItem? value)
    {
        if (_suppressFilterApply)
        {
            return;
        }
        ReapplyActiveFilters(value?.SongId, SelectedModeFilterIndex);
    }

    partial void OnSelectedModeFilterIndexChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, ModeFilterOptions.Count - 1);
        if (clamped != value)
        {
            SelectedModeFilterIndex = clamped;
            return;
        }
        if (_suppressFilterApply)
        {
            return;
        }
        ReapplyActiveFilters(SelectedSongFilter?.SongId, clamped);
    }

    private void ReapplyActiveFilters(string? songId, int modeIndex)
    {
        if (UseAsyncBackgroundWork)
        {
            _ = ApplyFilterAsync(songId, modeIndex);
            return;
        }
        IReadOnlyList<PracticeRunResult> runs = string.IsNullOrWhiteSpace(songId) ? _runHistoryStore.GetAll() : _runHistoryStore.GetBySong(songId);
        PublishRunSummary(ComputeRunSummary(FilterByMode(runs, modeIndex), songId));
    }

    private async Task ApplyFilterAsync(string? songId, int modeIndex, CancellationToken cancellationToken = default)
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
            ComputedRunSummary summary = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return ComputeRunSummary(FilterByMode(runs, modeIndex), songId);
            }, ct).ConfigureAwait(true);
            if (!_disposed && !ct.IsCancellationRequested && version == _loadVersion)
            {
                PublishRunSummary(summary);
            }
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
                unchanged = string.Equals(_songFilters[i].SongId, items[i].SongId, StringComparison.Ordinal) && string.Equals(_songFilters[i].DisplayName, items[i].DisplayName, StringComparison.Ordinal);
            }
            if (!unchanged)
            {
                _songFilters.ReplaceAll(items);
            }
            ProgressSongFilterItem? selected = targetSongId is null ? null : _songFilters.FirstOrDefault(f => string.Equals(f.SongId, targetSongId, StringComparison.Ordinal));
            SelectedSongFilter = selected ?? (_songFilters.Count > 0 ? _songFilters[0] : null);
            if (!unchanged)
            {
                OnPropertyChanged(nameof(SelectedSongFilter));
                ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SelectedSongFilter)));
            }
        }
        finally { _suppressFilterApply = false; }
    }

    private void PublishRunSummary(ComputedRunSummary summary)
    {
        ChronologicalRuns = summary.Runs;
        _runHistoryItems.ReplaceAll(summary.RunItems);
        _mistakeHotspots.ReplaceAll(summary.Hotspots);
        HasMistakeHotspots = summary.Hotspots.Length > 0;
        HasRuns = summary.Runs.Count > 0;
        BestScoreValue = summary.BestScoreValue;
        TotalRunsText = summary.TotalRunsText;
        BestScoreText = summary.BestScoreText;
        LatestScoreText = summary.LatestScoreText;
        AverageScoreText = summary.AverageScoreText;
        BestComboText = summary.BestComboText;
        if (summary.BestScoreValue.HasValue)
        {
            string fmt = LocalizationService.GetString("ProgressChartBestFormat");
            if (string.IsNullOrWhiteSpace(fmt) || string.Equals(fmt, "ProgressChartBestFormat", StringComparison.Ordinal))
            {
                fmt = "Best {0}%";
            }
            BestChartLabel = string.Format(CultureInfo.CurrentCulture, fmt, Math.Clamp(summary.BestScoreValue.Value, 0.0, 100.0).ToString("F1", CultureInfo.CurrentCulture));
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

    private static string[] BuildModeFilterOptions() =>
    [
        LocalizationService.GetString("Progress_Filter_AllModes"),
        LocalizationService.GetString("Progress_Filter_PlayAlong"),
        LocalizationService.GetString("Progress_Filter_WaitMode"),
        LocalizationService.GetString("Progress_Filter_FullSong")
    ];

    private static List<ProgressSongFilterItem> BuildSongFilterItems(IReadOnlyList<LibraryEntry> libraryEntries, IReadOnlyList<PracticeRunResult> allRuns)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<ProgressSongFilterItem>(libraryEntries.Count + 1) { new(null, LocalizationService.GetString("ProgressFilterAllSongs")) };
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

    private static IReadOnlyList<PracticeRunResult> FilterRuns(IReadOnlyList<PracticeRunResult> allRuns, string? songId, int modeIndex) =>
        FilterByMode(FilterRunsBySong(allRuns, songId), modeIndex);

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

    private static IReadOnlyList<PracticeRunResult> FilterByMode(IReadOnlyList<PracticeRunResult> runs, int modeIndex)
    {
        if (modeIndex == 0 || runs.Count == 0)
        {
            return runs;
        }
        var filtered = new List<PracticeRunResult>(runs.Count);
        for (int i = 0; i < runs.Count; i++)
        {
            PracticeRunResult run = runs[i];
            bool match = modeIndex switch
            {
                1 => run.Mode == PracticeMode.PlayAlong,
                2 => run.Mode == PracticeMode.Wait,
                3 => !run.IsLoop,
                _ => true
            };
            if (match)
            {
                filtered.Add(run);
            }
        }
        return filtered;
    }

    private static BarHotspotItem[] ComputeMistakeHotspots(IReadOnlyList<PracticeRunResult> runs)
    {
        if (runs.Count == 0)
        {
            return [];
        }
        Dictionary<int, int>? totals = null;
        for (int i = 0; i < runs.Count; i++)
        {
            IReadOnlyDictionary<int, int>? barMistakes = runs[i].BarMistakeCounts;
            if (barMistakes is null || barMistakes.Count == 0)
            {
                continue;
            }
            totals ??= [];
            foreach (KeyValuePair<int, int> kvp in barMistakes)
            {
                if (kvp.Key > 0 && kvp.Value > 0)
                {
                    totals[kvp.Key] = totals.GetValueOrDefault(kvp.Key) + kvp.Value;
                }
            }
        }
        if (totals is null || totals.Count == 0)
        {
            return [];
        }
        var ordered = new List<KeyValuePair<int, int>>(totals);
        ordered.Sort(static (a, b) => b.Value.CompareTo(a.Value) is int cmp && cmp != 0 ? cmp : a.Key.CompareTo(b.Key));
        int take = Math.Min(MaxHotspotBars, ordered.Count);
        var result = new BarHotspotItem[take];
        for (int i = 0; i < take; i++)
        {
            int bar = ordered[i].Key;
            int count = ordered[i].Value;
            string display = count == 1
                ? LocalizationService.Format("Progress_Hotspots_BarMistakeSingleFormat", bar.ToString(CultureInfo.CurrentCulture))
                : LocalizationService.Format("Progress_Hotspots_BarMistakeFormat", bar.ToString(CultureInfo.CurrentCulture), count.ToString(CultureInfo.CurrentCulture));
            result[i] = new BarHotspotItem(bar, count, display);
        }
        return result;
    }

    private static ComputedRunSummary ComputeRunSummary(IReadOnlyList<PracticeRunResult> runs, string? songId)
    {
        if (runs.Count == 0)
        {
            return new(runs, [], [], null, "0", "—", "—", "—", "—", LocalizationService.GetString(string.IsNullOrWhiteSpace(songId) ? "Progress_EmptyDefault" : "Progress_EmptyForSong"));
        }
        double maxAcc = double.MinValue, sumAcc = 0.0;
        int bestCombo = 0;
        var runItems = new ProgressRunItemViewModel[runs.Count];
        for (int i = 0; i < runs.Count; i++)
        {
            PracticeRunResult run = runs[i];
            maxAcc = Math.Max(maxAcc, run.AccuracyPercent);
            bestCombo = Math.Max(bestCombo, run.MaxCombo);
            sumAcc += run.AccuracyPercent;
            runItems[runs.Count - 1 - i] = new ProgressRunItemViewModel(run);
        }
        BarHotspotItem[] hotspots = ComputeMistakeHotspots(runs);
        return new(runs, runItems, hotspots, maxAcc, runs.Count.ToString(CultureInfo.CurrentCulture),
            $"{maxAcc.ToString("F1", CultureInfo.CurrentCulture)}%", $"{runs[^1].AccuracyPercent.ToString("F1", CultureInfo.CurrentCulture)}%",
            $"{(sumAcc / runs.Count).ToString("F1", CultureInfo.CurrentCulture)}%", string.Create(CultureInfo.CurrentCulture, $"{bestCombo}x"), string.Empty);
    }

    private readonly record struct ComputedRunSummary(IReadOnlyList<PracticeRunResult> Runs, ProgressRunItemViewModel[] RunItems, BarHotspotItem[] Hotspots, double? BestScoreValue, string TotalRunsText, string BestScoreText, string LatestScoreText, string AverageScoreText, string BestComboText, string EmptyStateText);
}
