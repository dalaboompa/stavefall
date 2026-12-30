using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Stavefall.App.Localization;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Fingering;
using Stavefall.Core.Models;

namespace Stavefall.App.ViewModels;

/// <summary>Display option representing a selectable <see cref="HandSize"/> preset.</summary>
public sealed record HandSizeOption(HandSize Size, string Label)
{
    /// <inheritdoc />
    public override string ToString() => Label;
}

/// <summary>Display option representing a selectable Auto Fingering lookahead depth (<c>0</c> = auto, or <c>5..9</c>).</summary>
public sealed record FingeringDepthOption(int Depth, string Label)
{
    /// <inheritdoc />
    public override string ToString() => Label;
}

/// <summary>Display option representing a selectable Auto Fingering hand scope (<see cref="AutoFingeringHandScope"/>).</summary>
public sealed record HandScopeOption(AutoFingeringHandScope Scope, string Label)
{
    /// <inheritdoc />
    public override string ToString() => Label;
}

/// <summary>Shared localized option builders for Auto Fingering hand-size and search-depth selectors.</summary>
public static class AutoFingeringOptionLists
{
    /// <summary>Builds the ordered list of localized <see cref="HandSizeOption"/> choices (<c>XXS..XXL</c>).</summary>
    public static IReadOnlyList<HandSizeOption> BuildHandSizeOptions()
    {
        IReadOnlyList<HandSize> sizes = HandSizeMetadata.AllSizes;
        var list = new HandSizeOption[sizes.Count];
        for (int i = 0; i < sizes.Count; i++)
        {
            list[i] = new HandSizeOption(sizes[i], GetHandSizeLabel(sizes[i]));
        }
        return list;
    }

    /// <summary>Builds the ordered list of localized <see cref="FingeringDepthOption"/> choices (<c>Auto</c>, <c>5..9</c>).</summary>
    public static IReadOnlyList<FingeringDepthOption> BuildDepthOptions()
    {
        int manualCount = AutoFingeringOptions.MaxManualDepth - AutoFingeringOptions.MinManualDepth + 1;
        var list = new FingeringDepthOption[manualCount + 1];
        list[0] = new FingeringDepthOption(AutoFingeringOptions.DefaultDepth, LocalizationService.GetString("AutoFingering_DepthAuto"));
        for (int i = 0; i < manualCount; i++)
        {
            int depth = AutoFingeringOptions.MinManualDepth + i;
            list[i + 1] = new FingeringDepthOption(depth, LocalizationService.Format("AutoFingering_DepthNotesFormat", depth.ToString(CultureInfo.CurrentCulture)));
        }
        return list;
    }

    /// <summary>Returns the localized label for a <see cref="HandSize"/> preset.</summary>
    public static string GetHandSizeLabel(HandSize size) => LocalizationService.GetString(size switch
    {
        HandSize.XXS => "AutoFingering_HandSizeOption_XXS",
        HandSize.XS => "AutoFingering_HandSizeOption_XS",
        HandSize.S => "AutoFingering_HandSizeOption_S",
        HandSize.L => "AutoFingering_HandSizeOption_L",
        HandSize.XL => "AutoFingering_HandSizeOption_XL",
        HandSize.XXL => "AutoFingering_HandSizeOption_XXL",
        _ => "AutoFingering_HandSizeOption_M"
    });

    /// <summary>Formats the approximate relaxed and maximum span in centimeters for <paramref name="size"/>.</summary>
    public static string FormatHandSizeSpan(HandSize size) => LocalizationService.Format(
        "AutoFingering_HandSizeSpanFormat",
        HandSizeMetadata.GetRelaxedSpanCm(size).ToString("F1", CultureInfo.CurrentCulture),
        HandSizeMetadata.GetMaxSpanCm(size).ToString("F1", CultureInfo.CurrentCulture));

