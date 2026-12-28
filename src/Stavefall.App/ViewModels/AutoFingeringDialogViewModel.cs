using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Stavefall.App.Localization;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Fingering;
using Stavefall.Core.Models;

namespace Stavefall.App.ViewModels;

/// <summary>Display option representing a selectable <see cref="HandSize"/> preset.</summary>
/// <param name="Size">Underlying <see cref="HandSize"/> enum value.</param>
/// <param name="Label">Localized human-readable label.</param>
public sealed record HandSizeOption(HandSize Size, string Label)
{
    /// <inheritdoc />
    public override string ToString() => Label;
}

/// <summary>Display option representing a selectable Auto Fingering lookahead depth (<c>0</c> = auto, or <c>5..9</c>).</summary>
/// <param name="Depth">Depth value (<c>0</c> for automatic selection, or <c>5..9</c>).</param>
/// <param name="Label">Localized human-readable label.</param>
public sealed record FingeringDepthOption(int Depth, string Label)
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
            HandSize size = sizes[i];
            list[i] = new HandSizeOption(size, GetHandSizeLabel(size));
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
            list[i + 1] = new FingeringDepthOption(
                depth,
                LocalizationService.Format("AutoFingering_DepthNotesFormat", depth.ToString(CultureInfo.CurrentCulture)));
        }
        return list;
    }

    /// <summary>Returns the localized label for a <see cref="HandSize"/> preset.</summary>
    public static string GetHandSizeLabel(HandSize size)
        => size switch
        {
            HandSize.XXS => LocalizationService.GetString("AutoFingering_HandSizeOption_XXS"),
            HandSize.XS => LocalizationService.GetString("AutoFingering_HandSizeOption_XS"),
            HandSize.S => LocalizationService.GetString("AutoFingering_HandSizeOption_S"),
            HandSize.M => LocalizationService.GetString("AutoFingering_HandSizeOption_M"),
            HandSize.L => LocalizationService.GetString("AutoFingering_HandSizeOption_L"),
            HandSize.XL => LocalizationService.GetString("AutoFingering_HandSizeOption_XL"),
            HandSize.XXL => LocalizationService.GetString("AutoFingering_HandSizeOption_XXL"),
            _ => LocalizationService.GetString("AutoFingering_HandSizeOption_M")
        };

    /// <summary>Formats the approximate relaxed and maximum span in centimeters for <paramref name="size"/>.</summary>
    public static string FormatHandSizeSpan(HandSize size)
    {
        string relaxed = HandSizeMetadata.GetRelaxedSpanCm(size).ToString("F1", CultureInfo.CurrentCulture);
        string max = HandSizeMetadata.GetMaxSpanCm(size).ToString("F1", CultureInfo.CurrentCulture);
        return LocalizationService.Format("AutoFingering_HandSizeSpanFormat", relaxed, max);
    }

    /// <summary>Finds the matching <see cref="HandSizeOption"/> in <paramref name="options"/>, falling back to <see cref="HandSize.M"/>.</summary>
    public static HandSizeOption FindHandSizeOption(IReadOnlyList<HandSizeOption> options, HandSize target)
    {
        ArgumentNullException.ThrowIfNull(options);
        for (int i = 0; i < options.Count; i++)
        {
            if (options[i].Size == target)
            {
                return options[i];
            }
        }
        for (int i = 0; i < options.Count; i++)
        {
            if (options[i].Size == HandSize.M)
            {
                return options[i];
            }
        }
        return options[0];
    }

    /// <summary>Finds the matching <see cref="FingeringDepthOption"/> in <paramref name="options"/>, falling back to Auto (<c>0</c>).</summary>
    public static FingeringDepthOption FindDepthOption(IReadOnlyList<FingeringDepthOption> options, int depth)
    {
        ArgumentNullException.ThrowIfNull(options);
        int normalized = AutoFingeringOptions.NormalizeDepth(depth);
        for (int i = 0; i < options.Count; i++)
        {
            if (options[i].Depth == normalized)
            {
                return options[i];
            }
        }
        return options[0];
    }
}

