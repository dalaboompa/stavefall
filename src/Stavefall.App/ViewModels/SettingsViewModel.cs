using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stavefall.App.Localization;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;

namespace Stavefall.App.ViewModels;

/// <summary>Represents a single clickable hand color preset swatch item.</summary>
public sealed partial class HandColorPresetItem(string localizationKey, string hexColor) : ObservableObject
{
    /// <summary>Gets the localized display name of the color preset.</summary>
    public string Name => LocalizationService.GetString(localizationKey);
    /// <summary>Gets the hex color string of the preset.</summary>
    public string HexColor => hexColor;
    /// <summary>Gets the packed <c>0xAARRGGBB</c> color value rendered inside the swatch dot.</summary>
    public uint SwatchColorArgb { get; } = HexColorParser.ParseOrDefault(hexColor);
    /// <summary>Gets or sets a value indicating whether this preset matches the active hand color.</summary>
    [ObservableProperty]
    public partial bool IsActive
    {
        get; set;
    }

    internal void RefreshLocalizedName() => OnPropertyChanged(nameof(Name));
}

/// <summary>A text size choice in Settings; <see cref="Percent"/> 0 follows the Windows text size.</summary>
public sealed record TextSizeOption(int Percent, string Label)
{
    /// <inheritdoc />
    public override string ToString() => Label;
}

