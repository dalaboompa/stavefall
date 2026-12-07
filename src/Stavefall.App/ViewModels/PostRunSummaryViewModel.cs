using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stavefall.App.Localization;
using Stavefall.Core.Models;

namespace Stavefall.App.ViewModels;

/// <summary>Display row representing one bar with mistakes in the post-run summary.</summary>
public sealed record BarMistakeItemViewModel(int BarNumber, int MistakeCount)
{
    /// <summary>Gets the formatted bar label.</summary>
    public string BarLabel => LocalizationService.Format("Summary_BarLabelFormat", BarNumber);
    /// <summary>Gets the formatted mistake count label.</summary>
    public string MistakeCountText => MistakeCount == 1
        ? LocalizationService.GetString("Summary_MistakeSingle")
        : LocalizationService.Format("Summary_MistakesFormat", MistakeCount);
}

/// <summary>View model for the post-run summary modal overlay shown when a graded practice run completes.</summary>
public sealed partial class PostRunSummaryViewModel : ObservableObject
{
    private readonly Action _onPracticeAgain, _onBackToLibrary, _onDismiss;
    private readonly Action<string> _onViewProgress;
    private readonly Action<int, long>? _onLoopWorstBar;

    /// <summary>Initializes a new instance of <see cref="PostRunSummaryViewModel"/>.</summary>
    public PostRunSummaryViewModel(
        Action onPracticeAgain,
        Action<string> onViewProgress,
        Action onBackToLibrary,
        Action onDismiss,
        Action<int, long>? onLoopWorstBar = null)
    {
        _onPracticeAgain = onPracticeAgain ?? throw new ArgumentNullException(nameof(onPracticeAgain));
        _onViewProgress = onViewProgress ?? throw new ArgumentNullException(nameof(onViewProgress));
        _onBackToLibrary = onBackToLibrary ?? throw new ArgumentNullException(nameof(onBackToLibrary));
        _onDismiss = onDismiss ?? throw new ArgumentNullException(nameof(onDismiss));
        _onLoopWorstBar = onLoopWorstBar;
    }

    /// <summary>Gets the top mistake bars (up to 5) sorted by mistake count descending.</summary>
    public ObservableCollection<BarMistakeItemViewModel> TopMistakeBars { get; } = [];

    /// <summary>Gets the song identifier of the completed run.</summary>
    [ObservableProperty] private string _songId = string.Empty;
    /// <summary>Gets the song title of the completed run.</summary>
    [ObservableProperty] private string _songTitle = "Practice Complete";
    /// <summary>Gets the formatted subtitle describing mode, hand, section, and tempo.</summary>
    [ObservableProperty] private string _subtitleText = string.Empty;
    /// <summary>Gets the numeric accuracy percentage of the completed run.</summary>
    [ObservableProperty] private double _accuracyPercent;
    /// <summary>Gets the formatted accuracy percentage string.</summary>
    [ObservableProperty] private string _accuracyText = "0.0%";
    /// <summary>Gets a value indicating whether accuracy is 90% or higher.</summary>
    [ObservableProperty] private bool _isHighAccuracy;
    /// <summary>Gets a value indicating whether accuracy is between 75% and 90%.</summary>
    [ObservableProperty] private bool _isMidAccuracy;
    /// <summary>Gets a value indicating whether accuracy is below 75%.</summary>
    [ObservableProperty] private bool _isLowAccuracy = true;
    /// <summary>Gets the total number of expected notes graded.</summary>
    [ObservableProperty] private int _totalExpectedNotes;
    /// <summary>Gets the count of Perfect hits.</summary>
    [ObservableProperty] private int _perfectCount;
    /// <summary>Gets the count of Good hits.</summary>
    [ObservableProperty] private int _goodCount;
    /// <summary>Gets the count of OK hits.</summary>
    [ObservableProperty] private int _okCount;
    /// <summary>Gets the count of missed notes.</summary>
    [ObservableProperty] private int _missCount;
    /// <summary>Gets the count of wrong or extra notes played.</summary>
    [ObservableProperty] private int _wrongNoteCount;
    /// <summary>Gets the maximum combo achieved during the run.</summary>
    [ObservableProperty] private int _maxCombo;
    /// <summary>Gets the formatted maximum combo string.</summary>
    [ObservableProperty] private string _maxComboText = "0x";
    /// <summary>Gets a value indicating whether any bar mistakes were recorded.</summary>
    [ObservableProperty] private bool _hasMistakeBars;
    /// <summary>Gets the 1-based bar number with the lowest accuracy (or <see langword="null"/> when 0 notes or 100% score).</summary>
    [ObservableProperty] private int? _worstBarNumber;
    /// <summary>Gets the inclusive MIDI start tick of <see cref="WorstBarNumber"/>.</summary>
    [ObservableProperty] private long _worstBarStartTick;
    /// <summary>Gets the exclusive MIDI end tick of <see cref="WorstBarNumber"/>.</summary>
    [ObservableProperty] private long _worstBarEndTick;
    /// <summary>Gets a value indicating whether looping the worst bar is available.</summary>
    [ObservableProperty] private bool _canLoopWorstBar;
    /// <summary>Gets the tooltip describing the worst bar to loop.</summary>
    [ObservableProperty] private string _loopWorstBarTooltip = "Loop this bar";

