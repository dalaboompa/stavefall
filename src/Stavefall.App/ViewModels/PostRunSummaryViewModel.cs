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
    public string MistakeCountText => MistakeCount == 1 ? LocalizationService.GetString("Summary_MistakeSingle") : LocalizationService.Format("Summary_MistakesFormat", MistakeCount);
}

/// <summary>View model for the post-run summary modal overlay shown when a graded practice run completes.</summary>
public sealed partial class PostRunSummaryViewModel : ObservableObject
{
    private readonly Action _onPracticeAgain, _onBackToLibrary, _onDismiss;
    private readonly Action<string> _onViewProgress;
    private readonly Action<int, long>? _onLoopWorstBar;

    /// <summary>Initializes a new instance of <see cref="PostRunSummaryViewModel"/>.</summary>
    public PostRunSummaryViewModel(Action onPracticeAgain, Action<string> onViewProgress, Action onBackToLibrary, Action onDismiss, Action<int, long>? onLoopWorstBar = null)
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
    [ObservableProperty]
    public partial string SongId { get; set; } = string.Empty;
    /// <summary>Gets the song title of the completed run.</summary>
    [ObservableProperty]
    public partial string SongTitle { get; set; } = "Practice Complete";
    /// <summary>Gets the formatted subtitle describing mode, hand, section, and tempo.</summary>
    [ObservableProperty]
    public partial string SubtitleText { get; set; } = string.Empty;
    /// <summary>Gets the numeric accuracy percentage of the completed run.</summary>
    [ObservableProperty]
    public partial double AccuracyPercent
    {
        get; set;
    }
    /// <summary>Gets the formatted accuracy percentage string.</summary>
    [ObservableProperty]
    public partial string AccuracyText { get; set; } = "0.0%";
    /// <summary>Gets a value indicating whether accuracy is 90% or higher.</summary>
    [ObservableProperty]
    public partial bool IsHighAccuracy
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether accuracy is between 75% and 90%.</summary>
    [ObservableProperty]
    public partial bool IsMidAccuracy
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether accuracy is below 75%.</summary>
    [ObservableProperty]
    public partial bool IsLowAccuracy { get; set; } = true;
    /// <summary>Gets the total number of expected notes graded.</summary>
    [ObservableProperty]
    public partial int TotalExpectedNotes
    {
        get; set;
    }
    /// <summary>Gets the count of Perfect hits.</summary>
    [ObservableProperty]
    public partial int PerfectCount
    {
        get; set;
    }
    /// <summary>Gets the count of Good hits.</summary>
    [ObservableProperty]
    public partial int GoodCount
    {
        get; set;
    }
    /// <summary>Gets the count of OK hits.</summary>
    [ObservableProperty]
    public partial int OkCount
    {
        get; set;
    }
    /// <summary>Gets the count of missed notes.</summary>
    [ObservableProperty]
    public partial int MissCount
    {
        get; set;
    }
    /// <summary>Gets the count of wrong or extra notes played.</summary>
    [ObservableProperty]
    public partial int WrongNoteCount
    {
        get; set;
    }
    /// <summary>Gets the maximum combo achieved during the run.</summary>
    [ObservableProperty]
    public partial int MaxCombo
    {
        get; set;
    }
    /// <summary>Gets the formatted maximum combo string.</summary>
    [ObservableProperty]
    public partial string MaxComboText { get; set; } = "0x";
    /// <summary>Gets a value indicating whether any bar mistakes were recorded.</summary>
    [ObservableProperty]
    public partial bool HasMistakeBars
    {
        get; set;
    }
    /// <summary>Gets the 1-based bar number with the most mistakes (or lowest accuracy when no mistakes exist; <see langword="null"/> when 0 notes or 100% score).</summary>
    [ObservableProperty]
    public partial int? WorstBarNumber
    {
        get; set;
    }
    /// <summary>Gets the inclusive MIDI start tick of <see cref="WorstBarNumber"/>.</summary>
    [ObservableProperty]
    public partial long WorstBarStartTick
    {
        get; set;
    }
    /// <summary>Gets the exclusive MIDI end tick of <see cref="WorstBarNumber"/>.</summary>
    [ObservableProperty]
    public partial long WorstBarEndTick
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether looping the worst bar is available.</summary>
    [ObservableProperty]
    public partial bool CanLoopWorstBar
    {
        get; set;
    }
    /// <summary>Gets the tooltip describing the worst bar to loop.</summary>
    [ObservableProperty]
    public partial string LoopWorstBarTooltip { get; set; } = "Loop this bar";

    /// <summary>Populates all summary metrics and top mistake bars from <paramref name="result"/>.</summary>
    public void LoadResult(PracticeRunResult result) => LoadResult(result, null, default);

