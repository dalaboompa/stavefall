using System.Globalization;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Stavefall.Core.Engine;
using Stavefall.Core.Models;

namespace Stavefall.App.Controls;

/// <summary>Snapshot of accuracy chart metrics exposed to UI Automation.</summary>
internal readonly record struct AccuracyChartAccessibilitySnapshot(
    int SessionCount,
    double? LatestAccuracyPercent,
    double? AverageAccuracyPercent,
    double? BestAccuracyPercent,
    string LatestSongTitle);

/// <summary>Snapshot of top timeline state exposed to UI Automation.</summary>
internal readonly record struct TopTimelineAccessibilitySnapshot(
    bool HasSong,
    string SongTitle,
    double CurrentSongMs,
    double DurationMs,
    int TempoPercent,
    int CurrentBarNumber,
    int TotalBars,
    bool IsLoopEnabled,
    int LoopStartBar,
    int LoopEndBar);

/// <summary>UI Automation peer for <see cref="FallingNotesControl"/> exposing live practice and keyboard state.</summary>
public sealed class FallingNotesAutomationPeer : FrameworkElementAutomationPeer
{
    private readonly FallingNotesControl _owner;

    /// <summary>Initializes a new instance of <see cref="FallingNotesAutomationPeer"/>.</summary>
    public FallingNotesAutomationPeer(FallingNotesControl owner)
        : base(owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _owner = owner;
    }

    /// <inheritdoc />
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;

    /// <inheritdoc />
    protected override string GetClassNameCore() => nameof(FallingNotesControl);

    /// <inheritdoc />
    protected override bool IsControlElementCore() => true;

    /// <inheritdoc />
    protected override bool IsContentElementCore() => true;

    /// <inheritdoc />
    protected override string GetNameCore() =>
        BuildAccessibleName(base.GetNameCore(), _owner.GetAccessibilitySnapshot());

    /// <inheritdoc />
    protected override string GetHelpTextCore() =>
        BuildHelpText(base.GetHelpTextCore(), _owner.GetAccessibilitySnapshot());

    internal static string BuildAccessibleName(string? baseName, in FallingNotesRenderer.FallingNotesAccessibilitySnapshot snapshot)
    {
        string prefix = string.IsNullOrWhiteSpace(baseName)
            ? (snapshot.IsKeyboardOnly ? "88-key interactive piano keyboard" : "Falling notes and interactive 88-key piano keyboard")
            : baseName;

        if (!snapshot.HasSong)
        {
            return snapshot.IsKeyboardOnly
                ? $"{prefix} — Keyboard only, no song loaded"
                : $"{prefix} — No song loaded";
        }

        string modeText = FormatPracticeMode(snapshot.Mode);
        string handText = FormatPracticeHand(snapshot.Hand);
        string viewSuffix = snapshot.IsKeyboardOnly ? ", keyboard only" : string.Empty;
        return string.Create(
            CultureInfo.CurrentCulture,
            $"{prefix} — {snapshot.SongTitle}, {modeText}, {handText}, Bar {snapshot.CurrentBarNumber}, {snapshot.TempoPercent}% tempo{viewSuffix}");
    }