    /// <summary>Finds the matching <see cref="HandSizeOption"/> in <paramref name="options"/>, falling back to <see cref="HandSize.M"/>.</summary>
    public static HandSizeOption FindHandSizeOption(IReadOnlyList<HandSizeOption> options, HandSize target)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.FirstOrDefault(o => o.Size == target) ?? options.FirstOrDefault(static o => o.Size == HandSize.M) ?? options[0];
    }

    /// <summary>Builds the ordered list of localized <see cref="HandScopeOption"/> choices (Both, Right, Left).</summary>
    public static IReadOnlyList<HandScopeOption> BuildHandScopeOptions() =>
    [
        new HandScopeOption(AutoFingeringHandScope.BothHands, LocalizationService.GetString("AutoFingering_HandsBoth")),
        new HandScopeOption(AutoFingeringHandScope.RightOnly, LocalizationService.GetString("AutoFingering_HandsRightOnly")),
        new HandScopeOption(AutoFingeringHandScope.LeftOnly, LocalizationService.GetString("AutoFingering_HandsLeftOnly"))
    ];

    /// <summary>Finds the matching <see cref="HandScopeOption"/> in <paramref name="options"/>, falling back to <see cref="AutoFingeringHandScope.BothHands"/>.</summary>
    public static HandScopeOption FindHandScopeOption(IReadOnlyList<HandScopeOption> options, AutoFingeringHandScope target)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.FirstOrDefault(o => o.Scope == target) ?? options[0];
    }

    /// <summary>Formats a compact localized search-depth label (e.g. <c>"Auto"</c> or <c>"Depth 7"</c>).</summary>
    public static string FormatDepthShort(int depth)
    {
        int normalized = AutoFingeringOptions.NormalizeDepth(depth);
        return normalized == AutoFingeringOptions.DefaultDepth
            ? LocalizationService.GetString("AutoFingering_DepthAutoShort")
            : LocalizationService.Format("AutoFingering_DepthShortFormat", normalized.ToString(CultureInfo.CurrentCulture));
    }

    /// <summary>Formats a compact localized hand-scope label (<c>"Both"</c>, <c>"RH"</c>, or <c>"LH"</c>).</summary>
    public static string FormatHandScopeShort(AutoFingeringHandScope scope) => LocalizationService.GetString(scope switch
    {
        AutoFingeringHandScope.RightOnly => "AutoFingering_HandScopeShortRight",
        AutoFingeringHandScope.LeftOnly => "AutoFingering_HandScopeShortLeft",
        _ => "AutoFingering_HandScopeShortBoth"
    });

    /// <summary>Formats a compact localized summary of applied Auto Fingering settings (hand size, depth, optional scope and bar range).</summary>
    public static string FormatAppliedSummary(HandSize handSize, int depth, AutoFingeringHandScope handScope = AutoFingeringHandScope.BothHands, int? startBar = null, int? endBar = null)
    {
        string depthText = FormatDepthShort(depth);
        string core = handScope == AutoFingeringHandScope.BothHands
            ? LocalizationService.Format("AutoFingering_AppliedSummaryFormat", handSize, depthText)
            : LocalizationService.Format("AutoFingering_AppliedSummaryScopedFormat", handSize, depthText, FormatHandScopeShort(handScope));
        if (startBar.HasValue && endBar.HasValue)
        {
            string range = LocalizationService.Format(
                "AutoFingering_BarRangeShortFormat",
                startBar.Value.ToString(CultureInfo.CurrentCulture),
                endBar.Value.ToString(CultureInfo.CurrentCulture));
            return $"{core} · {range}";
        }
        return core;
    }

    /// <summary>Formats the localized InfoBar title and message describing an applied Auto Fingering run and how many notes changed.</summary>
    public static string FormatAppliedInfoMessage(AutoFingeringResult result, int changedNoteCount, bool hadPriorFingerings, out string title)
    {
        ArgumentNullException.ThrowIfNull(result);
        string summary = FormatAppliedSummary(result.HandSize, result.Depth, result.HandScope, result.StartBar, result.EndBar);
        string totalText = result.AnnotatedNoteCount.ToString(CultureInfo.CurrentCulture);
        string anchoredText = result.AnchoredNoteCount.ToString(CultureInfo.CurrentCulture);
        string changedText = changedNoteCount.ToString(CultureInfo.CurrentCulture);

        if (!hadPriorFingerings)
        {
            title = LocalizationService.GetString("Practice_FingeringInfoTitleApplied");
            return result.AnchoredNoteCount > 0
                ? LocalizationService.Format("Practice_FingeringAppliedAnchoredFormat", totalText, anchoredText, summary)
                : LocalizationService.Format("Practice_FingeringAppliedFormat", totalText, summary);
        }

        if (changedNoteCount > 0)
        {
            title = LocalizationService.GetString("Practice_FingeringInfoTitleUpdated");
            return result.AnchoredNoteCount > 0
                ? LocalizationService.Format("Practice_FingeringUpdatedDiffAnchoredFormat", changedText, totalText, anchoredText, summary)
                : LocalizationService.Format("Practice_FingeringUpdatedDiffFormat", changedText, totalText, summary);
        }

        title = LocalizationService.GetString("Practice_FingeringInfoTitleUnchanged");
        return LocalizationService.Format("Practice_FingeringUnchangedFormat", totalText, summary);
    }

    /// <summary>Finds the matching <see cref="FingeringDepthOption"/> in <paramref name="options"/>, falling back to Auto (<c>0</c>).</summary>
    public static FingeringDepthOption FindDepthOption(IReadOnlyList<FingeringDepthOption> options, int depth)
    {
        ArgumentNullException.ThrowIfNull(options);
        int normalized = AutoFingeringOptions.NormalizeDepth(depth);
        return options.FirstOrDefault(o => o.Depth == normalized) ?? options[0];
    }
}

