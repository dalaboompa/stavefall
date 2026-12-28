using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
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
            ? string.Create(CultureInfo.CurrentCulture, $"Press {SkiaRenderCache.NoteNames[pitch]} to start.")
            : targetCount > 1 ? "Press the highlighted keys to start." : "Press the highlighted key to start.";
}

/// <summary>UI Automation peer for <see cref="FallingNotesControl"/> exposing live practice and keyboard state.</summary>
public sealed class FallingNotesAutomationPeer : SkiaCanvasAutomationPeerBase
{
    private readonly FallingNotesControl _owner;

    /// <summary>Initializes a new instance of <see cref="FallingNotesAutomationPeer"/>.</summary>
    public FallingNotesAutomationPeer(FallingNotesControl owner) : base(owner, AutomationControlType.Pane, nameof(FallingNotesControl)) => _owner = owner;

    /// <inheritdoc />
    protected override string GetNameCore() => BuildAccessibleName(base.GetNameCore(), _owner.GetAccessibilitySnapshot());
    /// <inheritdoc />
    protected override string GetHelpTextCore() => BuildHelpText(base.GetHelpTextCore(), _owner.GetAccessibilitySnapshot());

    internal static string BuildAccessibleName(string? baseName, in FallingNotesRenderer.FallingNotesAccessibilitySnapshot s)
    {
        string prefix = string.IsNullOrWhiteSpace(baseName)
            ? (s.IsKeyboardOnly ? "88-key interactive piano keyboard" : "Falling notes and interactive 88-key piano keyboard")
            : baseName;
        if (!s.HasSong)
        {
            return s.IsKeyboardOnly ? $"{prefix} — Keyboard only, no song loaded" : $"{prefix} — No song loaded";
        }
        return string.Create(
            CultureInfo.CurrentCulture,
            $"{prefix} — {s.SongTitle}, {FormatPracticeMode(s.Mode)}, {FormatPracticeHand(s.Hand)}, Bar {s.CurrentBarNumber}, {s.TempoPercent}% tempo{(s.IsKeyboardOnly ? ", keyboard only" : string.Empty)}");
    }

    internal static string BuildHelpText(string? baseHelp, in FallingNotesRenderer.FallingNotesAccessibilitySnapshot s)
    {
        if (s.IsCountingIn && s.CountInTotalBeats > 0)
        {
            return string.Create(CultureInfo.CurrentCulture, $"Count-in beat {s.CountInBeatIndex} of {s.CountInTotalBeats}.");
        }
        if (s.IsReadyCountdown)
        {
            return string.Create(CultureInfo.CurrentCulture, $"Starting in {s.ReadyCountdownRemainingSeconds} seconds.");
        }
        if (s.IsWaitingForStartKey)
        {
            return FormatStartKeyPrompt(s.WaitStartKeyTargetCount, s.WaitStartKeyPitch);
        }
        if (s.IsWaitingForChord)
        {
            return s.WaitRemainingPitchCount > 0
                ? string.Create(CultureInfo.CurrentCulture, $"Waiting for chord, {s.WaitRemainingPitchCount} note(s) remaining.")
                : "Waiting for chord.";
        }
        if (s.IsSustainPressed)
        {
            return "Sustain pedal active. Tap or drag piano keys to play notes.";
        }
        return string.IsNullOrWhiteSpace(baseHelp) ? "Tap or drag piano keys to play notes." : baseHelp;
    }

    internal static string FormatPracticeMode(PracticeMode mode) => mode switch
    {
        PracticeMode.PlayAlong => "Play Along",
        PracticeMode.Wait => "Wait",
        PracticeMode.Listen => "Listen",
        _ => mode.ToString()
    };

    internal static string FormatPracticeHand(PracticeHand hand) => hand switch
    {
        PracticeHand.Both => "Both hands",
        PracticeHand.Right => "Right hand",
        PracticeHand.Left => "Left hand",
        _ => hand.ToString()
    };
}