    internal static string BuildHelpText(string? baseHelp, in FallingNotesRenderer.FallingNotesAccessibilitySnapshot snapshot)
    {
        if (snapshot.IsCountingIn && snapshot.CountInTotalBeats > 0)
        {
            return string.Create(
                CultureInfo.CurrentCulture,
                $"Count-in beat {snapshot.CountInBeatIndex} of {snapshot.CountInTotalBeats}.");
        }

        if (snapshot.IsReadyCountdown)
        {
            return string.Create(
                CultureInfo.CurrentCulture,
                $"Starting in {snapshot.ReadyCountdownRemainingSeconds} seconds.");
        }

        if (snapshot.IsWaitingForStartKey)
        {
            if (snapshot.WaitStartKeyTargetCount == 1 && snapshot.WaitStartKeyPitch is >= 0 and < 128)
            {
                return string.Create(
                    CultureInfo.CurrentCulture,
                    $"Press {SkiaRenderCache.NoteNames[snapshot.WaitStartKeyPitch]} to start.");
            }
            return snapshot.WaitStartKeyTargetCount > 1
                ? "Press the highlighted keys to start."
                : "Press the highlighted key to start.";
        }

        if (snapshot.IsWaitingForChord)
        {
            return snapshot.WaitRemainingPitchCount > 0
                ? string.Create(CultureInfo.CurrentCulture, $"Waiting for chord, {snapshot.WaitRemainingPitchCount} note(s) remaining.")
                : "Waiting for chord.";
        }

        if (snapshot.IsSustainPressed)
        {
            return "Sustain pedal active. Tap or drag piano keys to play notes.";
        }

        return string.IsNullOrWhiteSpace(baseHelp)
            ? "Tap or drag piano keys to play notes."
            : baseHelp;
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
public sealed class SheetMusicAutomationPeer : FrameworkElementAutomationPeer
{
    private readonly SheetMusicControl _owner;

    /// <summary>Initializes a new instance of <see cref="SheetMusicAutomationPeer"/>.</summary>
    public SheetMusicAutomationPeer(SheetMusicControl owner)
        : base(owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _owner = owner;
    }

    /// <inheritdoc />
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Custom;

    /// <inheritdoc />
    protected override string GetClassNameCore() => nameof(SheetMusicControl);

    /// <inheritdoc />
    protected override bool IsControlElementCore() => true;

    /// <inheritdoc />
    protected override bool IsContentElementCore() => true;

    /// <inheritdoc />
    protected override string GetNameCore() =>
        BuildAccessibleName(base.GetNameCore(), _owner.GetAccessibilitySnapshot());

    /// <inheritdoc />
    protected override string GetHelpTextCore() =>
        BuildHelpText(base.GetHelpTextCore(), _owner.GetAccessibilitySnapshot());

    internal static string BuildAccessibleName(string? baseName, in SheetMusicRenderer.SheetMusicAccessibilitySnapshot snapshot)
    {
        string prefix = string.IsNullOrWhiteSpace(baseName)
            ? "Grand staff sheet music notation canvas"
            : baseName;

        if (!snapshot.HasScore)
        {
            return $"{prefix} — No score loaded";
        }

        string keyText = FormatKeySignature(snapshot.KeyFifths, snapshot.KeyIsMinor);
        string handText = FallingNotesAutomationPeer.FormatPracticeHand(snapshot.ActiveHand);
        string modeText = FallingNotesAutomationPeer.FormatPracticeMode(snapshot.Mode);
        return string.Create(
            CultureInfo.CurrentCulture,
            $"{prefix} — {snapshot.SongTitle}, {keyText}, {snapshot.TimeNumerator}/{snapshot.TimeDenominator} time, Bar {snapshot.CurrentBarNumber} of {snapshot.MeasureCount}, {handText}, {modeText}");
    }

    internal static string BuildHelpText(string? baseHelp, in SheetMusicRenderer.SheetMusicAccessibilitySnapshot snapshot)
    {
        if (snapshot.IsReadyCountdown)
        {
            return string.Create(
                CultureInfo.CurrentCulture,
                $"Starting in {snapshot.ReadyCountdownRemainingSeconds} seconds. Drag or Shift+wheel to pan; pinch or Ctrl+wheel to zoom.");
        }

        if (snapshot.IsWaitingForStartKey)
        {
            string prompt = snapshot.WaitStartKeyTargetCount == 1 && snapshot.WaitStartKeyPitch is >= 0 and < 128
                ? $"Press {SkiaRenderCache.NoteNames[snapshot.WaitStartKeyPitch]} to start."
                : snapshot.WaitStartKeyTargetCount > 1
                    ? "Press the highlighted keys to start."
                    : "Press the highlighted key to start.";
            return $"{prompt} Drag or Shift+wheel to pan; pinch or Ctrl+wheel to zoom.";
        }

        if (snapshot.IsWaitingForChord)
        {
            return "Waiting for chord. Drag or Shift+wheel to pan; pinch or Ctrl+wheel to zoom.";
        }

        return string.IsNullOrWhiteSpace(baseHelp)
            ? "Drag or Shift+wheel to pan; pinch or Ctrl+wheel to zoom."
            : baseHelp;
    }

    internal static string FormatKeySignature(sbyte fifths, bool isMinor)
    {
        int clamped = Math.Clamp((int)fifths, -7, 7);
        string keyName = isMinor
            ? clamped switch
            {
                -7 => "A-flat minor",
                -6 => "E-flat minor",
                -5 => "B-flat minor",
                -4 => "F minor",
                -3 => "C minor",
                -2 => "G minor",
                -1 => "D minor",
                0 => "A minor",
                1 => "E minor",
                2 => "B minor",
                3 => "F-sharp minor",
                4 => "C-sharp minor",
                5 => "G-sharp minor",
                6 => "D-sharp minor",
                7 => "A-sharp minor",
                _ => "A minor"
            }
            : clamped switch
            {
                -7 => "C-flat major",
                -6 => "G-flat major",
                -5 => "D-flat major",
                -4 => "A-flat major",
                -3 => "E-flat major",
                -2 => "B-flat major",
                -1 => "F major",
                0 => "C major",
                1 => "G major",
                2 => "D major",
                3 => "A major",
                4 => "E major",
                5 => "B major",
                6 => "F-sharp major",
                7 => "C-sharp major",
                _ => "C major"
            };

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
public sealed class TopTimelineAutomationPeer : FrameworkElementAutomationPeer, IRangeValueProvider
{
    private readonly TopTimelineControl _owner;

    /// <summary>Initializes a new instance of <see cref="TopTimelineAutomationPeer"/>.</summary>
    public TopTimelineAutomationPeer(TopTimelineControl owner)
        : base(owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _owner = owner;
    }

    /// <inheritdoc />
    public bool IsReadOnly => true;

    /// <inheritdoc />
    public double Minimum => 0.0;

    /// <inheritdoc />
    public double Maximum => Math.Max(0.0, _owner.GetAccessibilitySnapshot().DurationMs);

    /// <inheritdoc />
    public double Value
    {
        get
        {
            TopTimelineAccessibilitySnapshot snapshot = _owner.GetAccessibilitySnapshot();
            double max = Math.Max(0.0, snapshot.DurationMs);
            return Math.Clamp(snapshot.CurrentSongMs, 0.0, max);
        }
    }

    /// <inheritdoc />
    public double SmallChange => 1000.0;

    /// <inheritdoc />
    public double LargeChange => 5000.0;

    /// <inheritdoc />
    public void SetValue(double value) =>
        throw new InvalidOperationException("TopTimelineControl range value is read-only for UI Automation.");

    /// <inheritdoc />
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ProgressBar;

    /// <inheritdoc />
    protected override string GetClassNameCore() => nameof(TopTimelineControl);

    /// <inheritdoc />
    protected override bool IsControlElementCore() => true;

    /// <inheritdoc />
    protected override bool IsContentElementCore() => true;

    /// <inheritdoc />
    protected override object? GetPatternCore(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.RangeValue ? this : base.GetPatternCore(patternInterface);

    /// <inheritdoc />
    protected override string GetNameCore() =>
        BuildAccessibleName(base.GetNameCore(), _owner.GetAccessibilitySnapshot());

    /// <inheritdoc />
    protected override string GetHelpTextCore() =>
        BuildHelpText(base.GetHelpTextCore(), _owner.GetAccessibilitySnapshot());

    internal static string BuildAccessibleName(string? baseName, in TopTimelineAccessibilitySnapshot snapshot)
    {
        string prefix = string.IsNullOrWhiteSpace(baseName)
            ? "Song overview timeline"
            : baseName;

        if (!snapshot.HasSong)
        {
            return $"{prefix} — No song loaded";
        }

        string elapsed = FormatMinutesSeconds(snapshot.CurrentSongMs);
        string total = FormatMinutesSeconds(snapshot.DurationMs);
        string loopText = snapshot.IsLoopEnabled && snapshot.LoopStartBar >= 1
            ? string.Create(CultureInfo.CurrentCulture, $", Loop bars {snapshot.LoopStartBar} to {snapshot.LoopEndBar}")
            : string.Empty;

        return string.Create(
            CultureInfo.CurrentCulture,
            $"{prefix} — {elapsed} of {total}, Bar {snapshot.CurrentBarNumber} of {Math.Max(1, snapshot.TotalBars)}, {snapshot.TempoPercent}% tempo{loopText}");
    }

    internal static string BuildHelpText(string? baseHelp, in TopTimelineAccessibilitySnapshot snapshot)
    {
        if (!snapshot.HasSong)
        {
            return "Load a song to seek or loop bars on the timeline.";
        }

        return string.IsNullOrWhiteSpace(baseHelp)
            ? "Click or drag to seek; Shift-drag, right-drag, or press and hold to set a bar loop."
            : baseHelp;
    }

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
public sealed class AccuracyChartAutomationPeer : FrameworkElementAutomationPeer
{
    private readonly AccuracyChartControl _owner;

    /// <summary>Initializes a new instance of <see cref="AccuracyChartAutomationPeer"/>.</summary>
    public AccuracyChartAutomationPeer(AccuracyChartControl owner)
        : base(owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _owner = owner;
    }

    /// <inheritdoc />
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;

    /// <inheritdoc />
    protected override string GetClassNameCore() => nameof(AccuracyChartControl);

    /// <inheritdoc />
    protected override bool IsControlElementCore() => true;

    /// <inheritdoc />
    protected override bool IsContentElementCore() => true;

    /// <inheritdoc />
    protected override string GetNameCore() =>
        BuildAccessibleName(base.GetNameCore(), _owner.GetAccessibilitySnapshot());

    /// <inheritdoc />
    protected override string GetHelpTextCore() =>
        BuildHelpText(base.GetHelpTextCore(), _owner.GetAccessibilitySnapshot());

    internal static string BuildAccessibleName(string? baseName, in AccuracyChartAccessibilitySnapshot snapshot)
    {
        string prefix = string.IsNullOrWhiteSpace(baseName)
            ? "Practice accuracy history chart"
            : baseName;

        if (snapshot.SessionCount <= 0)
        {
            return $"{prefix} — No graded practice runs recorded yet";
        }

        string latestText = snapshot.LatestAccuracyPercent.HasValue
            ? string.Create(CultureInfo.CurrentCulture, $", latest {snapshot.LatestAccuracyPercent.Value:F1}%")
            : string.Empty;
        string avgText = snapshot.AverageAccuracyPercent.HasValue
            ? string.Create(CultureInfo.CurrentCulture, $", average {snapshot.AverageAccuracyPercent.Value:F1}%")
            : string.Empty;
        string bestText = snapshot.BestAccuracyPercent.HasValue
            ? string.Create(CultureInfo.CurrentCulture, $", best {snapshot.BestAccuracyPercent.Value:F1}%")
            : string.Empty;
        string runsLabel = snapshot.SessionCount == 1 ? "1 session" : string.Create(CultureInfo.CurrentCulture, $"{snapshot.SessionCount} sessions");

        return $"{prefix} — {runsLabel}{latestText}{avgText}{bestText}";
    }

    internal static string BuildHelpText(string? baseHelp, in AccuracyChartAccessibilitySnapshot snapshot)
    {
        if (snapshot.SessionCount <= 0)
        {
            return "Complete a graded practice session to populate the accuracy trend chart.";
        }

        if (!string.IsNullOrWhiteSpace(snapshot.LatestSongTitle))
        {
            return string.Create(CultureInfo.CurrentCulture, $"Latest recorded run: {snapshot.LatestSongTitle}.");
        }

        return string.IsNullOrWhiteSpace(baseHelp)
            ? "Displays chronological practice accuracy percentages."
            : baseHelp;
    }
}