/// <summary>View model backing the native WinUI 3 <c>AutoFingeringDialog</c>.</summary>
public sealed partial class AutoFingeringDialogViewModel : ObservableObject
{
    private static readonly IReadOnlyDictionary<int, byte> EmptyFingerings = new Dictionary<int, byte>(0);
    private readonly SongModel _song;
    private readonly HandAssignment[] _handAssignments;
    private readonly IReadOnlyDictionary<int, byte>? _currentFingerings;
    private readonly IReadOnlyDictionary<int, byte>? _originalMusicXmlFingerings;
    private readonly bool _existingAreAutoGenerated;
    private readonly Lock _progressSync = new();
    private int _progressPostPending;
    private AutoFingeringProgress _latestProgress;

    /// <summary>Initializes a new instance of <see cref="AutoFingeringDialogViewModel"/>.</summary>
    public AutoFingeringDialogViewModel(
        SongModel song,
        HandAssignment[] handAssignments,
        IReadOnlyDictionary<int, byte>? currentFingerings,
        HandSize defaultHandSize = HandSize.M,
        int defaultDepth = AutoFingeringOptions.DefaultDepth,
        int? initialLoopStartBar = null,
        int? initialLoopEndBar = null,
        AutoFingeringHandScope defaultHandScope = AutoFingeringHandScope.BothHands,
        bool existingAreAutoGenerated = false,
        string? currentAppliedSummary = null,
        IReadOnlyDictionary<int, byte>? originalMusicXmlFingerings = null)
    {
        _song = song ?? throw new ArgumentNullException(nameof(song));
        _handAssignments = handAssignments ?? throw new ArgumentNullException(nameof(handAssignments));
        if (_handAssignments.Length != _song.Notes.Count)
        {
            throw new ArgumentException("Hand assignments length must match song note count.", nameof(handAssignments));
        }
        _currentFingerings = currentFingerings;
        bool hasCurrentFingerings = currentFingerings is { Count: > 0 };
        _originalMusicXmlFingerings = hasCurrentFingerings ? (originalMusicXmlFingerings ?? _song.NoteFingerings) : null;
        _existingAreAutoGenerated = existingAreAutoGenerated;
        MaxBarNumber = Math.Max(1, _song.Bars.Count);
        HasExistingFingerings = hasCurrentFingerings;
        CurrentAppliedSummary = currentAppliedSummary ?? string.Empty;
        HasCurrentAppliedSummary = !string.IsNullOrWhiteSpace(CurrentAppliedSummary);
        HandSizeOptions = AutoFingeringOptionLists.BuildHandSizeOptions();
        DepthOptions = AutoFingeringOptionLists.BuildDepthOptions();
        SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(HandSizeOptions, defaultHandSize);
        HandSizeSpanText = AutoFingeringOptionLists.FormatHandSizeSpan(SelectedHandSize.Size);
        SelectedDepth = AutoFingeringOptionLists.FindDepthOption(DepthOptions, defaultDepth);
        SelectedHandScopeIndex = defaultHandScope switch
        {
            AutoFingeringHandScope.RightOnly => 1,
            AutoFingeringHandScope.LeftOnly => 2,
            _ => 0
        };
        SelectedExistingPolicyIndex = HasExistingFingerings && existingAreAutoGenerated ? 1 : 0;
        int clampedStart = initialLoopStartBar.HasValue ? Math.Clamp(initialLoopStartBar.Value, 1, MaxBarNumber) : 1;
        StartBar = clampedStart;
        EndBar = initialLoopEndBar.HasValue ? Math.Clamp(initialLoopEndBar.Value, clampedStart, MaxBarNumber) : MaxBarNumber;
        IsAdvancedExpanded = AutoFingeringOptions.NormalizeDepth(defaultDepth) != AutoFingeringOptions.DefaultDepth
            || (initialLoopStartBar.HasValue && initialLoopEndBar.HasValue);
    }

