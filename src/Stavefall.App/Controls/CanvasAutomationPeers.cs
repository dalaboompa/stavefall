using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Stavefall.App.Localization;
using Stavefall.Core.Models;

namespace Stavefall.App.Controls;

/// <summary>Snapshot of accuracy chart metrics exposed to UI Automation.</summary>
internal readonly record struct AccuracyChartAccessibilitySnapshot(
    int SessionCount, double? LatestAccuracyPercent, double? AverageAccuracyPercent, double? BestAccuracyPercent, string LatestSongTitle);

/// <summary>Snapshot of top timeline state exposed to UI Automation.</summary>
internal readonly record struct TopTimelineAccessibilitySnapshot(
    bool HasSong, string SongTitle, double CurrentSongMs, double DurationMs, int TempoPercent,
    int CurrentBarNumber, int TotalBars, bool IsLoopEnabled, int LoopStartBar, int LoopEndBar);

/// <summary>Shared base for custom Skia canvas UI Automation peers.</summary>
public abstract class SkiaCanvasAutomationPeerBase : FrameworkElementAutomationPeer
{
    private readonly AutomationControlType _controlType;
    private readonly string _className;

    private protected SkiaCanvasAutomationPeerBase(FrameworkElement owner, AutomationControlType controlType, string className)
        : base(owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _controlType = controlType;
        _className = className;
    }

    /// <inheritdoc />
    protected override AutomationControlType GetAutomationControlTypeCore() => _controlType;
    /// <inheritdoc />
    protected override string GetClassNameCore() => _className;
    /// <inheritdoc />
    protected override bool IsControlElementCore() => true;
    /// <inheritdoc />
    protected override bool IsContentElementCore() => true;

    internal static string FormatStartKeyPrompt(int targetCount, int pitch) =>
        targetCount == 1 && pitch is >= 0 and < 128
            ? LocalizationService.Format("Practice_WaitingForKeyFormat", SkiaRenderCache.NoteNames[pitch])
            : targetCount > 1
                ? LocalizationService.GetString("Practice_WaitingForChordStart")
                : LocalizationService.GetString("Practice_WaitingForFirstKey");
}

/// <summary>UI Automation peer for <see cref="FallingNotesControl"/> exposing live practice and keyboard state.</summary>
public sealed class FallingNotesAutomationPeer : SkiaCanvasAutomationPeerBase
{
    private readonly FallingNotesControl _owner;

    /// <summary>Initializes a new instance of <see cref="FallingNotesAutomationPeer"/>.</summary>
    public FallingNotesAutomationPeer(FallingNotesControl owner) : base(owner, AutomationControlType.Pane, nameof(FallingNotesControl)) => _owner = owner;

    /// <inheritdoc />
    protected override string GetNameCore()
    {
        FallingNotesRenderer.FallingNotesAccessibilitySnapshot snap = _owner.GetAccessibilitySnapshot();
        string baseName = base.GetNameCore();
        if (snap.IsKeyboardOnly && string.Equals(baseName, LocalizationService.Instance.CanvasFallingNotesName, StringComparison.Ordinal))
        {
            baseName = string.Empty;
        }
        return BuildAccessibleName(baseName, snap);
    }

    /// <inheritdoc />
    protected override string GetHelpTextCore() => BuildHelpText(base.GetHelpTextCore(), _owner.GetAccessibilitySnapshot());

    internal static string BuildAccessibleName(string? baseName, in FallingNotesRenderer.FallingNotesAccessibilitySnapshot s)
    {
        LocalizationService loc = LocalizationService.Instance;
        string prefix = string.IsNullOrWhiteSpace(baseName)
            ? (s.IsKeyboardOnly ? loc.CanvasKeyboardOnlyName : loc.CanvasFallingNotesName)
            : baseName;
        if (!s.HasSong)
        {
            return LocalizationService.Format(
                s.IsKeyboardOnly ? "Canvas_KeyboardOnlyNoSongSuffix" : "Canvas_NoSongLoadedSuffix",
                prefix);
        }
        string state = LocalizationService.Format(
            "Canvas_FallingNotesStateFormat",
            prefix,
            s.SongTitle,
            FormatPracticeMode(s.Mode),
            FormatPracticeHand(s.Hand),
            s.CurrentBarNumber,
            s.TempoPercent);
        return s.IsKeyboardOnly ? string.Concat(state, ", ", loc.CanvasKeyboardOnlyTag) : state;
    }