/// <summary>View model backing the native WinUI 3 <c>AutoFingeringDialog</c>.</summary>
public sealed partial class AutoFingeringDialogViewModel : ObservableObject
{
    private static readonly IReadOnlyDictionary<int, byte> EmptyFingerings = new Dictionary<int, byte>(0);
    private readonly SongModel _song;
    private readonly HandAssignment[] _handAssignments;
    private readonly IReadOnlyDictionary<int, byte>? _currentFingerings;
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
        int? initialLoopEndBar = null)
    {
        _song = song ?? throw new ArgumentNullException(nameof(song));
        _handAssignments = handAssignments ?? throw new ArgumentNullException(nameof(handAssignments));
        if (_handAssignments.Length != _song.Notes.Count)
        {
            throw new ArgumentException("Hand assignments length must match song note count.", nameof(handAssignments));
        }

        _currentFingerings = currentFingerings;
        MaxBarNumber = Math.Max(1, _song.Bars.Count);
        HasExistingFingerings = currentFingerings is { Count: > 0 };

        HandSizeOptions = AutoFingeringOptionLists.BuildHandSizeOptions();
        DepthOptions = AutoFingeringOptionLists.BuildDepthOptions();

        _selectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(HandSizeOptions, defaultHandSize);
        _handSizeSpanText = AutoFingeringOptionLists.FormatHandSizeSpan(_selectedHandSize.Size);
        _selectedDepth = AutoFingeringOptionLists.FindDepthOption(DepthOptions, defaultDepth);

        int clampedStart = initialLoopStartBar.HasValue ? Math.Clamp(initialLoopStartBar.Value, 1, MaxBarNumber) : 1;
        int clampedEnd = initialLoopEndBar.HasValue ? Math.Clamp(initialLoopEndBar.Value, clampedStart, MaxBarNumber) : MaxBarNumber;
        _startBar = clampedStart;
        _endBar = clampedEnd;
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

    /// <summary>Gets or sets the selected pianist hand-size option.</summary>
    [ObservableProperty] private HandSizeOption _selectedHandSize;

    /// <summary>Gets the localized span caption for <see cref="SelectedHandSize"/>.</summary>
    [ObservableProperty] private string _handSizeSpanText;

    /// <summary>Gets or sets the selected hand-scope radio index (<c>0</c> = Both, <c>1</c> = Right, <c>2</c> = Left).</summary>
    [ObservableProperty] private int _selectedHandScopeIndex;

    /// <summary>Gets the resolved <see cref="AutoFingeringHandScope"/> from <see cref="SelectedHandScopeIndex"/>.</summary>
    public AutoFingeringHandScope SelectedHandScope => SelectedHandScopeIndex switch
    {
        1 => AutoFingeringHandScope.RightOnly,
        2 => AutoFingeringHandScope.LeftOnly,
        _ => AutoFingeringHandScope.BothHands
    };

    /// <summary>Gets or sets the selected existing-fingering policy radio index (<c>0</c> = Keep anchors, <c>1</c> = Replace all).</summary>
    [ObservableProperty] private int _selectedExistingPolicyIndex;

    /// <summary>Gets the resolved <see cref="ExistingFingeringPolicy"/> from <see cref="SelectedExistingPolicyIndex"/>.</summary>
    public ExistingFingeringPolicy SelectedExistingPolicy => SelectedExistingPolicyIndex == 1
        ? ExistingFingeringPolicy.ReplaceAll
        : ExistingFingeringPolicy.KeepAsAnchors;

    /// <summary>Gets or sets the selected lookahead search-depth option.</summary>
    [ObservableProperty] private FingeringDepthOption _selectedDepth;

    /// <summary>Gets or sets the selected measure-range radio index (<c>0</c> = Whole song, <c>1</c> = Bar range).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBarRangeEnabled))] private int _selectedRangeModeIndex;

    /// <summary>Gets a value indicating whether custom bar-range bounds are enabled.</summary>
    public bool IsBarRangeEnabled => SelectedRangeModeIndex == 1;

    /// <summary>Gets or sets the 1-based inclusive start bar bound.</summary>
    [ObservableProperty] private double _startBar;

    /// <summary>Gets or sets the 1-based inclusive end bar bound.</summary>
    [ObservableProperty] private double _endBar;

    /// <summary>Gets a value indicating whether Auto Fingering generation is currently running.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsInputsEnabled))] private bool _isRunning;

    /// <summary>Gets a value indicating whether dialog option controls and the Generate button are enabled.</summary>
    public bool IsInputsEnabled => !IsRunning;

    /// <summary>Gets the determinate progress percentage (<c>0..100</c>).</summary>
    [ObservableProperty] private double _progressPercent;

    /// <summary>Gets a value indicating whether the progress bar is currently indeterminate.</summary>
    [ObservableProperty] private bool _isProgressIndeterminate;

    /// <summary>Gets the localized progress status readout announced politely to assistive technology.</summary>
    [ObservableProperty] private string _progressStatusText = string.Empty;

    /// <summary>Gets a value indicating whether an error message is visible in the dialog's inline InfoBar.</summary>
    [ObservableProperty] private bool _hasError;

    /// <summary>Gets the localized error description displayed when generation fails.</summary>
    [ObservableProperty] private string _errorMessage = string.Empty;

    /// <summary>Gets the generated <see cref="AutoFingeringResult"/> if execution succeeded, or <see langword="null"/> otherwise.</summary>
    public AutoFingeringResult? Result
    {
        get; private set;
    }

    /// <summary>Builds a normalized <see cref="AutoFingeringOptions"/> snapshot from the current dialog selections.</summary>
    public AutoFingeringOptions BuildOptions()
    {
        int? startBar = null;
        int? endBar = null;
        if (IsBarRangeEnabled)
        {
            int rawStart = double.IsFinite(StartBar) ? Math.Clamp((int)Math.Round(StartBar), 1, MaxBarNumber) : 1;
            int rawEnd = double.IsFinite(EndBar) ? Math.Clamp((int)Math.Round(EndBar), 1, MaxBarNumber) : MaxBarNumber;
            if (rawStart > rawEnd)
            {
                (rawStart, rawEnd) = (rawEnd, rawStart);
            }
            startBar = rawStart;
            endBar = rawEnd;
        }

        return new AutoFingeringOptions
        {
            HandSize = SelectedHandSize?.Size ?? HandSize.M,
            Depth = SelectedDepth?.Depth ?? AutoFingeringOptions.DefaultDepth,
            HandScope = SelectedHandScope,
            ExistingPolicy = HasExistingFingerings ? SelectedExistingPolicy : ExistingFingeringPolicy.ReplaceAll,
            ExistingFingerings = _currentFingerings ?? EmptyFingerings,
            StartBar = startBar,
            EndBar = endBar
        }.Normalize();
    }

    /// <summary>
    /// Executes <see cref="PianoPlayerAutoFingerer.Generate(SongModel, ReadOnlySpan{HandAssignment}, AutoFingeringOptions?, IProgress{AutoFingeringProgress}?, CancellationToken)"/>
    /// asynchronously with cooperative cancellation and UI-thread progress reporting.
    /// </summary>
    public async Task<AutoFingeringResult?> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        AutoFingeringOptions options = BuildOptions();
        Result = null;
        HasError = false;
        ErrorMessage = string.Empty;
        ProgressPercent = 0.0;
        IsProgressIndeterminate = true;
        ProgressStatusText = LocalizationService.GetString("AutoFingering_ProgressPreparing");
        IsRunning = true;

        var progress = new DirectProgress(ReportProgress);
        try
        {
            AutoFingeringResult generated = await Task.Run(
                () => PianoPlayerAutoFingerer.Generate(_song, _handAssignments, options, progress, cancellationToken),
                cancellationToken).ConfigureAwait(true);

            cancellationToken.ThrowIfCancellationRequested();

            if (generated.AnnotatedNoteCount == 0 && generated.AnchoredNoteCount == 0)
            {
                HasError = true;
                ErrorMessage = LocalizationService.GetString("AutoFingering_NoTargetNotesError");
                return null;
            }

            IsProgressIndeterminate = false;
            ProgressPercent = 100.0;
            Result = generated;
            return generated;
        }
        catch (OperationCanceledException)
        {
            Result = null;
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn("AutoFingeringDialog", "Auto fingering generation failed.", ex);
            Result = null;
            HasError = true;
            ErrorMessage = LocalizationService.Format("AutoFingering_ErrorFormat", ex.Message);
            return null;
        }
        finally
        {
            IsRunning = false;
            IsProgressIndeterminate = false;
        }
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
        string handLabel = HandAssignmentDisplayConverter.Format(progress.CurrentHand);
        ProgressStatusText = LocalizationService.Format(
            "AutoFingering_ProgressFormat",
            handLabel,
            progress.CurrentBarNumber.ToString(CultureInfo.CurrentCulture),
            progress.ProcessedNotes.ToString(CultureInfo.CurrentCulture),
            progress.TotalNotes.ToString(CultureInfo.CurrentCulture));
    }

    private sealed class DirectProgress(Action<AutoFingeringProgress> callback) : IProgress<AutoFingeringProgress>
    {
        public void Report(AutoFingeringProgress value) => callback(value);
    }
}