    /// <summary>Gets the target song identifier.</summary>
    public string SongId => _song.Id;
    /// <summary>Gets the target song title.</summary>
    public string SongTitle => _song.Title;
    /// <summary>Gets the maximum 1-based bar number for the target song.</summary>
    public int MaxBarNumber
    {
        get;
    }
    /// <summary>Gets <see cref="MaxBarNumber"/> as a <see cref="double"/> for compiled WinUI <c>NumberBox.Maximum</c> binding.</summary>
    public double MaxBarNumberDouble => MaxBarNumber;
    /// <summary>Gets a value indicating whether the song currently has active fingerings that can be anchored or replaced.</summary>
    public bool HasExistingFingerings
    {
        get;
    }
    /// <summary>Gets a value indicating whether a current-fingering status summary should be displayed at the top of the dialog.</summary>
    public bool HasCurrentAppliedSummary
    {
        get;
    }
    /// <summary>Gets the localized summary of the fingerings currently applied to this song.</summary>
    public string CurrentAppliedSummary
    {
        get;
    }
    /// <summary>Gets the localized hand-size options (<c>XXS..XXL</c>).</summary>
    public IReadOnlyList<HandSizeOption> HandSizeOptions
    {
        get;
    }
    /// <summary>Gets the localized lookahead search-depth options (<c>Auto</c>, <c>5..9</c>).</summary>
    public IReadOnlyList<FingeringDepthOption> DepthOptions
    {
        get;
    }
    /// <summary>Gets the resolved <see cref="AutoFingeringHandScope"/> from <see cref="SelectedHandScopeIndex"/>.</summary>
    public AutoFingeringHandScope SelectedHandScope => SelectedHandScopeIndex switch { 1 => AutoFingeringHandScope.RightOnly, 2 => AutoFingeringHandScope.LeftOnly, _ => AutoFingeringHandScope.BothHands };
    /// <summary>Gets the resolved <see cref="ExistingFingeringPolicy"/> from <see cref="SelectedExistingPolicyIndex"/>.</summary>
    public ExistingFingeringPolicy SelectedExistingPolicy => SelectedExistingPolicyIndex == 1 ? ExistingFingeringPolicy.ReplaceAll : ExistingFingeringPolicy.KeepAsAnchors;
    /// <summary>Gets a value indicating whether custom bar-range bounds are enabled.</summary>
    public bool IsBarRangeEnabled => SelectedRangeModeIndex == 1;
    /// <summary>Gets a value indicating whether dialog option controls and the Generate button are enabled.</summary>
    public bool IsInputsEnabled => !IsRunning;
    /// <summary>Gets the generated <see cref="AutoFingeringResult"/> if execution succeeded, or <see langword="null"/> otherwise.</summary>
    public AutoFingeringResult? Result
    {
        get; private set;
    }