/// <summary>UI Automation peer for <see cref="SheetMusicControl"/> exposing notation key, meter, bar, and hand state.</summary>
public sealed class SheetMusicAutomationPeer : SkiaCanvasAutomationPeerBase
{
    private static readonly string[] MajorKeys = ["C-flat", "G-flat", "D-flat", "A-flat", "E-flat", "B-flat", "F", "C", "G", "D", "A", "E", "B", "F-sharp", "C-sharp"];
    private static readonly string[] MinorKeys = ["A-flat", "E-flat", "B-flat", "F", "C", "G", "D", "A", "E", "B", "F-sharp", "C-sharp", "G-sharp", "D-sharp", "A-sharp"];
    private const string GestureHint = "Drag or Shift+wheel to pan; pinch or Ctrl+wheel to zoom.";
    private readonly SheetMusicControl _owner;

    /// <summary>Initializes a new instance of <see cref="SheetMusicAutomationPeer"/>.</summary>
    public SheetMusicAutomationPeer(SheetMusicControl owner) : base(owner, AutomationControlType.Custom, nameof(SheetMusicControl)) => _owner = owner;

    /// <inheritdoc />
    protected override string GetNameCore() => BuildAccessibleName(base.GetNameCore(), _owner.GetAccessibilitySnapshot());
    /// <inheritdoc />
    protected override string GetHelpTextCore() => BuildHelpText(base.GetHelpTextCore(), _owner.GetAccessibilitySnapshot());

    internal static string BuildAccessibleName(string? baseName, in SheetMusicRenderer.SheetMusicAccessibilitySnapshot s)
    {
        string prefix = string.IsNullOrWhiteSpace(baseName) ? "Grand staff sheet music notation canvas" : baseName;
        if (!s.HasScore)
        {
            return $"{prefix} — No score loaded";
        }
        return string.Create(
            CultureInfo.CurrentCulture,
            $"{prefix} — {s.SongTitle}, {FormatKeySignature(s.KeyFifths, s.KeyIsMinor)}, {s.TimeNumerator}/{s.TimeDenominator} time, Bar {s.CurrentBarNumber} of {s.MeasureCount}, {FallingNotesAutomationPeer.FormatPracticeHand(s.ActiveHand)}, {FallingNotesAutomationPeer.FormatPracticeMode(s.Mode)}");
    }

    internal static string BuildHelpText(string? baseHelp, in SheetMusicRenderer.SheetMusicAccessibilitySnapshot s)
    {
        if (s.IsReadyCountdown)
        {
            return string.Create(CultureInfo.CurrentCulture, $"Starting in {s.ReadyCountdownRemainingSeconds} seconds. {GestureHint}");
        }
        if (s.IsWaitingForStartKey)
        {
            return $"{FormatStartKeyPrompt(s.WaitStartKeyTargetCount, s.WaitStartKeyPitch)} {GestureHint}";
        }
        if (s.IsWaitingForChord)
        {
            return $"Waiting for chord. {GestureHint}";
        }
        return string.IsNullOrWhiteSpace(baseHelp) ? GestureHint : baseHelp;
    }

    internal static string FormatKeySignature(sbyte fifths, bool isMinor)
    {
        int clamped = Math.Clamp((int)fifths, -7, 7);
        string keyName = $"{(isMinor ? MinorKeys : MajorKeys)[clamped + 7]} {(isMinor ? "minor" : "major")}";
        if (clamped == 0)
        {
            return keyName;
        }
        int count = Math.Abs(clamped);
        string kind = clamped > 0 ? (count == 1 ? "sharp" : "sharps") : (count == 1 ? "flat" : "flats");
        return string.Create(CultureInfo.CurrentCulture, $"{keyName} ({count} {kind})");
    }
}

/// <summary>UI Automation peer for <see cref="TopTimelineControl"/> exposing timeline progress and loop status.</summary>
public sealed class TopTimelineAutomationPeer : SkiaCanvasAutomationPeerBase, IRangeValueProvider
{
    private readonly TopTimelineControl _owner;

    /// <summary>Initializes a new instance of <see cref="TopTimelineAutomationPeer"/>.</summary>
    public TopTimelineAutomationPeer(TopTimelineControl owner) : base(owner, AutomationControlType.ProgressBar, nameof(TopTimelineControl)) => _owner = owner;

