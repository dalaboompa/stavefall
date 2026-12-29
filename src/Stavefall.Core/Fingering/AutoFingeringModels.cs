using Stavefall.Core.Models;

namespace Stavefall.Core.Fingering;

/// <summary>Discrete pianist hand-size presets matching <c>marcomusy/pianoplayer</c> v3.0.2.</summary>
public enum HandSize
{
    /// <summary>Extra-extra-small hand (scale factor 0.33; max span ~6.9 cm).</summary>
    XXS = 0,
    /// <summary>Extra-small hand (scale factor 0.46; max span ~9.7 cm).</summary>
    XS = 1,
    /// <summary>Small hand (scale factor 0.64; max span ~13.4 cm).</summary>
    S = 2,
    /// <summary>Medium hand (default; scale factor 0.82; max span ~17.2 cm).</summary>
    M = 3,
    /// <summary>Large hand (scale factor 1.00; max span ~21.0 cm).</summary>
    L = 4,
    /// <summary>Extra-large hand (scale factor 1.10; max span ~23.1 cm).</summary>
    XL = 5,
    /// <summary>Extra-extra-large hand (scale factor 1.20; max span ~25.2 cm).</summary>
    XXL = 6
}

/// <summary>Provides physical scaling factors and span measurements for each <see cref="HandSize"/> preset.</summary>
public static class HandSizeMetadata
{
    /// <summary>Baseline maximum thumb-to-pinky span in centimeters at size factor <c>1.0</c> (<see cref="HandSize.L"/>).</summary>
    public const double BaseMaxSpanCm = 21.0;
    /// <summary>Baseline relaxed thumb-to-pinky span in centimeters at size factor <c>1.0</c> (<c>5.6 - (-7.0) = 12.6 cm</c>).</summary>
    public const double BaseRelaxedSpanCm = 12.6;
    /// <summary>Ordered list of all supported <see cref="HandSize"/> presets from smallest to largest.</summary>
    public static IReadOnlyList<HandSize> AllSizes { get; } = [HandSize.XXS, HandSize.XS, HandSize.S, HandSize.M, HandSize.L, HandSize.XL, HandSize.XXL];

    /// <summary>Returns the upstream <c>pianoplayer</c> v3.0.2 hand-size scaling factor for <paramref name="size"/>.</summary>
    public static double GetSizeFactor(HandSize size)
        => size switch
        {
            HandSize.XXS => 0.33,
            HandSize.XS => 0.46,
            HandSize.S => 0.64,
            HandSize.M => 0.82,
            HandSize.L => 1.0,
            HandSize.XL => 1.1,
            HandSize.XXL => 1.2,
            _ => 0.82
        };

    /// <summary>Returns the approximate maximum thumb-to-pinky span in centimeters (<c>21.0 * factor</c>).</summary>
    public static double GetMaxSpanCm(HandSize size) => BaseMaxSpanCm * GetSizeFactor(size);
    /// <summary>Returns the approximate relaxed thumb-to-pinky span in centimeters (<c>12.6 * factor</c>).</summary>
    public static double GetRelaxedSpanCm(HandSize size) => BaseRelaxedSpanCm * GetSizeFactor(size);
}

/// <summary>Selects which hand or hands receive generated fingerings during an Auto Fingering run.</summary>
public enum AutoFingeringHandScope
{
    /// <summary>Generate fingerings for both right and left hands.</summary>
    BothHands = 0,
    /// <summary>Generate fingerings for right-hand notes only.</summary>
    RightOnly = 1,
    /// <summary>Generate fingerings for left-hand notes only.</summary>
    LeftOnly = 2
}

/// <summary>Controls how pre-existing fingerings in the target scope are handled during Auto Fingering.</summary>
public enum ExistingFingeringPolicy
{
    /// <summary>Keep valid existing fingerings (<c>1..5</c>) as fixed anchors and optimize surrounding notes around them.</summary>
    KeepAsAnchors = 0,
    /// <summary>Ignore existing fingerings in the targeted hand(s) and bar range and compute fresh fingerings.</summary>
    ReplaceAll = 1
}

/// <summary>Configuration options for <see cref="PianoPlayerAutoFingerer"/>.</summary>
public sealed record AutoFingeringOptions
{
    /// <summary>Default lookahead search depth (<c>0</c> = automatic depth selection).</summary>
    public const int DefaultDepth = 0;
    /// <summary>Minimum allowed explicit manual lookahead depth.</summary>
    public const int MinManualDepth = 5;
    /// <summary>Maximum allowed explicit manual lookahead depth.</summary>
    public const int MaxManualDepth = 9;
    /// <summary>Default onset stagger in quarter-note beats used to sequence simultaneous chord notes.</summary>
    public const double DefaultChordNoteStaggerBeats = 0.05;