    /// <summary>Populates all summary metrics and top mistake bars from <paramref name="result"/>.</summary>
    public void LoadResult(PracticeRunResult result) => LoadResult(result, song: null, noteGrades: default);

    /// <summary>Populates all summary metrics, top mistake bars, and worst-bar loop bounds from <paramref name="result"/> and <paramref name="song"/>.</summary>
    public void LoadResult(PracticeRunResult result, SongModel? song, ReadOnlySpan<NoteGrade> noteGrades = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        SongId = result.SongId;
        SongTitle = string.IsNullOrWhiteSpace(result.SongTitle)
            ? LocalizationService.GetString("Summary_PracticeCompleteFallback")
            : result.SongTitle;
        string modeLabel = result.Mode switch
        {
            PracticeMode.PlayAlong => LocalizationService.GetString("PracticeMode_PlayAlong"),
            PracticeMode.Wait => LocalizationService.GetString("PracticeMode_WaitFull"),
            PracticeMode.Listen => LocalizationService.GetString("PracticeMode_Listen"),
            _ => result.Mode.ToString()
        };
        string handLabel = PracticeHandDisplayConverter.Format(result.Hand);
        string section = result.IsLoop && result.LoopStartBar.HasValue && result.LoopEndBar.HasValue
            ? LocalizationService.Format("Summary_BarsRangeFormat", result.LoopStartBar.Value, result.LoopEndBar.Value)
            : LocalizationService.GetString("Summary_FullSong");
        SubtitleText = string.Create(CultureInfo.CurrentCulture, $"{modeLabel} · {handLabel} · {section} · {result.TempoPercent}%");

        AccuracyPercent = Math.Clamp(result.AccuracyPercent, 0.0, 100.0);
        AccuracyText = $"{AccuracyPercent.ToString("F1", CultureInfo.CurrentCulture)}%";
        IsHighAccuracy = AccuracyPercent >= 90.0;
        IsMidAccuracy = AccuracyPercent is >= 75.0 and < 90.0;
        IsLowAccuracy = AccuracyPercent < 75.0;

        TotalExpectedNotes = result.TotalExpectedNotes;
        PerfectCount = result.PerfectCount;
        GoodCount = result.GoodCount;
        OkCount = result.OkCount;
        MissCount = result.MissCount;
        WrongNoteCount = result.WrongNoteCount;
        MaxCombo = result.MaxCombo;
        MaxComboText = $"{result.MaxCombo.ToString(CultureInfo.CurrentCulture)}x";

        TopMistakeBars.Clear();
        IReadOnlyList<BarMistake> mistakes = result.GetTopMistakeBars(5);
        for (int i = 0; i < mistakes.Count; i++)
        {
            TopMistakeBars.Add(new BarMistakeItemViewModel(mistakes[i].BarNumber, mistakes[i].MistakeCount));
        }
        HasMistakeBars = TopMistakeBars.Count > 0;

        ComputeWorstBar(result, song, noteGrades);
    }