/// <summary>View model for the Settings page covering all <see cref="AppSettings"/> properties, audio volumes, and MIDI devices.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private const string LogCategory = "SettingsViewModel";
    private const double DefaultPianoVolumePercent = 85.0;
    private const double DefaultMetronomeVolumePercent = 75.0;

    private static readonly AppSettings DefaultSettings = new AppSettings().Normalize();
    private static readonly (string Key, string Hex)[] PresetDefs =
    [
        ("Color_Blue", "#2563EB"), ("Color_Sky", "#0284C7"), ("Color_Violet", "#7C3AED"), ("Color_Rose", "#DB2777"),
        ("Color_Green", "#16A34A"), ("Color_Teal", "#0D9488"), ("Color_Orange", "#EA580C"), ("Color_Crimson", "#DC2626")
    ];

    private readonly MidiDeviceManager _deviceManager;
    private readonly Func<Func<AppSettings, AppSettings>, AppSettings> _applyAndPersistSettings;
    private readonly Action _resetAllToDefaults;
    private readonly Action _openCalibration;
    private readonly Action<double>? _setPianoVolumePercent;
    private readonly Action<double>? _setMetronomeVolumePercent;
    private readonly BatchObservableCollection<MidiDeviceOption> _inputDeviceOptions = [];
    private readonly BatchObservableCollection<MidiDeviceOption> _outputDeviceOptions = [];
    private readonly LocalizationService _localization = LocalizationService.Instance;
    private bool _suppressSync;

    /// <summary>Initializes a new instance of <see cref="SettingsViewModel"/>.</summary>
    public SettingsViewModel(
        MidiDeviceManager deviceManager,
        AppSettings initialSettings,
        Func<Func<AppSettings, AppSettings>, AppSettings> applyAndPersistSettings,
        Action resetAllToDefaults,
        Action openCalibration,
        Func<double>? getPianoVolumePercent = null,
        Action<double>? setPianoVolumePercent = null,
        Func<double>? getMetronomeVolumePercent = null,
        Action<double>? setMetronomeVolumePercent = null)
    {
        _deviceManager = deviceManager ?? throw new ArgumentNullException(nameof(deviceManager));
        _applyAndPersistSettings = applyAndPersistSettings ?? throw new ArgumentNullException(nameof(applyAndPersistSettings));
        _resetAllToDefaults = resetAllToDefaults ?? throw new ArgumentNullException(nameof(resetAllToDefaults));
        _openCalibration = openCalibration ?? throw new ArgumentNullException(nameof(openCalibration));
        _setPianoVolumePercent = setPianoVolumePercent;
        _setMetronomeVolumePercent = setMetronomeVolumePercent;
        RightHandPresetChips = Array.ConvertAll(PresetDefs, static p => new HandColorPresetItem(p.Key, p.Hex));
        LeftHandPresetChips = Array.ConvertAll(PresetDefs, static p => new HandColorPresetItem(p.Key, p.Hex));
        TextSizeOptions = BuildTextSizeOptions(UiPlatformServices.ThemeService.SystemTextScaleFactor);
        HandSizeOptions = AutoFingeringOptionLists.BuildHandSizeOptions();
        FingeringDepthOptions = AutoFingeringOptionLists.BuildDepthOptions();
        FingeringHandScopeOptions = AutoFingeringOptionLists.BuildHandScopeOptions();
        WithSuppressedSync(() =>
        {
            PianoVolumePercent = ClampVolumePercent(getPianoVolumePercent?.Invoke() ?? DefaultPianoVolumePercent, DefaultPianoVolumePercent);
            MetronomeVolumePercent = ClampVolumePercent(getMetronomeVolumePercent?.Invoke() ?? DefaultMetronomeVolumePercent, DefaultMetronomeVolumePercent);
        });
        SyncFromSettings(initialSettings);
        SyncFromDevices();
    }

    internal bool UseAsyncBackgroundWork
    {
        get; set;
    }

    private void WithSuppressedSync(Action action)
    {
        bool prev = _suppressSync;
        _suppressSync = true;
        try
        {
            action();
        }
        finally
        {
            _suppressSync = prev;
        }
    }

    private void PersistIfActive(Func<AppSettings, AppSettings> mutator)
    {
        if (!_suppressSync)
        {
            _applyAndPersistSettings(mutator);
        }
    }

    private static double ClampVolumePercent(double value, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(Math.Round(value, 0, MidpointRounding.AwayFromZero), 0.0, 100.0) : fallback;

    private static List<TextSizeOption> BuildTextSizeOptions(double systemScaleFactor) =>
    [
        new(0, LocalizationService.Format("Settings_WindowsTextScaleFormat", Math.Round(systemScaleFactor * 100).ToString(CultureInfo.CurrentCulture))),
        .. AppSettings.TextScalePercentOptions.Select(static p => new TextSizeOption(p, $"{p.ToString(CultureInfo.CurrentCulture)}%"))
    ];

    /// <summary>Refreshes the Windows text-size label after a live OS <c>TextScaleFactorChanged</c> notification.</summary>
    public void RefreshSystemTextScaleLabel(double systemScaleFactor)
    {
        int selectedPercent = SelectedTextSize?.Percent ?? 0;
        WithSuppressedSync(() =>
        {
            TextSizeOptions = BuildTextSizeOptions(systemScaleFactor);
            OnPropertyChanged(nameof(TextSizeOptions));
            SelectedTextSize = TextSizeOptions.FirstOrDefault(o => o.Percent == selectedPercent) ?? TextSizeOptions[0];
            OnPropertyChanged(nameof(SelectedTextSize));
        });
    }

    /// <summary>Gets the interface text size choices: follow Windows, then fixed sizes.</summary>
    public IReadOnlyList<TextSizeOption> TextSizeOptions
    {
        get;
        private set;
    }
    /// <summary>Gets the available theme options.</summary>
    public IReadOnlyList<string> ThemeOptions { get; private set; } = ["System", "Light", "Dark"];
    /// <summary>Gets the available MIDI playback output modes.</summary>
    public IReadOnlyList<MidiOutputMode> OutputModes { get; private set; } = [MidiOutputMode.BuiltInPiano, MidiOutputMode.PianoMidiOut, MidiOutputMode.GsWavetableSynth, MidiOutputMode.None];
    /// <summary>Gets the available Play Along start-readiness options.</summary>
    public IReadOnlyList<PlayModeStartReadiness> PlayModeStartReadinessOptions { get; private set; } = [PlayModeStartReadiness.Countdown, PlayModeStartReadiness.WaitForFirstKey];
    /// <summary>Gets the available Auto Fingering default hand-size presets (<c>XXS..XXL</c>).</summary>
    public IReadOnlyList<HandSizeOption> HandSizeOptions
    {
        get;
        private set;
    }
    /// <summary>Gets the available Auto Fingering default search-depth choices (<c>Auto</c>, <c>5..9</c>).</summary>
    public IReadOnlyList<FingeringDepthOption> FingeringDepthOptions
    {
        get;
        private set;
    }
    /// <summary>Gets the available Auto Fingering default hand-scope choices (Both, Right Only, Left Only).</summary>
    public IReadOnlyList<HandScopeOption> FingeringHandScopeOptions
    {
        get;
        private set;
    }
    /// <summary>Gets the available display language options.</summary>
    public IReadOnlyList<LanguageOption> LanguageOptions => _localization.SupportedLanguages;
    /// <summary>Gets the preset hex color choices for hand color buttons.</summary>
    public IReadOnlyList<string> ColorPresets { get; } = Array.ConvertAll(PresetDefs, static p => p.Hex);
    /// <summary>Gets the right-hand preset swatch items derived from <see cref="ColorPresets"/>.</summary>
    public IReadOnlyList<HandColorPresetItem> RightHandPresetChips
    {
        get;
    }
    /// <summary>Gets the left-hand preset swatch items derived from <see cref="ColorPresets"/>.</summary>
    public IReadOnlyList<HandColorPresetItem> LeftHandPresetChips
    {
        get;
    }
    /// <summary>Gets the observable list of MIDI input device options.</summary>
    public ObservableCollection<MidiDeviceOption> InputDeviceOptions => _inputDeviceOptions;
    /// <summary>Gets the observable list of MIDI output device options.</summary>
    public ObservableCollection<MidiDeviceOption> OutputDeviceOptions => _outputDeviceOptions;
    /// <summary>Gets a value indicating whether selecting a specific MIDI output port applies.</summary>
    public bool IsOutputDeviceSelectionEnabled => SelectedOutputMode == MidiOutputMode.PianoMidiOut;
    /// <summary>Gets a value indicating whether the Play Along countdown duration input is enabled.</summary>
    public bool IsPlayModeCountdownEnabled => SelectedPlayModeStartReadiness == PlayModeStartReadiness.Countdown;
    /// <summary>Gets a tooltip explaining the current MIDI output port enablement state.</summary>
    public string OutputDeviceSelectionToolTip => LocalizationService.GetString(SelectedOutputMode switch
    {
        MidiOutputMode.BuiltInPiano => "OutputToolTip_BuiltInPiano",
        MidiOutputMode.PianoMidiOut => "OutputToolTip_PianoMidiOut",
        MidiOutputMode.GsWavetableSynth => "OutputToolTip_GsWavetable",
        _ => "OutputToolTip_None"
    });

    /// <summary>Gets or sets the selected interface text size.</summary>
    [ObservableProperty]
    public partial TextSizeOption? SelectedTextSize
    {
        get; set;
    }
    /// <summary>Gets or sets the selected display language option.</summary>
    [ObservableProperty]
    public partial LanguageOption? SelectedLanguage
    {
        get; set;
    }
    /// <summary>Gets or sets the selected MIDI input device.</summary>
    [ObservableProperty]
    public partial MidiDeviceOption? SelectedInputDevice
    {
        get; set;
    }
    /// <summary>Gets or sets the selected MIDI output device.</summary>
    [ObservableProperty]
    public partial MidiDeviceOption? SelectedOutputDevice
    {
        get; set;
    }
    /// <summary>Gets or sets the selected MIDI output mode.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOutputDeviceSelectionEnabled))]
    [NotifyPropertyChangedFor(nameof(OutputDeviceSelectionToolTip))]
    public partial MidiOutputMode SelectedOutputMode { get; set; } = MidiOutputMode.BuiltInPiano;
    /// <summary>Gets or sets a value indicating whether live MIDI controller notes route through to the active synthesizer.</summary>
    [ObservableProperty]
    public partial bool MidiThruEnabled { get; set; } = true;
    /// <summary>Gets a value indicating whether an asynchronous MIDI device scan or open is currently running.</summary>
    [ObservableProperty]
    public partial bool IsMidiBusy
    {
        get; set;
    }
    /// <summary>Gets or sets the built-in piano synthesizer output volume in percent (<c>0..100</c>).</summary>
    [ObservableProperty]
    public partial double PianoVolumePercent { get; set; } = DefaultPianoVolumePercent;
    /// <summary>Gets or sets the metronome click volume in percent (<c>0..100</c>).</summary>
    [ObservableProperty]
    public partial double MetronomeVolumePercent { get; set; } = DefaultMetronomeVolumePercent;
    /// <summary>Gets the current MIDI input status description.</summary>
    [ObservableProperty]
    public partial string InputStatusText { get; set; } = "No MIDI input connected";
    /// <summary>Gets the current MIDI output status or warning description.</summary>
    [ObservableProperty]
    public partial string OutputStatusText { get; set; } = "No MIDI output connected";
    /// <summary>Gets a value indicating whether the MIDI input port is busy.</summary>
    [ObservableProperty]
    public partial bool IsPortBusy
    {
        get; set;
    }
    /// <summary>Gets or sets the saved latency offset in milliseconds (-500 to +500).</summary>
    [ObservableProperty]
    public partial decimal? LatencyOffsetMs { get; set; } = 0m;
    /// <summary>Gets or sets the Perfect grading timing window in milliseconds (1–500).</summary>
    [ObservableProperty]
    public partial decimal? PerfectMs { get; set; } = DefaultSettings.PerfectMs;
    /// <summary>Gets or sets the Good grading timing window in milliseconds (1–1000).</summary>
    [ObservableProperty]
    public partial decimal? GoodMs { get; set; } = DefaultSettings.GoodMs;
    /// <summary>Gets or sets the OK grading timing window in milliseconds (1–2000).</summary>
    [ObservableProperty]
    public partial decimal? OkMs { get; set; } = DefaultSettings.OkMs;
    /// <summary>Gets or sets the Play Along start-readiness behavior.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlayModeCountdownEnabled))]
    public partial PlayModeStartReadiness SelectedPlayModeStartReadiness { get; set; } = AppSettings.DefaultPlayModeStartReadiness;
    /// <summary>Gets or sets the Play Along start-readiness countdown duration in seconds (0–10).</summary>
    [ObservableProperty]
    public partial decimal? PlayModeCountdownSeconds { get; set; } = DefaultSettings.PlayModeCountdownSeconds;
    /// <summary>Gets or sets the selected theme name.</summary>
    [ObservableProperty]
    public partial string SelectedTheme { get; set; } = AppSettings.DefaultTheme;
    /// <summary>Gets or sets the falling-note speed multiplier (0.25–4.0).</summary>
    [ObservableProperty]
    public partial double FallSpeed { get; set; } = DefaultSettings.FallSpeed;
    /// <summary>Gets the formatted fall speed readout.</summary>
    [ObservableProperty]
    public partial string FallSpeedText { get; set; } = "1.00x";
    /// <summary>Gets or sets a value indicating whether note names appear on keys and blocks.</summary>
    [ObservableProperty]
    public partial bool ShowNoteNames { get; set; } = DefaultSettings.ShowNoteNames;
    /// <summary>Gets or sets a value indicating whether 1–5 piano fingerings appear on sheet music and falling blocks.</summary>
    [ObservableProperty]
    public partial bool ShowFingerings { get; set; } = DefaultSettings.ShowFingerings;
    /// <summary>Gets or sets the default pianist hand size used by Auto Fingering.</summary>
    [ObservableProperty]
    public partial HandSizeOption? SelectedDefaultHandSize
    {
        get; set;
    }
    /// <summary>Gets the localized span caption for <see cref="SelectedDefaultHandSize"/>.</summary>
    [ObservableProperty]
    public partial string DefaultHandSizeSpanText { get; set; } = AutoFingeringOptionLists.FormatHandSizeSpan(DefaultSettings.DefaultHandSize);
    /// <summary>Gets or sets the default Auto Fingering search depth option.</summary>
    [ObservableProperty]
    public partial FingeringDepthOption? SelectedDefaultFingeringDepth
    {
        get; set;
    }
    /// <summary>Gets or sets the default Auto Fingering hand scope option.</summary>
    [ObservableProperty]
    public partial HandScopeOption? SelectedDefaultFingeringHandScope
    {
        get; set;
    }
    /// <summary>Gets or sets the default single-track pitch split point (MIDI 0–127).</summary>
    [ObservableProperty]
    public partial int DefaultSplitPoint { get; set; } = DefaultSettings.SplitPoint;
    /// <summary>Gets the formatted default split point note label.</summary>
    [ObservableProperty]
    public partial string DefaultSplitPointLabel { get; set; } = "C4 (MIDI 60)";
    /// <summary>Gets or sets the right-hand hex color string.</summary>
    [ObservableProperty]
    public partial string RightHandColor { get; set; } = AppSettings.DefaultRightHandColor;
    /// <summary>Gets the validated right-hand preview hex color.</summary>
    [ObservableProperty]
    public partial string RightHandPreviewHex { get; set; } = AppSettings.DefaultRightHandColor;
    /// <summary>Gets the packed <c>0xAARRGGBB</c> color for the right-hand preview swatch.</summary>
    [ObservableProperty]
    public partial uint RightHandPreviewArgb { get; set; } = HexColorParser.ParseOrDefault(AppSettings.DefaultRightHandColor);
    /// <summary>Gets a value indicating whether <see cref="RightHandColor"/> is valid.</summary>
    [ObservableProperty]
    public partial bool IsRightHandColorValid { get; set; } = true;
    /// <summary>Gets or sets the left-hand hex color string.</summary>
    [ObservableProperty]
    public partial string LeftHandColor { get; set; } = AppSettings.DefaultLeftHandColor;
    /// <summary>Gets the validated left-hand preview hex color.</summary>
    [ObservableProperty]
    public partial string LeftHandPreviewHex { get; set; } = AppSettings.DefaultLeftHandColor;
    /// <summary>Gets the packed <c>0xAARRGGBB</c> color for the left-hand preview swatch.</summary>
    [ObservableProperty]
    public partial uint LeftHandPreviewArgb { get; set; } = HexColorParser.ParseOrDefault(AppSettings.DefaultLeftHandColor);
    /// <summary>Gets a value indicating whether <see cref="LeftHandColor"/> is valid.</summary>
    [ObservableProperty]
    public partial bool IsLeftHandColorValid { get; set; } = true;

    /// <summary>Synchronizes live piano and metronome volume sliders without re-triggering callbacks.</summary>
    public void SyncVolumes(double pianoVolumePercent, double metronomeVolumePercent)
    {
        WithSuppressedSync(() =>
        {
            PianoVolumePercent = ClampVolumePercent(pianoVolumePercent, DefaultPianoVolumePercent);
            MetronomeVolumePercent = ClampVolumePercent(metronomeVolumePercent, DefaultMetronomeVolumePercent);
        });
    }

    /// <summary>Normalizes any valid in-progress lowercase hex text in <see cref="RightHandColor"/> and <see cref="LeftHandColor"/> (e.g., on LostFocus).</summary>
    public void NormalizeHexInputs()
    {
        WithSuppressedSync(() =>
        {
            if (HexColorParser.TryParse(RightHandColor, out string rHex, out _) && !string.Equals(RightHandColor, rHex, StringComparison.Ordinal))
            {
                RightHandColor = rHex;
            }
            if (HexColorParser.TryParse(LeftHandColor, out string lHex, out _) && !string.Equals(LeftHandColor, lHex, StringComparison.Ordinal))
            {
                LeftHandColor = lHex;
            }
        });
    }

    /// <summary>Synchronizes all setting controls from <paramref name="settings"/> without re-saving.</summary>
    public void SyncFromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings n = settings.Normalize();
        WithSuppressedSync(() =>
        {
            LatencyOffsetMs = (decimal)n.LatencyOffsetMs;
            PerfectMs = n.PerfectMs;
            GoodMs = n.GoodMs;
            OkMs = n.OkMs;
            SelectedPlayModeStartReadiness = n.PlayModeStartReadiness;
            PlayModeCountdownSeconds = n.PlayModeCountdownSeconds;
            SelectedTheme = n.Theme;
            SelectedTextSize = TextSizeOptions.FirstOrDefault(o => o.Percent == n.TextScalePercent) ?? TextSizeOptions[0];
            FallSpeed = n.FallSpeed;
            FallSpeedText = $"{n.FallSpeed.ToString("F2", CultureInfo.CurrentCulture)}x";
            ShowNoteNames = n.ShowNoteNames;
            ShowFingerings = n.ShowFingerings;
            SelectedDefaultHandSize = AutoFingeringOptionLists.FindHandSizeOption(HandSizeOptions, n.DefaultHandSize);
            DefaultHandSizeSpanText = AutoFingeringOptionLists.FormatHandSizeSpan(n.DefaultHandSize);
            SelectedDefaultFingeringDepth = AutoFingeringOptionLists.FindDepthOption(FingeringDepthOptions, n.DefaultAutoFingeringDepth);
            SelectedDefaultFingeringHandScope = AutoFingeringOptionLists.FindHandScopeOption(FingeringHandScopeOptions, n.DefaultAutoFingeringHandScope);
            DefaultSplitPoint = n.SplitPoint;
            DefaultSplitPointLabel = ViewModelHelpers.FormatSplitPointLabel(n.SplitPoint);

            // MS-13: preserve in-progress user hex casing if it already parses to the exact same saved color so typing never jumps the TextBox caret to index 0.
            uint savedRightArgb = HexColorParser.ParseOrDefault(n.RightHandColor);
            if (!(HexColorParser.TryParse(RightHandColor, out _, out uint curRightArgb) && curRightArgb == savedRightArgb))
            {
                RightHandColor = n.RightHandColor;
            }
            RightHandPreviewHex = n.RightHandColor;
            RightHandPreviewArgb = savedRightArgb;
            IsRightHandColorValid = true;

            uint savedLeftArgb = HexColorParser.ParseOrDefault(n.LeftHandColor);
            if (!(HexColorParser.TryParse(LeftHandColor, out _, out uint curLeftArgb) && curLeftArgb == savedLeftArgb))
            {
                LeftHandColor = n.LeftHandColor;
            }
            LeftHandPreviewHex = n.LeftHandColor;
            LeftHandPreviewArgb = savedLeftArgb;
            IsLeftHandColorValid = true;

            SelectedOutputMode = n.OutputMode;
            MidiThruEnabled = n.MidiThruEnabled;
            SelectedLanguage = LanguageOptions.FirstOrDefault(o => !string.IsNullOrWhiteSpace(n.LanguageTag) && string.Equals(o.Tag, n.LanguageTag, StringComparison.OrdinalIgnoreCase)) ?? LanguageOptions[0];
            UpdatePresetActiveStates();
        });
    }

    /// <summary>Refreshes localized labels and culture-formatted readouts when the active language changes.</summary>
    public void RefreshLocalizedStrings()
    {
        string theme = SelectedTheme;
        MidiOutputMode outputMode = SelectedOutputMode;
        PlayModeStartReadiness readiness = SelectedPlayModeStartReadiness;
        HandSize handSize = SelectedDefaultHandSize?.Size ?? DefaultSettings.DefaultHandSize;
        int depth = SelectedDefaultFingeringDepth?.Depth ?? DefaultSettings.DefaultAutoFingeringDepth;
        AutoFingeringHandScope handScope = SelectedDefaultFingeringHandScope?.Scope ?? DefaultSettings.DefaultAutoFingeringHandScope;
        WithSuppressedSync(() =>
        {
            ThemeOptions = ["System", "Light", "Dark"];
            OutputModes = [MidiOutputMode.BuiltInPiano, MidiOutputMode.PianoMidiOut, MidiOutputMode.GsWavetableSynth, MidiOutputMode.None];
            PlayModeStartReadinessOptions = [PlayModeStartReadiness.Countdown, PlayModeStartReadiness.WaitForFirstKey];
            HandSizeOptions = AutoFingeringOptionLists.BuildHandSizeOptions();
            FingeringDepthOptions = AutoFingeringOptionLists.BuildDepthOptions();
            FingeringHandScopeOptions = AutoFingeringOptionLists.BuildHandScopeOptions();
            OnPropertyChanged(nameof(ThemeOptions));
            OnPropertyChanged(nameof(OutputModes));
            OnPropertyChanged(nameof(PlayModeStartReadinessOptions));
            OnPropertyChanged(nameof(HandSizeOptions));
            OnPropertyChanged(nameof(FingeringDepthOptions));
            OnPropertyChanged(nameof(FingeringHandScopeOptions));
            SelectedTheme = theme;
            SelectedOutputMode = outputMode;
            SelectedPlayModeStartReadiness = readiness;
            SelectedDefaultHandSize = AutoFingeringOptionLists.FindHandSizeOption(HandSizeOptions, handSize);
            DefaultHandSizeSpanText = AutoFingeringOptionLists.FormatHandSizeSpan(handSize);
            SelectedDefaultFingeringDepth = AutoFingeringOptionLists.FindDepthOption(FingeringDepthOptions, depth);
            SelectedDefaultFingeringHandScope = AutoFingeringOptionLists.FindHandScopeOption(FingeringHandScopeOptions, handScope);
            OnPropertyChanged(nameof(SelectedTheme));
            OnPropertyChanged(nameof(SelectedOutputMode));
            OnPropertyChanged(nameof(SelectedPlayModeStartReadiness));
            OnPropertyChanged(nameof(SelectedDefaultHandSize));
            OnPropertyChanged(nameof(SelectedDefaultFingeringDepth));
            OnPropertyChanged(nameof(SelectedDefaultFingeringHandScope));
        });

        for (int i = 0; i < RightHandPresetChips.Count; i++)
        {
            RightHandPresetChips[i].RefreshLocalizedName();
            LeftHandPresetChips[i].RefreshLocalizedName();
        }
        RefreshSystemTextScaleLabel(UiPlatformServices.ThemeService.SystemTextScaleFactor);
        FallSpeedText = $"{FallSpeed.ToString("F2", CultureInfo.CurrentCulture)}x";
        OnPropertyChanged(nameof(OutputDeviceSelectionToolTip));
        SyncFromDevices();
    }

    /// <summary>Synchronizes MIDI input/output device lists and connection status from <see cref="MidiDeviceManager"/>.</summary>
    public void SyncFromDevices()
    {
        MidiDeviceStateSnapshot s = _deviceManager.CurrentSnapshot;
        WithSuppressedSync(() =>
        {
            bool inReplaced = ReconcileDeviceOptions(_inputDeviceOptions, s.InputDevices, s.CurrentInputDevice?.DeviceIndex ?? -1, LocalizationService.GetString("NoMidiInputDetected"), out MidiDeviceOption? selIn);
            if (!Equals(SelectedInputDevice, selIn))
            {
                SelectedInputDevice = selIn;
            }
            if (inReplaced)
            {
                OnPropertyChanged(nameof(SelectedInputDevice));
                ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SelectedInputDevice)));
            }

            bool outReplaced = ReconcileDeviceOptions(_outputDeviceOptions, s.OutputDevices, s.CurrentOutputDevice?.DeviceIndex ?? -1, LocalizationService.GetString("NoMidiOutputDetected"), out MidiDeviceOption? selOut);
            if (!Equals(SelectedOutputDevice, selOut))
            {
                SelectedOutputDevice = selOut;
            }
            if (outReplaced)
            {
                OnPropertyChanged(nameof(SelectedOutputDevice));
                ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SelectedOutputDevice)));
            }

            SelectedOutputMode = s.OutputMode;
            IsPortBusy = s.InputState == MidiConnectionState.PortBusy;
            InputStatusText = s.InputState == MidiConnectionState.Disconnected && string.Equals(s.StatusMessage, "No MIDI piano connected.", StringComparison.Ordinal)
                ? LocalizationService.GetString("Midi_NoInputStatus")
                : s.StatusMessage;
            OutputStatusText = s.OutputMode == MidiOutputMode.BuiltInPiano
                ? LocalizationService.GetString("OutputStatus_BuiltInPiano")
                : s.OutputMode == MidiOutputMode.None
                    ? LocalizationService.GetString("OutputStatus_Muted")
                    : s.OutputMode == MidiOutputMode.PianoMidiOut && s.OutputState != MidiConnectionState.Connected
                        ? (!string.IsNullOrWhiteSpace(s.WarningMessage) ? $"{s.WarningMessage} {LocalizationService.GetString("AutoFallbackBuiltInPianoBanner")}" : LocalizationService.GetString("AutoFallbackBuiltInPianoBanner"))
                        : !string.IsNullOrWhiteSpace(s.WarningMessage) ? s.WarningMessage!
                        : s.CurrentOutputDevice is not null ? LocalizationService.Format("OutputStatus_ActiveFormat", s.CurrentOutputDevice.DisambiguatedName)
                        : LocalizationService.GetString("OutputStatus_Waiting");
        });
    }

    internal static bool ReconcileDeviceOptions(BatchObservableCollection<MidiDeviceOption> target, IReadOnlyList<MidiDeviceInfo> devices, int activeDeviceIndex, string placeholderLabel, out MidiDeviceOption? selectedOption)
    {
        if (devices.Count == 0)
        {
            bool changed = target.Count != 1 || target[0].DeviceIndex != -1 || !target[0].IsPlaceholder || !string.Equals(target[0].DisplayName, placeholderLabel, StringComparison.Ordinal);
            if (changed)
            {
                target.ReplaceAll([new MidiDeviceOption(-1, placeholderLabel, IsPlaceholder: true)]);
            }
            selectedOption = target[0];
            return changed;
        }

        // AUD-P1-11: when devices exist but none is connected, prepend a "Not connected" sentinel so ComboBox never falsely pre-selects device 0.
        bool hasActive = activeDeviceIndex >= 0 && devices.Any(d => d.DeviceIndex == activeDeviceIndex);
        if (!hasActive)
        {
            string notConnected = LocalizationService.GetString("Midi_NotConnectedOption");
            int expectedCount = devices.Count + 1;
            bool matchesWithSentinel = target.Count == expectedCount
                && target[0].DeviceIndex == -1
                && target[0].IsPlaceholder
                && string.Equals(target[0].DisplayName, notConnected, StringComparison.Ordinal);
            for (int i = 0; matchesWithSentinel && i < devices.Count; i++)
            {
                matchesWithSentinel = target[i + 1].DeviceIndex == devices[i].DeviceIndex
                    && !target[i + 1].IsPlaceholder
                    && string.Equals(target[i + 1].DisplayName, devices[i].DisambiguatedName, StringComparison.Ordinal);
            }
            if (!matchesWithSentinel)
            {
                var next = new MidiDeviceOption[expectedCount];
                next[0] = new MidiDeviceOption(-1, notConnected, IsPlaceholder: true);
                for (int i = 0; i < devices.Count; i++)
                {
                    next[i + 1] = new MidiDeviceOption(devices[i].DeviceIndex, devices[i].DisambiguatedName);
                }
                target.ReplaceAll(next);
            }
            selectedOption = target[0];
            return !matchesWithSentinel;
        }

        bool matches = target.Count == devices.Count;
        for (int i = 0; matches && i < devices.Count; i++)
        {
            matches = target[i].DeviceIndex == devices[i].DeviceIndex && !target[i].IsPlaceholder && string.Equals(target[i].DisplayName, devices[i].DisambiguatedName, StringComparison.Ordinal);
        }
        if (!matches)
        {
            target.ReplaceAll(devices.Select(static d => new MidiDeviceOption(d.DeviceIndex, d.DisambiguatedName)).ToArray());
        }
        selectedOption = target.FirstOrDefault(o => o.DeviceIndex == activeDeviceIndex) ?? target[0];
        return !matches;
    }

    /// <summary>Refreshes available MIDI input and output devices.</summary>
    [RelayCommand]
    public void RefreshDevices()
    {
        if (UseAsyncBackgroundWork)
        {
            _ = RunMidiDeviceOpAsync(() => _deviceManager.RefreshDevicesAsync(), "refreshing MIDI devices");
            return;
        }
        _deviceManager.RefreshDevices();
        SyncFromDevices();
    }

    /// <summary>Retries opening disconnected or port-busy MIDI devices.</summary>
    [RelayCommand]
    public void RetryConnection()
    {
        if (UseAsyncBackgroundWork)
        {
            _ = RunMidiDeviceOpAsync(async () => _ = await _deviceManager.RetryConnectionAsync().ConfigureAwait(true), "retrying MIDI connection");
            return;
        }
        _deviceManager.RetryConnection();
        SyncFromDevices();
    }

    private async Task RunMidiDeviceOpAsync(Func<Task> operation, string description)
    {
        IsMidiBusy = true;
        try
        {
            await operation().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, $"Async MIDI operation failed while {description}.", ex);
        }
        finally
        {
            IsMidiBusy = false;
            SyncFromDevices();
        }
    }

    /// <summary>Resets the saved latency offset to <c>0.0 ms</c>.</summary>
    [RelayCommand] public void ResetLatency() => SyncFromSettings(_applyAndPersistSettings(static s => s with { LatencyOffsetMs = 0.0 }));
    /// <summary>Opens the guided tap-along latency calibration dialog.</summary>
    [RelayCommand] public void OpenCalibration() => _openCalibration();
    /// <summary>Applies a preset hex color to the right hand.</summary>
    [RelayCommand]
    public void SelectRightHandPreset(string? hexColor)
    {
        if (!string.IsNullOrWhiteSpace(hexColor))
        {
            RightHandColor = hexColor;
        }
    }
    /// <summary>Applies a preset hex color to the left hand.</summary>
    [RelayCommand]
    public void SelectLeftHandPreset(string? hexColor)
    {
        if (!string.IsNullOrWhiteSpace(hexColor))
        {
            LeftHandColor = hexColor;
        }
    }
    /// <summary>Resets all application settings to their factory defaults.</summary>
    [RelayCommand] public void ResetToDefaults() => _resetAllToDefaults();

    partial void OnSelectedInputDeviceChanged(MidiDeviceOption? value)
    {
        if (!_suppressSync && value is { IsPlaceholder: false })
        {
            if (UseAsyncBackgroundWork)
            {
                _ = RunMidiDeviceOpAsync(async () => _ = await _deviceManager.SelectInputAsync(value.DeviceIndex).ConfigureAwait(true), "selecting MIDI input device");
            }
            else
            {
                _deviceManager.SelectInputDevice(value.DeviceIndex, out _);
            }
        }
    }

    partial void OnSelectedOutputDeviceChanged(MidiDeviceOption? value)
    {
        if (!_suppressSync && value is { IsPlaceholder: false })
        {
            if (UseAsyncBackgroundWork)
            {
                _ = RunMidiDeviceOpAsync(async () => _ = await _deviceManager.SelectOutputAsync(value.DeviceIndex).ConfigureAwait(true), "selecting MIDI output device");
            }
            else
            {
                _deviceManager.SelectOutputDevice(value.DeviceIndex, out _);
            }
        }
    }

    partial void OnSelectedOutputModeChanged(MidiOutputMode value)
    {
        if (!_suppressSync)
        {
            if (UseAsyncBackgroundWork)
            {
                _ = RunMidiDeviceOpAsync(() => _deviceManager.SetOutputModeAsync(value), "switching MIDI output mode");
            }
            else
            {
                _deviceManager.SetOutputMode(value);
            }
        }
    }

    partial void OnPianoVolumePercentChanged(double value)
    {
        double clamped = ClampVolumePercent(value, DefaultPianoVolumePercent);
        if (!double.IsFinite(value) || Math.Abs(clamped - value) > 1e-6)
        {
            WithSuppressedSync(() => PianoVolumePercent = clamped);
        }
        if (!_suppressSync)
        {
            _setPianoVolumePercent?.Invoke(clamped);
        }
    }

    partial void OnMetronomeVolumePercentChanged(double value)
    {
        double clamped = ClampVolumePercent(value, DefaultMetronomeVolumePercent);
        if (!double.IsFinite(value) || Math.Abs(clamped - value) > 1e-6)
        {
            WithSuppressedSync(() => MetronomeVolumePercent = clamped);
        }
        if (!_suppressSync)
        {
            _setMetronomeVolumePercent?.Invoke(clamped);
        }
    }

    partial void OnMidiThruEnabledChanged(bool value) => PersistIfActive(s => s with { MidiThruEnabled = value });
    partial void OnSelectedLanguageChanged(LanguageOption? value) => PersistIfActive(s => value is null ? s : s with { LanguageTag = value.Tag });
    partial void OnSelectedTextSizeChanged(TextSizeOption? value) => PersistIfActive(s => value is null ? s : s with { TextScalePercent = value.Percent });
    partial void OnShowNoteNamesChanged(bool value) => PersistIfActive(s => s with { ShowNoteNames = value });
    partial void OnShowFingeringsChanged(bool value) => PersistIfActive(s => s with { ShowFingerings = value });
    partial void OnSelectedDefaultFingeringDepthChanged(FingeringDepthOption? value) => PersistIfActive(s => value is null ? s : s with { DefaultAutoFingeringDepth = value.Depth });
    partial void OnSelectedDefaultFingeringHandScopeChanged(HandScopeOption? value) => PersistIfActive(s => value is null ? s : s with { DefaultAutoFingeringHandScope = value.Scope });

    partial void OnSelectedDefaultHandSizeChanged(HandSizeOption? value)
    {
        if (value is null)
        {
            return;
        }
        DefaultHandSizeSpanText = AutoFingeringOptionLists.FormatHandSizeSpan(value.Size);
        PersistIfActive(s => s with { DefaultHandSize = value.Size });
    }

    partial void OnLatencyOffsetMsChanged(decimal? value)
    {
        if (!_suppressSync && value.HasValue)
        {
            double offset = Math.Round(Math.Clamp((double)value.Value, -500.0, 500.0), 1, MidpointRounding.AwayFromZero);
            PersistAndResyncIfMismatch(s => s with { LatencyOffsetMs = offset }, saved => (decimal)saved.LatencyOffsetMs != value.Value, nameof(LatencyOffsetMs), alwaysSync: false);
        }
    }

    partial void OnPerfectMsChanged(decimal? value) => ApplyClampedInt(value, 1, 500, s => s.PerfectMs, (s, v) => s with { PerfectMs = v }, nameof(PerfectMs));
    partial void OnGoodMsChanged(decimal? value) => ApplyClampedInt(value, 1, 1000, s => s.GoodMs, (s, v) => s with { GoodMs = v }, nameof(GoodMs));
    partial void OnOkMsChanged(decimal? value) => ApplyClampedInt(value, 1, 2000, s => s.OkMs, (s, v) => s with { OkMs = v }, nameof(OkMs));
    partial void OnPlayModeCountdownSecondsChanged(decimal? value) => ApplyClampedInt(value, AppSettings.MinPlayModeCountdownSeconds, AppSettings.MaxPlayModeCountdownSeconds, s => s.PlayModeCountdownSeconds, (s, v) => s with { PlayModeCountdownSeconds = v }, nameof(PlayModeCountdownSeconds));
    partial void OnSelectedPlayModeStartReadinessChanged(PlayModeStartReadiness value) => PersistAndResyncIfMismatch(s => s with { PlayModeStartReadiness = value }, saved => saved.PlayModeStartReadiness != value, nameof(SelectedPlayModeStartReadiness), alwaysSync: false);

    partial void OnSelectedThemeChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            PersistAndResyncIfMismatch(s => s with { Theme = value }, saved => !string.Equals(value, saved.Theme, StringComparison.Ordinal), nameof(SelectedTheme), alwaysSync: false);
        }
    }

    partial void OnFallSpeedChanged(double value)
    {
        double clamped = double.IsFinite(value) ? Math.Clamp(value, 0.25, 4.0) : DefaultSettings.FallSpeed;
        FallSpeedText = $"{clamped.ToString("F2", CultureInfo.CurrentCulture)}x";
        PersistAndResyncIfMismatch(s => s with { FallSpeed = clamped }, saved => !double.IsFinite(value) || Math.Abs(saved.FallSpeed - value) > 1e-6, nameof(FallSpeed), alwaysSync: false);
    }

    partial void OnDefaultSplitPointChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, 127);
        DefaultSplitPointLabel = ViewModelHelpers.FormatSplitPointLabel(clamped);
        PersistAndResyncIfMismatch(s => s with { SplitPoint = clamped }, saved => saved.SplitPoint != value, nameof(DefaultSplitPoint), alwaysSync: false);
    }

    private void ApplyClampedInt(decimal? value, int min, int max, Func<AppSettings, int> read, Func<AppSettings, int, AppSettings> mutate, string propName)
    {
        if (value.HasValue)
        {
            int clamped = Math.Clamp((int)Math.Round(value.Value), min, max);
            PersistAndResyncIfMismatch(s => mutate(s, clamped), saved => read(saved) != value.Value, propName, alwaysSync: true);
        }
    }

    private void PersistAndResyncIfMismatch(Func<AppSettings, AppSettings> mutate, Func<AppSettings, bool> isMismatch, string propName, bool alwaysSync)
    {
        if (_suppressSync)
        {
            return;
        }
        AppSettings saved = _applyAndPersistSettings(mutate);
        bool mismatch = isMismatch(saved);
        if (alwaysSync || mismatch)
        {
            SyncFromSettings(saved);
        }
        if (mismatch)
        {
            ViewModelHelpers.PostResync(() => OnPropertyChanged(propName));
        }
    }

    partial void OnRightHandColorChanged(string value) =>
        ApplyHandColor(value, v => IsRightHandColorValid = v, (hex, argb) =>
        {
            RightHandPreviewHex = hex;
            RightHandPreviewArgb = argb;
        }, (s, v) => s with { RightHandColor = v });

    partial void OnLeftHandColorChanged(string value) =>
        ApplyHandColor(value, v => IsLeftHandColorValid = v, (hex, argb) =>
        {
            LeftHandPreviewHex = hex;
            LeftHandPreviewArgb = argb;
        }, (s, v) => s with { LeftHandColor = v });

    private void ApplyHandColor(string value, Action<bool> setValid, Action<string, uint> setPreview, Func<AppSettings, string, AppSettings> mutate)
    {
        if (_suppressSync)
        {
            return;
        }
        if (HexColorParser.TryParse(value, out string normalizedHex, out uint argb))
        {
            setValid(true);
            setPreview(normalizedHex, argb);
            // MS-13: persist normalized uppercase hex without rewriting the live TextBox string so typing lowercase or 8-digit ARGB hex never jumps the caret to 0.
            _ = _applyAndPersistSettings(s => mutate(s, normalizedHex));
        }
        else
        {
            setValid(false);
        }
        UpdatePresetActiveStates();
    }

    private void UpdatePresetActiveStates()
    {
        string? rNorm = HexColorParser.TryParse(RightHandColor, out string r, out _) ? r : null;
        string? lNorm = HexColorParser.TryParse(LeftHandColor, out string l, out _) ? l : null;
        for (int i = 0; i < RightHandPresetChips.Count; i++)
        {
            RightHandPresetChips[i].IsActive = rNorm is not null && string.Equals(RightHandPresetChips[i].HexColor, rNorm, StringComparison.OrdinalIgnoreCase);
            LeftHandPresetChips[i].IsActive = lNorm is not null && string.Equals(LeftHandPresetChips[i].HexColor, lNorm, StringComparison.OrdinalIgnoreCase);
        }
    }
}