    /// <summary>Gets the pianist hand-size preset (default <see cref="HandSize.M"/>).</summary>
    public HandSize HandSize { get; init; } = HandSize.M;
    /// <summary>Gets the combinatorial lookahead depth (<c>0</c> for automatic selection, or <c>5..9</c>).</summary>
    public int Depth { get; init; } = DefaultDepth;
    /// <summary>Gets which hand or hands to process (default <see cref="AutoFingeringHandScope.BothHands"/>).</summary>
    public AutoFingeringHandScope HandScope { get; init; } = AutoFingeringHandScope.BothHands;
    /// <summary>Gets how existing fingerings are handled (default <see cref="ExistingFingeringPolicy.KeepAsAnchors"/>).</summary>
    public ExistingFingeringPolicy ExistingPolicy { get; init; } = ExistingFingeringPolicy.KeepAsAnchors;
    /// <summary>Gets an optional override map of existing per-note fingerings (<c>1..5</c>) to use instead of <see cref="SongModel.NoteFingerings"/>.</summary>
    public IReadOnlyDictionary<int, byte>? ExistingFingerings
    {
        get; init;
    }
    /// <summary>Gets the optional inclusive 1-based starting bar number, or <see langword="null"/> to start at bar 1.</summary>
    public int? StartBar
    {
        get; init;
    }
    /// <summary>Gets the optional inclusive 1-based ending bar number, or <see langword="null"/> to process through the final bar.</summary>
    public int? EndBar
    {
        get; init;
    }
    /// <summary>Gets the small onset stagger in quarter-note beats applied across notes within a simultaneous chord (default <c>0.05</c>).</summary>
    public double ChordNoteStaggerBeats { get; init; } = DefaultChordNoteStaggerBeats;
    /// <summary>Gets a value indicating whether finger posture memory blending is enabled across consecutive notes (default <see langword="false"/>).</summary>
    public bool PreservePostureMemory
    {
        get; init;
    }
    /// <summary>Gets a value indicating whether to reproduce upstream <c>pianoplayer</c> v3.0.2's inverted chord-stretch scaling (<c>|dx| * hf / 0.8</c>).</summary>
    public bool UseUpstreamChordStretchQuirk
    {
        get; init;
    }

    /// <summary>Returns a copy of these options with all parameters validated and clamped to supported ranges.</summary>
    public AutoFingeringOptions Normalize()
    {
        int? startBar = StartBar.HasValue ? Math.Max(1, StartBar.Value) : null, endBar = EndBar.HasValue ? Math.Max(1, EndBar.Value) : null;
        if (startBar.HasValue && endBar.HasValue && startBar.Value > endBar.Value)
        {
            (startBar, endBar) = (endBar, startBar);
        }
        return this with
        {
            HandSize = Enum.IsDefined(HandSize) ? HandSize : HandSize.M,
            Depth = NormalizeDepth(Depth),
            HandScope = Enum.IsDefined(HandScope) ? HandScope : AutoFingeringHandScope.BothHands,
            ExistingPolicy = Enum.IsDefined(ExistingPolicy) ? ExistingPolicy : ExistingFingeringPolicy.KeepAsAnchors,
            StartBar = startBar,
            EndBar = endBar,
            ChordNoteStaggerBeats = double.IsFinite(ChordNoteStaggerBeats) ? Math.Max(0.0, ChordNoteStaggerBeats) : DefaultChordNoteStaggerBeats
        };
    }

    /// <summary>Normalizes a requested search depth to <c>0</c> (auto) or <c>[5, 9]</c>.</summary>
    public static int NormalizeDepth(int depth) => depth <= 0 ? DefaultDepth : Math.Clamp(depth, MinManualDepth, MaxManualDepth);
}

/// <summary>Progress snapshot reported during an Auto Fingering calculation.</summary>
public readonly record struct AutoFingeringProgress(HandAssignment CurrentHand, int ProcessedNotes, int TotalNotes, int CurrentBarNumber)
{
    /// <summary>Gets normalized completion progress in <c>[0.0, 1.0]</c>.</summary>
    public double ProgressFraction => TotalNotes > 0 ? Math.Clamp((double)ProcessedNotes / TotalNotes, 0.0, 1.0) : 1.0;
}

/// <summary>Immutable result returned by <see cref="PianoPlayerAutoFingerer"/>.</summary>
public sealed record AutoFingeringResult(
    IReadOnlyDictionary<int, byte> Fingerings,
    int AnnotatedNoteCount,
    int AnchoredNoteCount,
    int RightHandCount,
    int LeftHandCount,
    HandSize HandSize,
    int Depth,
    AutoFingeringHandScope HandScope = AutoFingeringHandScope.BothHands,
    ExistingFingeringPolicy ExistingPolicy = ExistingFingeringPolicy.KeepAsAnchors,
    int? StartBar = null,
    int? EndBar = null)
{
    /// <summary>Counts notes whose valid fingering (<c>1..5</c>) was added, removed, or changed between <paramref name="before"/> and <paramref name="after"/>.</summary>
    public static int CountChangedNotes(IReadOnlyDictionary<int, byte>? before, IReadOnlyDictionary<int, byte>? after)
    {
        int changed = 0;
        if (after is { Count: > 0 })
        {
            foreach (KeyValuePair<int, byte> kvp in after)
            {
                if (kvp.Key < 0 || kvp.Value is < 1 or > 5)
                {
                    continue;
                }
                if (before is null || !before.TryGetValue(kvp.Key, out byte prev) || prev != kvp.Value)
                {
                    changed++;
                }
            }
        }
        if (before is { Count: > 0 })
        {
            foreach (KeyValuePair<int, byte> kvp in before)
            {
                if (kvp.Key < 0 || kvp.Value is < 1 or > 5)
                {
                    continue;
                }
                if (after is null || !after.TryGetValue(kvp.Key, out byte next) || next is < 1 or > 5)
                {
                    changed++;
                }
            }
        }
        return changed;
    }
}
