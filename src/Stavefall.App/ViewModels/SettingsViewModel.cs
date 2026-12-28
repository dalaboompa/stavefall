using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stavefall.App.Localization;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;

namespace Stavefall.App.ViewModels;

/// <summary>Represents a single clickable hand color preset swatch item.</summary>
public sealed partial class HandColorPresetItem : ObservableObject
{
    /// <summary>Initializes a new instance of <see cref="HandColorPresetItem"/>.</summary>
    public HandColorPresetItem(string name, string hexColor)
    {
        Name = name;
        HexColor = hexColor;
        SwatchColorArgb = HexColorParser.ParseOrDefault(hexColor);
    }

    /// <summary>Gets the display name of the color preset.</summary>
    public string Name
    {
        get;
    }
    /// <summary>Gets the hex color string of the preset.</summary>
    public string HexColor
    {
        get;
    }
    /// <summary>Gets the packed <c>0xAARRGGBB</c> color value rendered inside the swatch dot.</summary>
    public uint SwatchColorArgb
    {
        get;
    }
    /// <summary>Gets or sets a value indicating whether this preset matches the active hand color.</summary>
    [ObservableProperty] private bool _isActive;
}

/// <summary>A text size choice in Settings; <see cref="Percent"/> 0 follows the Windows text size.</summary>
public sealed record TextSizeOption(int Percent, string Label)
{
    /// <inheritdoc />
    public override string ToString() => Label;
}