    internal static string BuildHelpText(string? baseHelp, in FallingNotesRenderer.FallingNotesAccessibilitySnapshot s)
    {
        LocalizationService loc = LocalizationService.Instance;
        if (s.IsCountingIn && s.CountInTotalBeats > 0)
        {
            return LocalizationService.Format("Canvas_CountInAnnouncementFormat", s.CountInBeatIndex, s.CountInTotalBeats);
        }
        if (s.IsReadyCountdown)
        {
            return LocalizationService.Format("Practice_ReadyCountdownFormat", s.ReadyCountdownRemainingSeconds);
        }
        if (s.IsWaitingForStartKey)
        {
            return FormatStartKeyPrompt(s.WaitStartKeyTargetCount, s.WaitStartKeyPitch);
        }
        if (s.IsWaitingForChord)
        {
            return s.WaitRemainingPitchCount > 0
                ? LocalizationService.Format("Canvas_WaitingForChordRemainingFormat", s.WaitRemainingPitchCount)
                : loc.CanvasWaitingForChord;
        }
        if (s.IsSustainPressed)
        {
            return loc.CanvasHelpFallingNotesSustain;
        }
        return string.IsNullOrWhiteSpace(baseHelp) ? loc.CanvasHelpFallingNotes : baseHelp;
    }

    internal static string FormatPracticeMode(PracticeMode mode) => mode switch
    {
        PracticeMode.PlayAlong => LocalizationService.Instance.ProgressModePlayAlong,
        PracticeMode.Wait => LocalizationService.Instance.ProgressModeWaitMode,
        PracticeMode.Listen => LocalizationService.Instance.ProgressModeListen,
        _ => mode.ToString()
    };

    internal static string FormatPracticeHand(PracticeHand hand) => hand switch
    {
        PracticeHand.Both => LocalizationService.Instance.CanvasHandBoth,
        PracticeHand.Right => LocalizationService.Instance.CanvasHandRight,
        PracticeHand.Left => LocalizationService.Instance.CanvasHandLeft,
        _ => hand.ToString()
    };
}

/// <summary>UI Automation peer for <see cref="SheetMusicControl"/> exposing notation key, meter, bar, and hand state.</summary>
public sealed class SheetMusicAutomationPeer : SkiaCanvasAutomationPeerBase
{
    private static readonly string[] MajorKeys = ["C-flat", "G-flat", "D-flat", "A-flat", "E-flat", "B-flat", "F", "C", "G", "D", "A", "E", "B", "F-sharp", "C-sharp"];
    private static readonly string[] MinorKeys = ["A-flat", "E-flat", "B-flat", "F", "C", "G", "D", "A", "E", "B", "F-sharp", "C-sharp", "G-sharp", "D-sharp", "A-sharp"];
    private readonly SheetMusicControl _owner;

    /// <summary>Initializes a new instance of <see cref="SheetMusicAutomationPeer"/>.</summary>
    public SheetMusicAutomationPeer(SheetMusicControl owner) : base(owner, AutomationControlType.Custom, nameof(SheetMusicControl)) => _owner = owner;

    /// <inheritdoc />
    protected override string GetLocalizedControlTypeCore() => LocalizationService.Instance.CanvasSheetMusicName;
    /// <inheritdoc />
    protected override string GetNameCore() => BuildAccessibleName(base.GetNameCore(), _owner.GetAccessibilitySnapshot());
    /// <inheritdoc />
    protected override string GetHelpTextCore() => BuildHelpText(base.GetHelpTextCore(), _owner.GetAccessibilitySnapshot());

    internal static string BuildAccessibleName(string? baseName, in SheetMusicRenderer.SheetMusicAccessibilitySnapshot s)
    {
        LocalizationService loc = LocalizationService.Instance;
        string prefix = string.IsNullOrWhiteSpace(baseName) ? loc.CanvasSheetMusicName : baseName;
        if (!s.HasScore)
        {
            return LocalizationService.Format("Canvas_NoScoreLoadedSuffix", prefix);
        }
        return LocalizationService.Format(
            "Canvas_SheetMusicStateFormat",
            prefix,
            s.SongTitle,
            FormatKeySignature(s.KeyFifths, s.KeyIsMinor),
            s.TimeNumerator,
            s.TimeDenominator,
            s.CurrentBarNumber,
            s.MeasureCount,
            FallingNotesAutomationPeer.FormatPracticeHand(s.ActiveHand),
            FallingNotesAutomationPeer.FormatPracticeMode(s.Mode));
    }