    private void ComputeWorstBar(PracticeRunResult result, SongModel? song, ReadOnlySpan<NoteGrade> noteGrades)
    {
        bool hasAnyMistake = result.MissCount > 0
            || result.WrongNoteCount > 0
            || (result.BarMistakeCounts is not null && result.BarMistakeCounts.Values.Any(static c => c > 0));
        bool isPerfectRun = result.TotalExpectedNotes <= 0
            || (result.AccuracyPercent >= 100.0 - 1e-9 && !hasAnyMistake);

        if (isPerfectRun)
        {
            WorstBarNumber = null;
            WorstBarStartTick = 0;
            WorstBarEndTick = 0;
            CanLoopWorstBar = false;
            LoopWorstBarTooltip = LocalizationService.GetString("Summary_LoopWorstBar");
            return;
        }

        int? worstBar = FindLowestAccuracyBar(result, song, noteGrades);
        if (!worstBar.HasValue)
        {
            IReadOnlyList<BarMistake> allMistakes = result.GetTopMistakeBars(1);
            if (allMistakes.Count > 0)
            {
                worstBar = allMistakes[0].BarNumber;
            }
        }

        if (!worstBar.HasValue)
        {
            WorstBarNumber = null;
            WorstBarStartTick = 0;
            WorstBarEndTick = 0;
            CanLoopWorstBar = false;
            LoopWorstBarTooltip = LocalizationService.GetString("Summary_LoopWorstBar");
            return;
        }

        long startTick = 0;
        long endTick = 0;
        if (song is not null)
        {
            for (int i = 0; i < song.Bars.Count; i++)
            {
                BarMarker bar = song.Bars[i];
                if (bar.BarNumber == worstBar.Value)
                {
                    startTick = bar.StartTick;
                    endTick = bar.StartTick + bar.LengthTicks;
                    break;
                }
            }
        }

        WorstBarNumber = worstBar;
        WorstBarStartTick = startTick;
        WorstBarEndTick = endTick;
        CanLoopWorstBar = true;
        LoopWorstBarTooltip = LocalizationService.Format("Summary_LoopWorstBarTooltipFormat", worstBar.Value);
    }

    private static int? FindLowestAccuracyBar(PracticeRunResult result, SongModel? song, ReadOnlySpan<NoteGrade> noteGrades)
    {
        if (song is null || song.Bars.Count == 0 || noteGrades.Length < song.Notes.Count)
        {
            return null;
        }

        int barCount = song.Bars.Count;
        Span<int> expected = barCount <= 256 ? stackalloc int[barCount] : new int[barCount];
        Span<double> weighted = barCount <= 256 ? stackalloc double[barCount] : new double[barCount];
        Span<int> misses = barCount <= 256 ? stackalloc int[barCount] : new int[barCount];

        int barIdx = 0;
        for (int i = 0; i < song.Notes.Count; i++)
        {
            NoteGrade g = noteGrades[i];
            if (g == NoteGrade.Pending)
            {
                continue;
            }
            long tick = song.Notes[i].StartTick;
            while (barIdx + 1 < barCount && tick >= song.Bars[barIdx].StartTick + song.Bars[barIdx].LengthTicks)
            {
                barIdx++;
            }
            if (tick < song.Bars[barIdx].StartTick)
            {
                continue;
            }
            expected[barIdx]++;
            switch (g)
            {
                case NoteGrade.Perfect:
                    weighted[barIdx] += 1.0;
                    break;
                case NoteGrade.Good:
                    weighted[barIdx] += 0.75;
                    break;
                case NoteGrade.OK:
                    weighted[barIdx] += 0.5;
                    break;
                case NoteGrade.Miss:
                    misses[barIdx]++;
                    break;
            }
        }

        int? bestWorstBar = null;
        double lowestAcc = double.PositiveInfinity;
        for (int b = 0; b < barCount; b++)
        {
            int barNum = song.Bars[b].BarNumber;
            int mistakeCount = result.BarMistakeCounts is not null && result.BarMistakeCounts.TryGetValue(barNum, out int m) ? m : 0;
            int extraWrong = Math.Max(0, mistakeCount - misses[b]);
            int barExpected = expected[b];
            if (barExpected == 0 && mistakeCount == 0)
            {
                continue;
            }

            double denom = barExpected + extraWrong;
            double acc = denom > 0.0 ? Math.Clamp(weighted[b] * 100.0 / denom, 0.0, 100.0) : 0.0;
            if (acc < 100.0 - 1e-9 && acc < lowestAcc - 1e-9)
            {
                lowestAcc = acc;
                bestWorstBar = barNum;
            }
        }

        return bestWorstBar;
    }

    /// <summary>Configures the loop to the worst bar, closes summary, enables Loop, and seeks to its start tick.</summary>
    [RelayCommand]
    public void LoopWorstBar()
    {
        if (CanLoopWorstBar && WorstBarNumber is int bar)
        {
            _onLoopWorstBar?.Invoke(bar, WorstBarStartTick);
        }
    }

    /// <summary>Closes the summary and restarts the current song.</summary>
    [RelayCommand] public void PracticeAgain() => _onPracticeAgain();
    /// <summary>Closes the summary and navigates to the Progress view filtered to this song.</summary>
    [RelayCommand] public void ViewProgress() => _onViewProgress(SongId);
    /// <summary>Closes the summary and navigates back to the Library view.</summary>
    [RelayCommand] public void BackToLibrary() => _onBackToLibrary();
    /// <summary>Dismisses the post-run summary overlay.</summary>
    [RelayCommand] public void Dismiss() => _onDismiss();
}