/// <summary>View model for the Settings page covering all <see cref="AppSettings"/> properties and MIDI devices.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private static readonly AppSettings DefaultSettings = new AppSettings().Normalize();
    private static readonly (string Name, string Hex)[] PresetDefs =
    [
        ("Blue", "#2563EB"), ("Sky", "#0284C7"), ("Violet", "#7C3AED"), ("Rose", "#DB2777"),
        ("Green", "#16A34A"), ("Teal", "#0D9488"), ("Orange", "#EA580C"), ("Crimson", "#DC2626")
    ];

    private readonly MidiDeviceManager _deviceManager;
    private readonly Func<Func<AppSettings, AppSettings>, AppSettings> _applyAndPersistSettings;
    private readonly Action _resetAllToDefaults, _openCalibration;
    private readonly BatchObservableCollection<MidiDeviceOption> _inputDeviceOptions = [], _outputDeviceOptions = [];
    private bool _suppressSync;

    /// <summary>Initializes a new instance of <see cref="SettingsViewModel"/>.</summary>
    public SettingsViewModel(
        MidiDeviceManager deviceManager, AppSettings initialSettings,
        Func<Func<AppSettings, AppSettings>, AppSettings> applyAndPersistSettings,
        Action resetAllToDefaults, Action openCalibration)
    {
        _deviceManager = deviceManager ?? throw new ArgumentNullException(nameof(deviceManager));
        _applyAndPersistSettings = applyAndPersistSettings ?? throw new ArgumentNullException(nameof(applyAndPersistSettings));
        _resetAllToDefaults = resetAllToDefaults ?? throw new ArgumentNullException(nameof(resetAllToDefaults));
        _openCalibration = openCalibration ?? throw new ArgumentNullException(nameof(openCalibration));
        RightHandPresetChips = PresetDefs.Select(static p => new HandColorPresetItem(p.Name, p.Hex)).ToList();
        LeftHandPresetChips = PresetDefs.Select(static p => new HandColorPresetItem(p.Name, p.Hex)).ToList();
        TextSizeOptions = BuildTextSizeOptions(UiPlatformServices.ThemeService.SystemTextScaleFactor);
        HandSizeOptions = AutoFingeringOptionLists.BuildHandSizeOptions();
        FingeringDepthOptions = AutoFingeringOptionLists.BuildDepthOptions();
        SyncFromSettings(initialSettings);
        SyncFromDevices();
    }

    private static List<TextSizeOption> BuildTextSizeOptions(double systemScaleFactor) =>
    [
        new TextSizeOption(
            0,
            LocalizationService.Format(
                "Settings_WindowsTextScaleFormat",
                Math.Round(systemScaleFactor * 100).ToString(CultureInfo.CurrentCulture))),
        .. AppSettings.TextScalePercentOptions.Select(static p => new TextSizeOption(p, $"{p.ToString(CultureInfo.CurrentCulture)}%")),
    ];

    /// <summary>Refreshes the Windows text-size label after a live OS <c>TextScaleFactorChanged</c> notification.</summary>
    public void RefreshSystemTextScaleLabel(double systemScaleFactor)
    {
        int selectedPercent = SelectedTextSize?.Percent ?? 0;
        _suppressSync = true;
        try
        {
            TextSizeOptions = BuildTextSizeOptions(systemScaleFactor);
            OnPropertyChanged(nameof(TextSizeOptions));
            SelectedTextSize = TextSizeOptions.FirstOrDefault(o => o.Percent == selectedPercent) ?? TextSizeOptions[0];
            OnPropertyChanged(nameof(SelectedTextSize));
        }
        finally { _suppressSync = false; }
    }

    /// <summary>Gets the interface text size choices: follow Windows, then fixed sizes.</summary>
    public IReadOnlyList<TextSizeOption> TextSizeOptions
    {
        get; private set;
    }
    /// <summary>Gets or sets the selected interface text size.</summary>
    [ObservableProperty] private TextSizeOption? _selectedTextSize;

    /// <summary>Gets the available theme options.</summary>
    public IReadOnlyList<string> ThemeOptions { get; private set; } = ["System", "Light", "Dark"];
    /// <summary>Gets the available MIDI playback output modes.</summary>
    public IReadOnlyList<MidiOutputMode> OutputModes { get; private set; } = [MidiOutputMode.BuiltInPiano, MidiOutputMode.PianoMidiOut, MidiOutputMode.GsWavetableSynth, MidiOutputMode.None];
    /// <summary>Gets the available Play Along start-readiness options.</summary>
    public IReadOnlyList<PlayModeStartReadiness> PlayModeStartReadinessOptions { get; private set; } = [PlayModeStartReadiness.Countdown, PlayModeStartReadiness.WaitForFirstKey];
    /// <summary>Gets the available Auto Fingering default hand-size presets (<c>XXS..XXL</c>).</summary>
    public IReadOnlyList<HandSizeOption> HandSizeOptions
    {
        get; private set;
    }
    /// <summary>Gets the available Auto Fingering default search-depth choices (<c>Auto</c>, <c>5..9</c>).</summary>
    public IReadOnlyList<FingeringDepthOption> FingeringDepthOptions
    {
        get; private set;
    }
    private readonly LocalizationService _localization = LocalizationService.Instance;

    /// <summary>Gets the available display language options.</summary>
    public IReadOnlyList<LanguageOption> LanguageOptions => _localization.SupportedLanguages;
    /// <summary>Gets or sets the selected display language option.</summary>
    [ObservableProperty] private LanguageOption? _selectedLanguage;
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
    /// <summary>Gets a tooltip explaining the current MIDI output port enablement state.</summary>
    public string OutputDeviceSelectionToolTip => SelectedOutputMode switch
    {
        MidiOutputMode.BuiltInPiano => LocalizationService.GetString("OutputToolTip_BuiltInPiano"),
        MidiOutputMode.PianoMidiOut => LocalizationService.GetString("OutputToolTip_PianoMidiOut"),
        MidiOutputMode.GsWavetableSynth => LocalizationService.GetString("OutputToolTip_GsWavetable"),
        _ => LocalizationService.GetString("OutputToolTip_None")
    };

    /// <summary>Gets or sets the selected MIDI input device.</summary>
    [ObservableProperty] private MidiDeviceOption? _selectedInputDevice;
    /// <summary>Gets or sets the selected MIDI output device.</summary>
    [ObservableProperty] private MidiDeviceOption? _selectedOutputDevice;
    /// <summary>Gets or sets the selected MIDI output mode.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsOutputDeviceSelectionEnabled)), NotifyPropertyChangedFor(nameof(OutputDeviceSelectionToolTip))]
    private MidiOutputMode _selectedOutputMode = MidiOutputMode.BuiltInPiano;
    /// <summary>Gets or sets a value indicating whether live MIDI controller notes route through to the active synthesizer.</summary>
    [ObservableProperty] private bool _midiThruEnabled = true;
    /// <summary>Gets the current MIDI input status description.</summary>
    [ObservableProperty] private string _inputStatusText = "No MIDI input connected";
    /// <summary>Gets the current MIDI output status or warning description.</summary>
    [ObservableProperty] private string _outputStatusText = "No MIDI output connected";
    /// <summary>Gets a value indicating whether the MIDI input port is busy.</summary>
    [ObservableProperty] private bool _isPortBusy;
    /// <summary>Gets or sets the saved latency offset in milliseconds (-500 to +500).</summary>
    [ObservableProperty] private decimal? _latencyOffsetMs = 0m;
    /// <summary>Gets or sets the Perfect grading timing window in milliseconds (1–500).</summary>
    [ObservableProperty] private decimal? _perfectMs = DefaultSettings.PerfectMs;
    /// <summary>Gets or sets the Good grading timing window in milliseconds (1–1000).</summary>
    [ObservableProperty] private decimal? _goodMs = DefaultSettings.GoodMs;
    /// <summary>Gets or sets the OK grading timing window in milliseconds (1–2000).</summary>
    [ObservableProperty] private decimal? _okMs = DefaultSettings.OkMs;
    /// <summary>Gets or sets the Play Along start-readiness behavior.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPlayModeCountdownEnabled))]
    private PlayModeStartReadiness _selectedPlayModeStartReadiness = AppSettings.DefaultPlayModeStartReadiness;
    /// <summary>Gets a value indicating whether the Play Along countdown duration input is enabled.</summary>
    public bool IsPlayModeCountdownEnabled => SelectedPlayModeStartReadiness == PlayModeStartReadiness.Countdown;
    /// <summary>Gets or sets the Play Along start-readiness countdown duration in seconds (0–10).</summary>
    [ObservableProperty] private decimal? _playModeCountdownSeconds = DefaultSettings.PlayModeCountdownSeconds;
    /// <summary>Gets or sets the selected theme name.</summary>
    [ObservableProperty] private string _selectedTheme = AppSettings.DefaultTheme;
    /// <summary>Gets or sets the falling-note speed multiplier (0.25–4.0).</summary>
    [ObservableProperty] private double _fallSpeed = DefaultSettings.FallSpeed;
    /// <summary>Gets the formatted fall speed readout.</summary>
    [ObservableProperty] private string _fallSpeedText = "1.00x";
    /// <summary>Gets or sets a value indicating whether note names appear on keys and blocks.</summary>
    [ObservableProperty] private bool _showNoteNames = DefaultSettings.ShowNoteNames;
    /// <summary>Gets or sets a value indicating whether 1–5 piano fingerings appear on sheet music and falling blocks.</summary>
    [ObservableProperty] private bool _showFingerings = DefaultSettings.ShowFingerings;
    /// <summary>Gets or sets the default pianist hand size used by Auto Fingering.</summary>
    [ObservableProperty] private HandSizeOption? _selectedDefaultHandSize;
    /// <summary>Gets the localized span caption for <see cref="SelectedDefaultHandSize"/>.</summary>
    [ObservableProperty] private string _defaultHandSizeSpanText = AutoFingeringOptionLists.FormatHandSizeSpan(DefaultSettings.DefaultHandSize);
    /// <summary>Gets or sets the default Auto Fingering search depth option.</summary>
    [ObservableProperty] private FingeringDepthOption? _selectedDefaultFingeringDepth;
    /// <summary>Gets or sets the default single-track pitch split point (MIDI 0–127).</summary>
    [ObservableProperty] private int _defaultSplitPoint = DefaultSettings.SplitPoint;
    /// <summary>Gets the formatted default split point note label.</summary>
    [ObservableProperty] private string _defaultSplitPointLabel = "C4 (MIDI 60)";
    /// <summary>Gets or sets the right-hand hex color string.</summary>
    [ObservableProperty] private string _rightHandColor = AppSettings.DefaultRightHandColor;
    /// <summary>Gets the validated right-hand preview hex color.</summary>
    [ObservableProperty] private string _rightHandPreviewHex = AppSettings.DefaultRightHandColor;
    /// <summary>Gets the packed <c>0xAARRGGBB</c> color for the right-hand preview swatch.</summary>
    [ObservableProperty] private uint _rightHandPreviewArgb = HexColorParser.ParseOrDefault(AppSettings.DefaultRightHandColor);
    /// <summary>Gets a value indicating whether <see cref="RightHandColor"/> is valid.</summary>
    [ObservableProperty] private bool _isRightHandColorValid = true;
    /// <summary>Gets or sets the left-hand hex color string.</summary>
    [ObservableProperty] private string _leftHandColor = AppSettings.DefaultLeftHandColor;
    /// <summary>Gets the validated left-hand preview hex color.</summary>
    [ObservableProperty] private string _leftHandPreviewHex = AppSettings.DefaultLeftHandColor;
    /// <summary>Gets the packed <c>0xAARRGGBB</c> color for the left-hand preview swatch.</summary>
    [ObservableProperty] private uint _leftHandPreviewArgb = HexColorParser.ParseOrDefault(AppSettings.DefaultLeftHandColor);
    /// <summary>Gets a value indicating whether <see cref="LeftHandColor"/> is valid.</summary>
    [ObservableProperty] private bool _isLeftHandColorValid = true;

    /// <summary>Synchronizes all setting controls from <paramref name="settings"/> without re-saving.</summary>
    public void SyncFromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings n = settings.Normalize();
        _suppressSync = true;
        try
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
            DefaultSplitPoint = n.SplitPoint;
            DefaultSplitPointLabel = ViewModelHelpers.FormatSplitPointLabel(n.SplitPoint);
            RightHandColor = n.RightHandColor;
            LeftHandColor = n.LeftHandColor;
            IsRightHandColorValid = IsLeftHandColorValid = true;
            RightHandPreviewHex = n.RightHandColor;
            RightHandPreviewArgb = HexColorParser.ParseOrDefault(n.RightHandColor);
            LeftHandPreviewHex = n.LeftHandColor;
            LeftHandPreviewArgb = HexColorParser.ParseOrDefault(n.LeftHandColor);
            SelectedOutputMode = n.OutputMode;
            MidiThruEnabled = n.MidiThruEnabled;
            SelectedLanguage = FindLanguageOption(n.LanguageTag);
            UpdatePresetActiveStates();
        }
        finally { _suppressSync = false; }
    }

    /// <summary>Refreshes localized labels and culture-formatted readouts when the active language changes.</summary>
    public void RefreshLocalizedStrings()
    {
        string currentTheme = SelectedTheme;
        MidiOutputMode currentOutputMode = SelectedOutputMode;
        PlayModeStartReadiness currentReadiness = SelectedPlayModeStartReadiness;
        HandSize currentHandSize = SelectedDefaultHandSize?.Size ?? DefaultSettings.DefaultHandSize;
        int currentDepth = SelectedDefaultFingeringDepth?.Depth ?? DefaultSettings.DefaultAutoFingeringDepth;
        _suppressSync = true;
        try
        {
            ThemeOptions = ["System", "Light", "Dark"];
            OutputModes = [MidiOutputMode.BuiltInPiano, MidiOutputMode.PianoMidiOut, MidiOutputMode.GsWavetableSynth, MidiOutputMode.None];
            PlayModeStartReadinessOptions = [PlayModeStartReadiness.Countdown, PlayModeStartReadiness.WaitForFirstKey];
            HandSizeOptions = AutoFingeringOptionLists.BuildHandSizeOptions();
            FingeringDepthOptions = AutoFingeringOptionLists.BuildDepthOptions();
            OnPropertyChanged(nameof(ThemeOptions));
            OnPropertyChanged(nameof(OutputModes));
            OnPropertyChanged(nameof(PlayModeStartReadinessOptions));
            OnPropertyChanged(nameof(HandSizeOptions));
            OnPropertyChanged(nameof(FingeringDepthOptions));
            SelectedTheme = currentTheme;
            SelectedOutputMode = currentOutputMode;
            SelectedPlayModeStartReadiness = currentReadiness;
            SelectedDefaultHandSize = AutoFingeringOptionLists.FindHandSizeOption(HandSizeOptions, currentHandSize);
            DefaultHandSizeSpanText = AutoFingeringOptionLists.FormatHandSizeSpan(currentHandSize);
            SelectedDefaultFingeringDepth = AutoFingeringOptionLists.FindDepthOption(FingeringDepthOptions, currentDepth);
            OnPropertyChanged(nameof(SelectedTheme));
            OnPropertyChanged(nameof(SelectedOutputMode));
            OnPropertyChanged(nameof(SelectedPlayModeStartReadiness));
            OnPropertyChanged(nameof(SelectedDefaultHandSize));
            OnPropertyChanged(nameof(SelectedDefaultFingeringDepth));
        }
        finally { _suppressSync = false; }

        RefreshSystemTextScaleLabel(UiPlatformServices.ThemeService.SystemTextScaleFactor);
        FallSpeedText = $"{FallSpeed.ToString("F2", CultureInfo.CurrentCulture)}x";
        OnPropertyChanged(nameof(OutputDeviceSelectionToolTip));
        SyncFromDevices();
    }

    /// <summary>Synchronizes MIDI input/output device lists and connection status from <see cref="MidiDeviceManager"/>.</summary>
    public void SyncFromDevices()
    {
        MidiDeviceStateSnapshot s = _deviceManager.CurrentSnapshot;
        _suppressSync = true;
        try
        {
            ReconcileDeviceOptions(_inputDeviceOptions, s.InputDevices, s.CurrentInputDevice?.DeviceIndex ?? -1, LocalizationService.GetString("NoMidiInputDetected"), out MidiDeviceOption? selIn);
            if (!Equals(SelectedInputDevice, selIn))
            {
                SelectedInputDevice = selIn;
            }
            ReconcileDeviceOptions(_outputDeviceOptions, s.OutputDevices, s.CurrentOutputDevice?.DeviceIndex ?? -1, LocalizationService.GetString("NoMidiOutputDetected"), out MidiDeviceOption? selOut);
            if (!Equals(SelectedOutputDevice, selOut))
            {
                SelectedOutputDevice = selOut;
            }
            SelectedOutputMode = s.OutputMode;
            IsPortBusy = s.InputState == MidiConnectionState.PortBusy;
            InputStatusText = s.StatusMessage;
            OutputStatusText = s.OutputMode == MidiOutputMode.BuiltInPiano
                ? LocalizationService.GetString("OutputStatus_BuiltInPiano")
                : s.OutputMode == MidiOutputMode.None
                    ? LocalizationService.GetString("OutputStatus_Muted")
                    : s.OutputMode == MidiOutputMode.PianoMidiOut && s.OutputState != MidiConnectionState.Connected
                        ? (!string.IsNullOrWhiteSpace(s.WarningMessage)
                            ? $"{s.WarningMessage} {LocalizationService.GetString("AutoFallbackBuiltInPianoBanner")}"
                            : LocalizationService.GetString("AutoFallbackBuiltInPianoBanner"))
                        : !string.IsNullOrWhiteSpace(s.WarningMessage) ? s.WarningMessage!
                        : s.CurrentOutputDevice is not null ? LocalizationService.Format("OutputStatus_ActiveFormat", s.CurrentOutputDevice.DisambiguatedName)
                        : LocalizationService.GetString("OutputStatus_Waiting");
        }
        finally { _suppressSync = false; }
    }

    internal static void ReconcileDeviceOptions(
        BatchObservableCollection<MidiDeviceOption> target, IReadOnlyList<MidiDeviceInfo> devices,
        int activeDeviceIndex, string placeholderLabel, out MidiDeviceOption? selectedOption)
    {
        if (devices.Count == 0)
        {
            if (target.Count != 1 || target[0].DeviceIndex != -1 || !target[0].IsPlaceholder || !string.Equals(target[0].DisplayName, placeholderLabel, StringComparison.Ordinal))
            {
                target.ReplaceAll([new MidiDeviceOption(-1, placeholderLabel, IsPlaceholder: true)]);
            }
            selectedOption = target[0];
            return;
        }

        bool matches = target.Count == devices.Count;
        for (int i = 0; matches && i < devices.Count; i++)
        {
            if (target[i].DeviceIndex != devices[i].DeviceIndex || target[i].IsPlaceholder || !string.Equals(target[i].DisplayName, devices[i].DisambiguatedName, StringComparison.Ordinal))
            {
                matches = false;
            }
        }
        if (!matches)
        {
            target.ReplaceAll(devices.Select(static d => new MidiDeviceOption(d.DeviceIndex, d.DisambiguatedName)).ToArray());
        }
        selectedOption = target.FirstOrDefault(o => o.DeviceIndex == activeDeviceIndex) ?? target[0];
    }

    /// <summary>Refreshes available MIDI input and output devices.</summary>
    [RelayCommand]
    public void RefreshDevices()
    {
        _deviceManager.RefreshDevices();
        SyncFromDevices();
    }
    /// <summary>Retries opening disconnected or port-busy MIDI devices.</summary>
    [RelayCommand]
    public void RetryConnection()
    {
        _deviceManager.RetryConnection();
        SyncFromDevices();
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
            _deviceManager.SelectInputDevice(value.DeviceIndex, out _);
        }
    }
    partial void OnSelectedOutputDeviceChanged(MidiDeviceOption? value)
    {
        if (!_suppressSync && value is { IsPlaceholder: false })
        {
            _deviceManager.SelectOutputDevice(value.DeviceIndex, out _);
        }
    }
    partial void OnSelectedOutputModeChanged(MidiOutputMode value)
    {
        if (!_suppressSync)
        {
            _deviceManager.SetOutputMode(value);
        }
    }
    partial void OnMidiThruEnabledChanged(bool value)
    {
        if (!_suppressSync)
        {
            _applyAndPersistSettings(s => s with { MidiThruEnabled = value });
        }
    }
    partial void OnSelectedLanguageChanged(LanguageOption? value)
    {
        if (!_suppressSync && value is not null)
        {
            _applyAndPersistSettings(s => s with { LanguageTag = value.Tag });
        }
    }
    partial void OnSelectedTextSizeChanged(TextSizeOption? value)
    {
        if (!_suppressSync && value is not null)
        {
            _applyAndPersistSettings(s => s with { TextScalePercent = value.Percent });
        }
    }
    partial void OnShowNoteNamesChanged(bool value)
    {
        if (!_suppressSync)
        {
            _applyAndPersistSettings(s => s with { ShowNoteNames = value });
        }
    }

    partial void OnShowFingeringsChanged(bool value)
    {
        if (!_suppressSync)
        {
            _applyAndPersistSettings(s => s with { ShowFingerings = value });
        }
    }

    partial void OnSelectedDefaultHandSizeChanged(HandSizeOption? value)
    {
        if (value is null)
        {
            return;
        }
        DefaultHandSizeSpanText = AutoFingeringOptionLists.FormatHandSizeSpan(value.Size);
        if (!_suppressSync)
        {
            _applyAndPersistSettings(s => s with { DefaultHandSize = value.Size });
        }
    }

    partial void OnSelectedDefaultFingeringDepthChanged(FingeringDepthOption? value)
    {
        if (!_suppressSync && value is not null)
        {
            _applyAndPersistSettings(s => s with { DefaultAutoFingeringDepth = value.Depth });
        }
    }

    partial void OnLatencyOffsetMsChanged(decimal? value)
    {
        if (_suppressSync || !value.HasValue)
        {
            return;
        }
        double offset = Math.Round(Math.Clamp((double)value.Value, -500.0, 500.0), 1, MidpointRounding.AwayFromZero);
        AppSettings saved = _applyAndPersistSettings(s => s with { LatencyOffsetMs = offset });
        if ((decimal)saved.LatencyOffsetMs != value.Value)
        {
            SyncFromSettings(saved);
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(LatencyOffsetMs)));
        }
    }

    partial void OnPerfectMsChanged(decimal? value) => ApplyTimingWindow(value, 500, s => s.PerfectMs, (s, v) => s with { PerfectMs = v }, nameof(PerfectMs));
    partial void OnGoodMsChanged(decimal? value) => ApplyTimingWindow(value, 1000, s => s.GoodMs, (s, v) => s with { GoodMs = v }, nameof(GoodMs));
    partial void OnOkMsChanged(decimal? value) => ApplyTimingWindow(value, 2000, s => s.OkMs, (s, v) => s with { OkMs = v }, nameof(OkMs));

    partial void OnSelectedPlayModeStartReadinessChanged(PlayModeStartReadiness value)
    {
        if (_suppressSync)
        {
            return;
        }
        AppSettings saved = _applyAndPersistSettings(s => s with { PlayModeStartReadiness = value });
        if (saved.PlayModeStartReadiness != value)
        {
            SyncFromSettings(saved);
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SelectedPlayModeStartReadiness)));
        }
    }

    partial void OnPlayModeCountdownSecondsChanged(decimal? value)
    {
        if (_suppressSync || !value.HasValue)
        {
            return;
        }
        int clamped = Math.Clamp((int)Math.Round(value.Value), AppSettings.MinPlayModeCountdownSeconds, AppSettings.MaxPlayModeCountdownSeconds);
        AppSettings saved = _applyAndPersistSettings(s => s with { PlayModeCountdownSeconds = clamped });
        SyncFromSettings(saved);
        if (saved.PlayModeCountdownSeconds != value.Value)
        {
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(PlayModeCountdownSeconds)));
        }
    }

    private void ApplyTimingWindow(decimal? value, int max, Func<AppSettings, int> read, Func<AppSettings, int, AppSettings> mutate, string propName)
    {
        if (_suppressSync || !value.HasValue)
        {
            return;
        }
        int clamped = Math.Clamp((int)Math.Round(value.Value), 1, max);
        AppSettings saved = _applyAndPersistSettings(s => mutate(s, clamped));
        SyncFromSettings(saved);
        if (read(saved) != value.Value)
        {
            ViewModelHelpers.PostResync(() => OnPropertyChanged(propName));
        }
    }

    partial void OnSelectedThemeChanged(string value)
    {
        if (_suppressSync || string.IsNullOrWhiteSpace(value))
        {
            return;
        }
        AppSettings saved = _applyAndPersistSettings(s => s with { Theme = value });
        if (!string.Equals(value, saved.Theme, StringComparison.Ordinal))
        {
            SyncFromSettings(saved);
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SelectedTheme)));
        }
    }

    partial void OnFallSpeedChanged(double value)
    {
        double clamped = double.IsFinite(value) ? Math.Clamp(value, 0.25, 4.0) : DefaultSettings.FallSpeed;
        FallSpeedText = $"{clamped.ToString("F2", CultureInfo.CurrentCulture)}x";
        if (_suppressSync)
        {
            return;
        }
        AppSettings saved = _applyAndPersistSettings(s => s with { FallSpeed = clamped });
        if (!double.IsFinite(value) || Math.Abs(saved.FallSpeed - value) > 1e-6)
        {
            SyncFromSettings(saved);
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(FallSpeed)));
        }
    }

    partial void OnDefaultSplitPointChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, 127);
        DefaultSplitPointLabel = ViewModelHelpers.FormatSplitPointLabel(clamped);
        if (_suppressSync)
        {
            return;
        }
        AppSettings saved = _applyAndPersistSettings(s => s with { SplitPoint = clamped });
        if (saved.SplitPoint != value)
        {
            SyncFromSettings(saved);
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(DefaultSplitPoint)));
        }
    }

    partial void OnRightHandColorChanged(string value) =>
        ApplyHandColor(value, v => IsRightHandColorValid = v, (hex, argb) => { RightHandPreviewHex = hex; RightHandPreviewArgb = argb; }, v => RightHandColor = v, s => s.RightHandColor, (s, v) => s with { RightHandColor = v }, nameof(RightHandColor));

    partial void OnLeftHandColorChanged(string value) =>
        ApplyHandColor(value, v => IsLeftHandColorValid = v, (hex, argb) => { LeftHandPreviewHex = hex; LeftHandPreviewArgb = argb; }, v => LeftHandColor = v, s => s.LeftHandColor, (s, v) => s with { LeftHandColor = v }, nameof(LeftHandColor));

    private void ApplyHandColor(
        string value, Action<bool> setValid, Action<string, uint> setPreview,
        Action<string> setProp, Func<AppSettings, string> read, Func<AppSettings, string, AppSettings> mutate, string propName)
    {
        if (_suppressSync)
        {
            return;
        }
        if (HexColorParser.TryParse(value, out string normalizedHex, out uint argb))
        {
            setValid(true);
            setPreview(normalizedHex, argb);
            AppSettings saved = _applyAndPersistSettings(s => mutate(s, normalizedHex));
            string savedHex = read(saved);
            if (!string.Equals(value, savedHex, StringComparison.Ordinal))
            {
                _suppressSync = true;
                setProp(savedHex);
                _suppressSync = false;
                ViewModelHelpers.PostResync(() => OnPropertyChanged(propName));
            }
        }
        else
        {
            setValid(false);
        }
        UpdatePresetActiveStates();
    }

    private LanguageOption FindLanguageOption(string? languageTag)
    {
        if (string.IsNullOrWhiteSpace(languageTag))
        {
            return LanguageOptions[0];
        }
        for (int i = 0; i < LanguageOptions.Count; i++)
        {
            if (string.Equals(LanguageOptions[i].Tag, languageTag, StringComparison.OrdinalIgnoreCase))
            {
                return LanguageOptions[i];
            }
        }
        return LanguageOptions[0];
    }

    private void UpdatePresetActiveStates()
    {
        string? rightHex = HexColorParser.TryParse(RightHandColor, out string rNorm, out _) ? rNorm : null;
        string? leftHex = HexColorParser.TryParse(LeftHandColor, out string lNorm, out _) ? lNorm : null;
        for (int i = 0; i < RightHandPresetChips.Count; i++)
        {
            RightHandPresetChips[i].IsActive = rightHex is not null && string.Equals(RightHandPresetChips[i].HexColor, rightHex, StringComparison.OrdinalIgnoreCase);
            LeftHandPresetChips[i].IsActive = leftHex is not null && string.Equals(LeftHandPresetChips[i].HexColor, leftHex, StringComparison.OrdinalIgnoreCase);
        }
    }
}