    internal static string BuildHelpText(string? baseHelp, in SheetMusicRenderer.SheetMusicAccessibilitySnapshot s)
    {
        LocalizationService loc = LocalizationService.Instance;
        string gestureHint = string.IsNullOrWhiteSpace(baseHelp) ? loc.CanvasHelpSheetMusic : baseHelp;
        if (s.IsReadyCountdown)
        {
            return string.Concat(LocalizationService.Format("Practice_ReadyCountdownFormat", s.ReadyCountdownRemainingSeconds), " ", gestureHint);
        }
        if (s.IsWaitingForStartKey)
        {
            return string.Concat(FormatStartKeyPrompt(s.WaitStartKeyTargetCount, s.WaitStartKeyPitch), " ", gestureHint);
        }
        if (s.IsWaitingForChord)
        {
            return string.Concat(loc.CanvasWaitingForChord, ". ", gestureHint);
        }
        return gestureHint;
    }

    internal static string FormatKeySignature(sbyte fifths, bool isMinor)
    {
        LocalizationService loc = LocalizationService.Instance;
        int clamped = Math.Clamp((int)fifths, -7, 7);
        string modeLabel = isMinor ? loc.CanvasKeyMinor : loc.CanvasKeyMajor;
        string keyName = string.Create(loc.CurrentCulture, $"{(isMinor ? MinorKeys : MajorKeys)[clamped + 7]} {modeLabel}");
        if (clamped == 0)
        {
            return keyName;
        }
        int count = Math.Abs(clamped);
        string accidentalText = LocalizationService.Format(
            clamped > 0 ? "Canvas_KeySharpsFormat" : "Canvas_KeyFlatsFormat",
            count);
        if (accidentalText.Contains("sharp(s)", StringComparison.Ordinal))
        {
            accidentalText = accidentalText.Replace("sharp(s)", count == 1 ? "sharp" : "sharps", StringComparison.Ordinal);
        }
        else if (accidentalText.Contains("flat(s)", StringComparison.Ordinal))
        {
            accidentalText = accidentalText.Replace("flat(s)", count == 1 ? "flat" : "flats", StringComparison.Ordinal);
        }
        return string.Create(loc.CurrentCulture, $"{keyName} ({accidentalText})");
    }
}

/// <summary>UI Automation peer for <see cref="TopTimelineControl"/> exposing writable timeline seek progress and loop status.</summary>
public sealed class TopTimelineAutomationPeer : SkiaCanvasAutomationPeerBase, IRangeValueProvider
{
    private readonly TopTimelineControl _owner;

    /// <summary>Initializes a new instance of <see cref="TopTimelineAutomationPeer"/>.</summary>
    public TopTimelineAutomationPeer(TopTimelineControl owner) : base(owner, AutomationControlType.ProgressBar, nameof(TopTimelineControl)) => _owner = owner;

    internal static bool IsRangeValueReadOnly => false;

    /// <inheritdoc />
    public bool IsReadOnly => IsRangeValueReadOnly;
    /// <inheritdoc />
    public double Minimum => 0.0;
    /// <inheritdoc />
    public double Maximum => Math.Max(0.0, _owner.GetAccessibilitySnapshot().DurationMs);
    /// <inheritdoc />
    public double SmallChange => 1000.0;
    /// <inheritdoc />
    public double LargeChange => 5000.0;

    /// <inheritdoc />
    public double Value
    {
        get
        {
            TopTimelineAccessibilitySnapshot s = _owner.GetAccessibilitySnapshot();
            return Math.Clamp(s.CurrentSongMs, 0.0, Math.Max(0.0, s.DurationMs));
        }
    }

    /// <inheritdoc />
    public void SetValue(double value)
    {
        TopTimelineAccessibilitySnapshot s = _owner.GetAccessibilitySnapshot();
        _ = TryApplyRangeSeekValue(value, s.DurationMs, _owner.RequestSeekMs);
    }

    internal static bool TryApplyRangeSeekValue(double value, double durationMs, Action<double> onSeek)
    {
        ArgumentNullException.ThrowIfNull(onSeek);
        if (!double.IsFinite(value) || !double.IsFinite(durationMs) || durationMs <= 0.0)
        {
            return false;
        }
        onSeek(Math.Clamp(value, 0.0, durationMs));
        return true;
    }

    /// <inheritdoc />
    protected override object? GetPatternCore(PatternInterface patternInterface) => patternInterface == PatternInterface.RangeValue ? this : base.GetPatternCore(patternInterface);
    /// <inheritdoc />
    protected override string GetNameCore() => BuildAccessibleName(base.GetNameCore(), _owner.GetAccessibilitySnapshot());
    /// <inheritdoc />
    protected override string GetHelpTextCore() => BuildHelpText(base.GetHelpTextCore(), _owner.GetAccessibilitySnapshot());