    /// <summary>Gets or sets the selected pianist hand-size option.</summary>
    [ObservableProperty]
    public partial HandSizeOption SelectedHandSize { get; set; } = null!;
    /// <summary>Gets the localized span caption for <see cref="SelectedHandSize"/>.</summary>
    [ObservableProperty]
    public partial string HandSizeSpanText { get; set; } = string.Empty;
    /// <summary>Gets or sets the selected hand-scope radio index (<c>0</c> = Both, <c>1</c> = Right, <c>2</c> = Left).</summary>
    [ObservableProperty]
    public partial int SelectedHandScopeIndex
    {
        get; set;
    }
    /// <summary>Gets or sets the selected existing-fingering policy radio index (<c>0</c> = Keep anchors, <c>1</c> = Replace all).</summary>
    [ObservableProperty]
    public partial int SelectedExistingPolicyIndex
    {
        get; set;
    }
    /// <summary>Gets or sets the selected lookahead search-depth option.</summary>
    [ObservableProperty]
    public partial FingeringDepthOption SelectedDepth { get; set; } = null!;
    /// <summary>Gets or sets the selected measure-range radio index (<c>0</c> = Whole song, <c>1</c> = Bar range).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBarRangeEnabled))]
    public partial int SelectedRangeModeIndex
    {
        get; set;
    }
    /// <summary>Gets or sets the 1-based inclusive start bar bound.</summary>
    [ObservableProperty]
    public partial double StartBar
    {
        get; set;
    }
    /// <summary>Gets or sets the 1-based inclusive end bar bound.</summary>
    [ObservableProperty]
    public partial double EndBar
    {
        get; set;
    }
    /// <summary>Gets or sets a value indicating whether the Advanced Options expander is open.</summary>
    [ObservableProperty]
    public partial bool IsAdvancedExpanded
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether Auto Fingering generation is currently running.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInputsEnabled))]
    public partial bool IsRunning
    {
        get; set;
    }
    /// <summary>Gets the determinate progress percentage (<c>0..100</c>).</summary>
    [ObservableProperty]
    public partial double ProgressPercent
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the progress bar is currently indeterminate.</summary>
    [ObservableProperty]
    public partial bool IsProgressIndeterminate
    {
        get; set;
    }
    /// <summary>Gets the localized progress status readout announced politely to assistive technology.</summary>
    [ObservableProperty]
    public partial string ProgressStatusText { get; set; } = string.Empty;
    /// <summary>Gets a value indicating whether an error message is visible in the dialog's inline InfoBar.</summary>
    [ObservableProperty]
    public partial bool HasError
    {
        get; set;
    }
    /// <summary>Gets the localized error description displayed when generation fails.</summary>
    [ObservableProperty]
    public partial string ErrorMessage { get; set; } = string.Empty;

    /// <summary>Builds a normalized <see cref="AutoFingeringOptions"/> snapshot from the current dialog selections.</summary>
    public AutoFingeringOptions BuildOptions()
    {
        int? startBar = null, endBar = null;
        if (IsBarRangeEnabled)
        {
            int rawStart = double.IsFinite(StartBar) ? Math.Clamp((int)Math.Round(StartBar), 1, MaxBarNumber) : 1;
            int rawEnd = double.IsFinite(EndBar) ? Math.Clamp((int)Math.Round(EndBar), 1, MaxBarNumber) : MaxBarNumber;
            (startBar, endBar) = rawStart <= rawEnd ? (rawStart, rawEnd) : (rawEnd, rawStart);
        }
        ExistingFingeringPolicy policy = HasExistingFingerings ? SelectedExistingPolicy : ExistingFingeringPolicy.ReplaceAll;
        return new AutoFingeringOptions
        {
            HandSize = SelectedHandSize?.Size ?? HandSize.M,
            Depth = SelectedDepth?.Depth ?? AutoFingeringOptions.DefaultDepth,
            HandScope = SelectedHandScope,
            ExistingPolicy = policy,
            ExistingFingerings = ResolveExistingFingeringsForOptions(policy, SelectedHandScope, startBar, endBar),
            StartBar = startBar,
            EndBar = endBar
        }.Normalize();
    }

    private IReadOnlyDictionary<int, byte> ResolveExistingFingeringsForOptions(
        ExistingFingeringPolicy policy, AutoFingeringHandScope scope, int? startBar, int? endBar)
    {
        // AUD-P1-09: when re-running with KeepAsAnchors over already auto-generated fingerings on a MusicXML song,
        // anchor ONLY the original MusicXML fingerings inside the target scope while preserving untouched hands/bars.
        if (policy != ExistingFingeringPolicy.KeepAsAnchors || !_existingAreAutoGenerated || _originalMusicXmlFingerings is not { Count: > 0 })
        {
            return _currentFingerings ?? EmptyFingerings;
        }
        if (scope == AutoFingeringHandScope.BothHands && !startBar.HasValue && !endBar.HasValue)
        {
            return _originalMusicXmlFingerings;
        }

        long rangeStartTick = long.MinValue, rangeEndTick = long.MaxValue;
        if (startBar.HasValue && endBar.HasValue && _song.Bars.Count > 0)
        {
            int sIdx = Math.Clamp(startBar.Value - 1, 0, _song.Bars.Count - 1);
            int eIdx = Math.Clamp(endBar.Value - 1, sIdx, _song.Bars.Count - 1);
            rangeStartTick = _song.Bars[sIdx].StartTick;
            rangeEndTick = _song.Bars[eIdx].StartTick + _song.Bars[eIdx].LengthTicks;
        }

        var merged = new Dictionary<int, byte>();
        for (int i = 0; i < _song.Notes.Count; i++)
        {
            HandAssignment hand = _handAssignments[i];
            bool inHandScope = scope == AutoFingeringHandScope.BothHands
                || (scope == AutoFingeringHandScope.RightOnly && hand == HandAssignment.Right)
                || (scope == AutoFingeringHandScope.LeftOnly && hand == HandAssignment.Left);
            long tick = _song.Notes[i].StartTick;
            bool inBarRange = !startBar.HasValue || (tick >= rangeStartTick && tick < rangeEndTick);
            if (inHandScope && inBarRange)
            {
                if (_originalMusicXmlFingerings.TryGetValue(i, out byte origFinger))
                {
                    merged[i] = origFinger;
                }
            }
            else if (_currentFingerings is not null && _currentFingerings.TryGetValue(i, out byte curFinger))
            {
                merged[i] = curFinger;
            }
        }
        return merged;
    }

    /// <summary>Executes <see cref="PianoPlayerAutoFingerer.Generate(SongModel, ReadOnlySpan{HandAssignment}, AutoFingeringOptions?, IProgress{AutoFingeringProgress}?, CancellationToken)"/> asynchronously with cooperative cancellation and UI-thread progress reporting.</summary>
    public async Task<AutoFingeringResult?> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        AutoFingeringOptions options = BuildOptions();
        Result = null;
        HasError = false;
        ErrorMessage = string.Empty;
        ProgressPercent = 0.0;
        IsProgressIndeterminate = IsRunning = true;
        ProgressStatusText = LocalizationService.GetString("AutoFingering_ProgressPreparing");

        var progress = new DirectProgress(ReportProgress);
        try
        {
            AutoFingeringResult generated = await Task.Run(() => PianoPlayerAutoFingerer.Generate(_song, _handAssignments, options, progress, cancellationToken), cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (generated.AnnotatedNoteCount == 0 && generated.AnchoredNoteCount == 0)
            {
                HasError = true;
                ErrorMessage = LocalizationService.GetString("AutoFingering_NoTargetNotesError");
                return null;
            }
            IsProgressIndeterminate = false;
            ProgressPercent = 100.0;
            return Result = generated;
        }
        catch (OperationCanceledException) { Result = null; throw; }
        catch (Exception ex)
        {
            AppLog.Warn("AutoFingeringDialog", "Auto fingering generation failed.", ex);
            Result = null;
            HasError = true;
            ErrorMessage = LocalizationService.Format("AutoFingering_ErrorFormat", ex.Message);
            return null;
        }
        finally { IsRunning = IsProgressIndeterminate = false; }
    }

    partial void OnSelectedHandSizeChanged(HandSizeOption value)
    {
        if (value is not null)
        {
            HandSizeSpanText = AutoFingeringOptionLists.FormatHandSizeSpan(value.Size);
        }
    }

    private void ReportProgress(AutoFingeringProgress progress)
    {
        lock (_progressSync)
        {
            _latestProgress = progress;
        }
        IUiDispatcher dispatcher = UiPlatformServices.Dispatcher;
        if (dispatcher.IsActive && !dispatcher.HasThreadAccess)
        {
            if (Interlocked.CompareExchange(ref _progressPostPending, 1, 0) == 0)
            {
                dispatcher.Post(ApplyLatestProgressOnUiThread);
            }
            return;
        }
        ApplyProgressCore(progress);
    }

    private void ApplyLatestProgressOnUiThread()
    {
        Interlocked.Exchange(ref _progressPostPending, 0);
        if (!IsRunning)
        {
            return;
        }
        AutoFingeringProgress snapshot;
        lock (_progressSync)
        {
            snapshot = _latestProgress;
        }
        ApplyProgressCore(snapshot);
    }

    private void ApplyProgressCore(AutoFingeringProgress progress)
    {
        if (progress.TotalNotes > 0)
        {
            IsProgressIndeterminate = false;
            ProgressPercent = Math.Clamp(progress.ProgressFraction * 100.0, 0.0, 100.0);
        }
        ProgressStatusText = LocalizationService.Format(
            "AutoFingering_ProgressFormat", HandAssignmentDisplayConverter.Format(progress.CurrentHand),
            progress.CurrentBarNumber.ToString(CultureInfo.CurrentCulture),
            progress.ProcessedNotes.ToString(CultureInfo.CurrentCulture),
            progress.TotalNotes.ToString(CultureInfo.CurrentCulture));
    }

    private sealed class DirectProgress(Action<AutoFingeringProgress> callback) : IProgress<AutoFingeringProgress>
    {
        public void Report(AutoFingeringProgress value) => callback(value);
    }
}