    /// <summary>Populates all summary metrics, top mistake bars, and worst-bar loop bounds from <paramref name="result"/> and <paramref name="song"/>.</summary>
    public void LoadResult(PracticeRunResult result, SongModel? song, ReadOnlySpan<NoteGrade> noteGrades = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        SongId = result.SongId;
        SongTitle = string.IsNullOrWhiteSpace(result.SongTitle) ? LocalizationService.GetString("Summary_PracticeCompleteFallback") : result.SongTitle;
        string modeLabel = result.Mode switch
        {
            PracticeMode.PlayAlong => LocalizationService.GetString("PracticeMode_PlayAlong"),
            PracticeMode.Wait => LocalizationService.GetString("PracticeMode_WaitFull"),
            PracticeMode.Listen => LocalizationService.GetString("PracticeMode_Listen"),
            _ => result.Mode.ToString()
        };
        string section = result.IsLoop && result.LoopStartBar.HasValue && result.LoopEndBar.HasValue
            ? LocalizationService.Format("Summary_BarsRangeFormat", result.LoopStartBar.Value, result.LoopEndBar.Value)
            : LocalizationService.GetString("Summary_FullSong");
        SubtitleText = string.Create(CultureInfo.CurrentCulture, $"{modeLabel} · {PracticeHandDisplayConverter.Format(result.Hand)} · {section} · {result.TempoPercent}%");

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
        bool hasAnyMistake = result.MissCount > 0 || result.WrongNoteCount > 0 || (result.BarMistakeCounts is not null && result.BarMistakeCounts.Values.Any(static c => c > 0));
        // AUD-P2-07: keep "Loop this bar" consistent with #1 in "Bars to Practice Next" (highest mistake count, tie-breaking by lowest bar accuracy).
        int? worstBar = result.TotalExpectedNotes <= 0 || (result.AccuracyPercent >= 100.0 - 1e-9 && !hasAnyMistake)
            ? null
            : FindLowestAccuracyBar(result, song, noteGrades) ?? (result.GetTopMistakeBars(1) is [{ } top] ? top.BarNumber : null);

        if (!worstBar.HasValue)
        {
            WorstBarNumber = null;
            WorstBarStartTick = WorstBarEndTick = 0;
            CanLoopWorstBar = false;
            LoopWorstBarTooltip = LocalizationService.GetString("Summary_LoopWorstBar");
            return;
        }

        long startTick = 0, endTick = 0;
        if (song is not null)
        {
            for (int i = 0; i < song.Bars.Count; i++)
            {
                if (song.Bars[i].BarNumber == worstBar.Value)
                {
                    startTick = song.Bars[i].StartTick;
                    endTick = startTick + song.Bars[i].LengthTicks;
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
        int maxMistakes = 0;
        if (result.BarMistakeCounts is not null)
        {
            foreach (KeyValuePair<int, int> kvp in result.BarMistakeCounts)
            {
                if (kvp.Key > 0 && kvp.Value > maxMistakes)
                {
                    maxMistakes = kvp.Value;
                }
            }
        }

        if (song is null || song.Bars.Count == 0 || noteGrades.Length < song.Notes.Count)
        {
            return maxMistakes > 0 && result.GetTopMistakeBars(1) is [{ } top] ? top.BarNumber : null;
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
            if (g == NoteGrade.Perfect)
            {
                weighted[barIdx] += 1.0;
            }
            else if (g == NoteGrade.Good)
            {
                weighted[barIdx] += 0.75;
            }
            else if (g == NoteGrade.OK)
            {
                weighted[barIdx] += 0.5;
            }
            else if (g == NoteGrade.Miss)
            {
                misses[barIdx]++;
            }
        }

        int? bestWorstBar = null;
        int bestMistakeCount = -1;
        double lowestAcc = double.PositiveInfinity;
        for (int b = 0; b < barCount; b++)
        {
            int barNum = song.Bars[b].BarNumber;
            int mistakeCount = result.BarMistakeCounts is not null && result.BarMistakeCounts.TryGetValue(barNum, out int m) ? m : 0;
            int barExpected = expected[b];
            if (barExpected == 0 && mistakeCount == 0)
            {
                continue;
            }
            if (maxMistakes > 0 && mistakeCount < maxMistakes)
            {
                continue;
            }
            double denom = barExpected + Math.Max(0, mistakeCount - misses[b]);
            double acc = denom > 0.0 ? Math.Clamp(weighted[b] * 100.0 / denom, 0.0, 100.0) : 0.0;
            if (mistakeCount > bestMistakeCount || (mistakeCount == bestMistakeCount && acc < 100.0 - 1e-9 && acc < lowestAcc - 1e-9))
            {
                bestMistakeCount = mistakeCount;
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
