using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stavefall.Core.Models;

namespace Stavefall.App.ViewModels;

/// <summary>Display row representing one bar with mistakes in the post-run summary.</summary>
public sealed record BarMistakeItemViewModel(int BarNumber, int MistakeCount)
{
    /// <summary>Gets the formatted bar label.</summary>
    public string BarLabel => $"Bar {BarNumber}";
    /// <summary>Gets the formatted mistake count label.</summary>
    public string MistakeCountText => MistakeCount == 1 ? "1 mistake" : $"{MistakeCount} mistakes";
}

/// <summary>View model for the post-run summary modal overlay shown when a graded practice run completes.</summary>
public sealed partial class PostRunSummaryViewModel : ObservableObject
{
    private readonly Action _onPracticeAgain, _onBackToLibrary, _onDismiss;
    private readonly Action<string> _onViewProgress;

    /// <summary>Initializes a new instance of <see cref="PostRunSummaryViewModel"/>.</summary>
    public PostRunSummaryViewModel(Action onPracticeAgain, Action<string> onViewProgress, Action onBackToLibrary, Action onDismiss)
    {
        _onPracticeAgain = onPracticeAgain ?? throw new ArgumentNullException(nameof(onPracticeAgain));
        _onViewProgress = onViewProgress ?? throw new ArgumentNullException(nameof(onViewProgress));
        _onBackToLibrary = onBackToLibrary ?? throw new ArgumentNullException(nameof(onBackToLibrary));
        _onDismiss = onDismiss ?? throw new ArgumentNullException(nameof(onDismiss));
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

    /// <summary>Populates all summary metrics and top mistake bars from <paramref name="result"/>.</summary>
    public void LoadResult(PracticeRunResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        SongId = result.SongId;
        SongTitle = string.IsNullOrWhiteSpace(result.SongTitle) ? "Practice Complete" : result.SongTitle;
        string section = result.IsLoop ? $"Bars {result.LoopStartBar}–{result.LoopEndBar}" : "Full Song";
        SubtitleText = $"{result.Mode} • {result.Hand} • {section} • {result.TempoPercent}%";

        AccuracyPercent = Math.Clamp(result.AccuracyPercent, 0.0, 100.0);
        AccuracyText = $"{AccuracyPercent.ToString("F1", CultureInfo.InvariantCulture)}%";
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
        MaxComboText = $"{result.MaxCombo}x";

        TopMistakeBars.Clear();
        IReadOnlyList<BarMistake> mistakes = result.GetTopMistakeBars(5);
        for (int i = 0; i < mistakes.Count; i++)
        {
            TopMistakeBars.Add(new BarMistakeItemViewModel(mistakes[i].BarNumber, mistakes[i].MistakeCount));
        }
        HasMistakeBars = TopMistakeBars.Count > 0;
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