    /// <inheritdoc />
    public bool IsReadOnly => true;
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
    public void SetValue(double value) => throw new InvalidOperationException("TopTimelineControl range value is read-only for UI Automation.");
    /// <inheritdoc />
    protected override object? GetPatternCore(PatternInterface patternInterface) => patternInterface == PatternInterface.RangeValue ? this : base.GetPatternCore(patternInterface);
    /// <inheritdoc />
    protected override string GetNameCore() => BuildAccessibleName(base.GetNameCore(), _owner.GetAccessibilitySnapshot());
    /// <inheritdoc />
    protected override string GetHelpTextCore() => BuildHelpText(base.GetHelpTextCore(), _owner.GetAccessibilitySnapshot());

    internal static string BuildAccessibleName(string? baseName, in TopTimelineAccessibilitySnapshot s)
    {
        string prefix = string.IsNullOrWhiteSpace(baseName) ? "Song overview timeline" : baseName;
        if (!s.HasSong)
        {
            return $"{prefix} — No song loaded";
        }
        string loopText = s.IsLoopEnabled && s.LoopStartBar >= 1
            ? string.Create(CultureInfo.CurrentCulture, $", Loop bars {s.LoopStartBar} to {s.LoopEndBar}")
            : string.Empty;
        return string.Create(
            CultureInfo.CurrentCulture,
            $"{prefix} — {FormatMinutesSeconds(s.CurrentSongMs)} of {FormatMinutesSeconds(s.DurationMs)}, Bar {s.CurrentBarNumber} of {Math.Max(1, s.TotalBars)}, {s.TempoPercent}% tempo{loopText}");
    }

    internal static string BuildHelpText(string? baseHelp, in TopTimelineAccessibilitySnapshot s) =>
        !s.HasSong
            ? "Load a song to seek or loop bars on the timeline."
            : string.IsNullOrWhiteSpace(baseHelp) ? "Click or drag to seek; Shift-drag, right-drag, or press and hold to set a bar loop." : baseHelp;

    private static string FormatMinutesSeconds(double ms)
    {
        if (!double.IsFinite(ms) || ms <= 0.0)
        {
            return "00:00";
        }
        TimeSpan span = TimeSpan.FromMilliseconds(ms);
        return string.Create(CultureInfo.CurrentCulture, $"{(int)span.TotalMinutes:D2}:{span.Seconds:D2}");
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
        string prefix = string.IsNullOrWhiteSpace(baseName) ? "Practice accuracy history chart" : baseName;
        if (s.SessionCount <= 0)
        {
            return $"{prefix} — No graded practice runs recorded yet";
        }
        string latest = s.LatestAccuracyPercent.HasValue ? string.Create(CultureInfo.CurrentCulture, $", latest {s.LatestAccuracyPercent.Value:F1}%") : string.Empty;
        string avg = s.AverageAccuracyPercent.HasValue ? string.Create(CultureInfo.CurrentCulture, $", average {s.AverageAccuracyPercent.Value:F1}%") : string.Empty;
        string best = s.BestAccuracyPercent.HasValue ? string.Create(CultureInfo.CurrentCulture, $", best {s.BestAccuracyPercent.Value:F1}%") : string.Empty;
        string runs = s.SessionCount == 1 ? "1 session" : string.Create(CultureInfo.CurrentCulture, $"{s.SessionCount} sessions");
        return $"{prefix} — {runs}{latest}{avg}{best}";
    }

    internal static string BuildHelpText(string? baseHelp, in AccuracyChartAccessibilitySnapshot s) =>
        s.SessionCount <= 0
            ? "Complete a graded practice session to populate the accuracy trend chart."
            : !string.IsNullOrWhiteSpace(s.LatestSongTitle)
                ? string.Create(CultureInfo.CurrentCulture, $"Latest recorded run: {s.LatestSongTitle}.")
                : string.IsNullOrWhiteSpace(baseHelp) ? "Displays chronological practice accuracy percentages." : baseHelp;
}