    internal static string BuildAccessibleName(string? baseName, in TopTimelineAccessibilitySnapshot s)
    {
        LocalizationService loc = LocalizationService.Instance;
        string prefix = string.IsNullOrWhiteSpace(baseName) ? loc.CanvasTimelineName : baseName;
        if (!s.HasSong)
        {
            return LocalizationService.Format("Canvas_NoSongLoadedSuffix", prefix);
        }
        string loopText = s.IsLoopEnabled && s.LoopStartBar >= 1
            ? LocalizationService.Format("Canvas_TimelineLoopSuffixFormat", s.LoopStartBar, s.LoopEndBar)
            : string.Empty;
        string state = LocalizationService.Format(
            "Canvas_TimelineStateFormat",
            prefix,
            FormatMinutesSeconds(s.CurrentSongMs),
            FormatMinutesSeconds(s.DurationMs),
            s.CurrentBarNumber,
            Math.Max(1, s.TotalBars),
            s.TempoPercent);
        return string.Concat(state, loopText);
    }

    internal static string BuildHelpText(string? baseHelp, in TopTimelineAccessibilitySnapshot s)
    {
        LocalizationService loc = LocalizationService.Instance;
        return !s.HasSong
            ? loc.CanvasHelpTimelineEmpty
            : string.IsNullOrWhiteSpace(baseHelp) ? loc.CanvasHelpTimeline : baseHelp;
    }

    private static string FormatMinutesSeconds(double ms)
    {
        if (!double.IsFinite(ms) || ms <= 0.0)
        {
            return "00:00";
        }
        TimeSpan span = TimeSpan.FromMilliseconds(ms);
        return string.Create(LocalizationService.Instance.CurrentCulture, $"{(int)span.TotalMinutes:D2}:{span.Seconds:D2}");
    }
}

/// <summary>UI Automation peer for <see cref="AccuracyChartControl"/> summarizing recorded accuracy metrics.</summary>
public sealed class AccuracyChartAutomationPeer : SkiaCanvasAutomationPeerBase
{
    private readonly AccuracyChartControl _owner;

    /// <summary>Initializes a new instance of <see cref="AccuracyChartAutomationPeer"/>.</summary>
    public AccuracyChartAutomationPeer(AccuracyChartControl owner) : base(owner, AutomationControlType.Image, nameof(AccuracyChartControl)) => _owner = owner;

    /// <inheritdoc />
    protected override string GetNameCore() => BuildAccessibleName(base.GetNameCore(), _owner.GetAccessibilitySnapshot());
    /// <inheritdoc />
    protected override string GetHelpTextCore() => BuildHelpText(base.GetHelpTextCore(), _owner.GetAccessibilitySnapshot());

    internal static string BuildAccessibleName(string? baseName, in AccuracyChartAccessibilitySnapshot s)
    {
        LocalizationService loc = LocalizationService.Instance;
        string prefix = string.IsNullOrWhiteSpace(baseName) ? loc.CanvasAccuracyChartName : baseName;
        if (s.SessionCount <= 0)
        {
            return LocalizationService.Format("Canvas_AccuracyChartEmptyFormat", prefix);
        }
        CultureInfo culture = loc.CurrentCulture;
        string runs = LocalizationService.FormatCount(
            s.SessionCount,
            "Count_Runs_One",
            "Count_Runs_Two",
            "Count_Runs_Few",
            "Count_Runs_Many");
        string latest = s.LatestAccuracyPercent.HasValue ? s.LatestAccuracyPercent.Value.ToString("F1", culture) : "--";
        string avg = s.AverageAccuracyPercent.HasValue ? s.AverageAccuracyPercent.Value.ToString("F1", culture) : "--";
        string best = s.BestAccuracyPercent.HasValue ? s.BestAccuracyPercent.Value.ToString("F1", culture) : "--";
        return LocalizationService.Format("Canvas_AccuracyChartSummaryFormat", prefix, runs, latest, avg, best);
    }

    internal static string BuildHelpText(string? baseHelp, in AccuracyChartAccessibilitySnapshot s)
    {
        LocalizationService loc = LocalizationService.Instance;
        return s.SessionCount <= 0
            ? loc.CanvasHelpAccuracyChartEmpty
            : !string.IsNullOrWhiteSpace(s.LatestSongTitle)
                ? LocalizationService.Format("Canvas_AccuracyChartLatestRunFormat", s.LatestSongTitle)
                : string.IsNullOrWhiteSpace(baseHelp) ? loc.CanvasHelpAccuracyChart : baseHelp;
    }
}
