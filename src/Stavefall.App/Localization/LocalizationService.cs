using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace Stavefall.App.Localization;

/// <summary>Represents a selectable UI display language option in Settings.</summary>
/// <param name="Tag">BCP-47 language tag (such as <c>"en-US"</c> or <c>"ar-SA"</c>), or <see langword="null"/> for OS default.</param>
/// <param name="DisplayName">Human-readable label shown in the language selector.</param>
public sealed record LanguageOption(string? Tag, string DisplayName)
{
    /// <inheritdoc />
    public override string ToString() => DisplayName;
}

/// <summary>
/// Coordinates active <see cref="CultureInfo"/>, <c>.resx</c> string lookup, runtime language switching,
/// and RTL <see cref="FlowDirection"/> across Stavefall views and view models.
/// </summary>
public sealed partial class LocalizationService : ObservableObject
{
    private readonly CultureInfo _systemDefaultCulture;
    private readonly CultureInfo _systemDefaultUiCulture;

    private LocalizationService()
    {
        _systemDefaultCulture = CultureInfo.CurrentCulture;
        _systemDefaultUiCulture = CultureInfo.CurrentUICulture;
        CurrentCulture = _systemDefaultCulture;
        CurrentUiCulture = _systemDefaultUiCulture;
    }

    /// <summary>Gets the shared application-wide <see cref="LocalizationService"/> instance.</summary>
    public static LocalizationService Instance { get; } = new();

    /// <summary>Gets the supported display language choices.</summary>
    public IReadOnlyList<LanguageOption> SupportedLanguages
    {
        get;
    } =
    [
        new LanguageOption(null, "System Default"),
        new LanguageOption("en-US", "English (en-US)"),
        new LanguageOption("zh-CN", "简体中文 (zh-CN)"),
        new LanguageOption("ja-JP", "日本語 (ja-JP)"),
        new LanguageOption("ko-KR", "한국어 (ko-KR)"),
        new LanguageOption("es-ES", "Español (es-ES)"),
        new LanguageOption("fr-FR", "Français (fr-FR)"),
        new LanguageOption("de-DE", "Deutsch (de-DE)"),
        new LanguageOption("ar-SA", "العربية (ar-SA)")
    ];

    /// <summary>Gets the active BCP-47 language tag, or <see langword="null"/> when following the OS language.</summary>
    public string? CurrentLanguageTag
    {
        get; private set;
    }

    /// <summary>Gets the active formatting <see cref="CultureInfo"/>.</summary>
    public CultureInfo CurrentCulture
    {
        get; private set;
    }

    /// <summary>Gets the active UI resource <see cref="CultureInfo"/>.</summary>
    public CultureInfo CurrentUiCulture
    {
        get; private set;
    }

    /// <summary>Gets a value indicating whether the active UI culture flows right-to-left.</summary>
    public bool IsRightToLeft => CurrentUiCulture.TextInfo.IsRightToLeft;

    /// <summary>Gets the WinUI <see cref="FlowDirection"/> corresponding to the active UI culture.</summary>
    public FlowDirection CurrentFlowDirection => IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    /// <summary>Raised after the active culture or language changes.</summary>
    public event Action? LanguageChanged;

    /// <summary>Gets a localized string by resource <paramref name="key"/>.</summary>
    public string this[string key] => GetString(key);

    /// <summary>Applies <paramref name="languageTag"/> to thread cultures and notifies all bindings.</summary>
    /// <param name="languageTag">BCP-47 language tag, or <see langword="null"/>/whitespace to follow the OS default.</param>
    public void ApplyLanguage(string? languageTag)
    {
        CultureInfo targetCulture = _systemDefaultCulture;
        CultureInfo targetUiCulture = _systemDefaultUiCulture;
        string? resolvedTag = null;

        if (!string.IsNullOrWhiteSpace(languageTag))
        {
            try
            {
                CultureInfo parsed = CultureInfo.GetCultureInfo(languageTag.Trim());
                if (!string.IsNullOrWhiteSpace(parsed.Name))
                {
                    targetCulture = parsed;
                    targetUiCulture = parsed;
                    resolvedTag = parsed.Name;
                }
            }
            catch (CultureNotFoundException)
            {
            }
        }

        bool changed = !string.Equals(CurrentLanguageTag, resolvedTag, StringComparison.OrdinalIgnoreCase)
            || !Equals(CurrentCulture, targetCulture)
            || !Equals(CurrentUiCulture, targetUiCulture);

        CurrentLanguageTag = resolvedTag;
        CurrentCulture = targetCulture;
        CurrentUiCulture = targetUiCulture;

        CultureInfo.DefaultThreadCurrentCulture = targetCulture;
        CultureInfo.DefaultThreadCurrentUICulture = targetUiCulture;
        CultureInfo.CurrentCulture = targetCulture;
        CultureInfo.CurrentUICulture = targetUiCulture;

        if (changed)
        {
            OnPropertyChanged(string.Empty);
            LanguageChanged?.Invoke();
        }
    }

    /// <summary>Gets a localized string for <paramref name="key"/> using the active UI culture.</summary>
    public static string GetString(string key) => Strings.Get(key, Instance.CurrentUiCulture);

    /// <summary>Gets a localized string for <paramref name="key"/> using an explicit <paramref name="culture"/>.</summary>
    public static string GetStringForCulture(string key, CultureInfo? culture) => Strings.Get(key, culture ?? Instance.CurrentUiCulture);

    /// <summary>Formats a localized resource string using <see cref="CurrentCulture"/>.</summary>
    public static string Format(string key, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string template = GetString(key);
        return string.Format(Instance.CurrentCulture, template, args);
    }

    private string Lookup(string key) => Strings.Get(key, CurrentUiCulture);

    /// <summary>Gets the localized main window title.</summary>
    public string AppTitle => Lookup("AppTitle");
    /// <summary>Gets the localized brand name.</summary>
    public string AppBrandName => Lookup("AppBrandName");
    /// <summary>Gets the localized Library navigation item label.</summary>
    public string NavLibrary => Lookup("NavLibrary");
    /// <summary>Gets the localized Practice navigation item label.</summary>
    public string NavPractice => Lookup("NavPractice");
    /// <summary>Gets the localized Progress navigation item label.</summary>
    public string NavProgress => Lookup("NavProgress");
    /// <summary>Gets the localized Shortcuts navigation item label.</summary>
    public string NavShortcuts => Lookup("NavShortcuts");
    /// <summary>Gets the localized Settings navigation item label.</summary>
    public string NavSettings => Lookup("NavSettings");
    /// <summary>Gets the localized input flyout header.</summary>
    public string InputFlyoutHeader => Lookup("InputFlyoutHeader");
    /// <summary>Gets the localized MIDI input keyboard label.</summary>
    public string MidiInputKeyboardLabel => Lookup("MidiInputKeyboardLabel");
    /// <summary>Gets the localized playback audio output label.</summary>
    public string PlaybackAudioOutputLabel => Lookup("PlaybackAudioOutputLabel");
    /// <summary>Gets the localized retry MIDI button label.</summary>
    public string RetryMidiConnection => Lookup("RetryMidiConnection");
    /// <summary>Gets the localized MIDI input busy banner title.</summary>
    public string MidiInputBusyTitle => Lookup("MidiInputBusyTitle");
    /// <summary>Gets the localized MIDI output notice banner title.</summary>
    public string MidiOutputNoticeTitle => Lookup("MidiOutputNoticeTitle");
    /// <summary>Gets the localized generic notice banner title.</summary>
    public string NoticeTitle => Lookup("NoticeTitle");

    /// <summary>Gets the localized Library page title.</summary>
    public string LibraryTitle => Lookup("Library_Title");
    /// <summary>Gets the localized Library Import button label.</summary>
    public string LibraryImportButton => Lookup("Library_ImportButton");
    /// <summary>Gets the localized Library Remove button label.</summary>
    public string LibraryRemoveButton => Lookup("Library_RemoveButton");
    /// <summary>Gets the localized Library empty state title.</summary>
    public string LibraryEmptyTitle => Lookup("Library_EmptyTitle");
    /// <summary>Gets the localized Library empty state subtitle.</summary>
    public string LibraryEmptySubtitle => Lookup("Library_EmptySubtitle");
    /// <summary>Gets the localized Library empty state import button label.</summary>
    public string LibraryEmptyImportButton => Lookup("Library_EmptyImportButton");
    /// <summary>Gets the localized Library Song Setup title.</summary>
    public string LibrarySongSetupTitle => Lookup("Library_SongSetupTitle");
    /// <summary>Gets the localized Library Song Setup hint.</summary>
    public string LibrarySongSetupHint => Lookup("Library_SongSetupHint");
    /// <summary>Gets the localized Library Start Practice button label.</summary>
    public string LibraryStartPracticeButton => Lookup("Library_StartPracticeButton");
    /// <summary>Gets the localized Library Best label.</summary>
    public string LibraryBestLabel => Lookup("Library_BestLabel");
    /// <summary>Gets the localized Library Single-Track Pitch Split title.</summary>
    public string LibraryPitchSplitTitle => Lookup("Library_PitchSplitTitle");
    /// <summary>Gets the localized Library Single-Track Pitch Split description.</summary>
    public string LibraryPitchSplitDesc => Lookup("Library_PitchSplitDesc");
    /// <summary>Gets the localized Library Hand Assignment title.</summary>
    public string LibraryHandAssignmentTitle => Lookup("Library_HandAssignmentTitle");
    /// <summary>Gets the localized Library Hand Assignment description.</summary>
    public string LibraryHandAssignmentDesc => Lookup("Library_HandAssignmentDesc");
    /// <summary>Gets the localized Library search box placeholder text.</summary>
    public string LibrarySearchPlaceholder => Lookup("Library_SearchPlaceholder");
    /// <summary>Gets the localized Library search box automation name.</summary>
    public string LibrarySearchAutomationName => Lookup("Library_SearchAutomationName");
    /// <summary>Gets the localized Library clear search button label.</summary>
    public string LibraryClearSearch => Lookup("Library_ClearSearch");
    /// <summary>Gets the localized Library sort selector automation name.</summary>
    public string LibrarySortAutomationName => Lookup("Library_SortAutomationName");
    /// <summary>Gets the localized Library empty search results title.</summary>
    public string LibrarySearchEmptyTitle => Lookup("Library_SearchEmptyTitle");
    /// <summary>Gets the localized Library empty search results subtitle.</summary>
    public string LibrarySearchEmptySubtitle => Lookup("Library_SearchEmptySubtitle");

    /// <summary>Gets the localized common On toggle label.</summary>
    public string CommonOn => Lookup("Common_On");
    /// <summary>Gets the localized common Off toggle label.</summary>
    public string CommonOff => Lookup("Common_Off");

    /// <summary>Gets the localized Practice Restart label.</summary>
    public string PracticeRestart => Lookup("Practice_Restart");
    /// <summary>Gets the localized Practice Stop label.</summary>
    public string PracticeStop => Lookup("Practice_Stop");
    /// <summary>Gets the localized Practice Options label.</summary>
    public string PracticeOptions => Lookup("Practice_Options");
    /// <summary>Gets the localized Practice Combo label.</summary>
    public string PracticeCombo => Lookup("Practice_Combo");
    /// <summary>Gets the localized Practice Accuracy label.</summary>
    public string PracticeAccuracy => Lookup("Practice_Accuracy");
    /// <summary>Gets the localized Practice Sustain label.</summary>
    public string PracticeSustain => Lookup("Practice_Sustain");
    /// <summary>Gets the localized Practice Loop label.</summary>
    public string PracticeLoop => Lookup("Practice_Loop");
    /// <summary>Gets the localized Practice Clear label.</summary>
    public string PracticeClear => Lookup("Practice_Clear");
    /// <summary>Gets the localized Practice Speed Trainer label.</summary>
    public string PracticeSpeedTrainer => Lookup("Practice_SpeedTrainer");
    /// <summary>Gets the localized Practice Count-In label.</summary>
    public string PracticeCountIn => Lookup("Practice_CountIn");
    /// <summary>Gets the localized Practice Metronome label.</summary>
    public string PracticeMetronome => Lookup("Practice_Metronome");
    /// <summary>Gets the localized Practice Auto-Play Other Hand label.</summary>
    public string PracticeAutoPlayOtherHand => Lookup("Practice_AutoPlayOtherHand");
    /// <summary>Gets the localized Practice Note Names label.</summary>
    public string PracticeNoteNames => Lookup("Practice_NoteNames");
    /// <summary>Gets the localized Practice Fall Speed label.</summary>
    public string PracticeFallSpeed => Lookup("Practice_FallSpeed");
    /// <summary>Gets the localized Practice loop range connector label.</summary>
    public string PracticeLoopTo => Lookup("Practice_LoopTo");
    /// <summary>Gets the localized Practice Speed Trainer Start % label.</summary>
    public string PracticeSpeedTrainerStart => Lookup("Practice_SpeedTrainerStart");
    /// <summary>Gets the localized Practice Speed Trainer Goal % label.</summary>
    public string PracticeSpeedTrainerGoal => Lookup("Practice_SpeedTrainerGoal");

    /// <summary>Gets the localized Progress title.</summary>
    public string ProgressTitle => Lookup("Progress_Title");
    /// <summary>Gets the localized Progress subtitle.</summary>
    public string ProgressSubtitle => Lookup("Progress_Subtitle");
    /// <summary>Gets the localized Progress Export CSV label.</summary>
    public string ProgressExportCsv => Lookup("Progress_ExportCsv");
    /// <summary>Gets the localized Progress Refresh label.</summary>
    public string ProgressRefresh => Lookup("Progress_Refresh");
    /// <summary>Gets the localized Progress Total Runs label.</summary>
    public string ProgressTotalRuns => Lookup("Progress_TotalRuns");
    /// <summary>Gets the localized Progress Best Accuracy label.</summary>
    public string ProgressBestAccuracy => Lookup("Progress_BestAccuracy");
    /// <summary>Gets the localized Progress Latest Run label.</summary>
    public string ProgressLatestRun => Lookup("Progress_LatestRun");
    /// <summary>Gets the localized Progress Average label.</summary>
    public string ProgressAverage => Lookup("Progress_Average");
    /// <summary>Gets the localized Progress Best Combo label.</summary>
    public string ProgressBestCombo => Lookup("Progress_BestCombo");
    /// <summary>Gets the localized Progress Accuracy Trend label.</summary>
    public string ProgressAccuracyTrend => Lookup("Progress_AccuracyTrend");
    /// <summary>Gets the localized Progress Run History label.</summary>
    public string ProgressRunHistory => Lookup("Progress_RunHistory");
    /// <summary>Gets the localized Progress Play Along mode label.</summary>
    public string ProgressModePlayAlong => Lookup("ProgressModePlayAlong");
    /// <summary>Gets the localized Progress Wait Mode label.</summary>
    public string ProgressModeWaitMode => Lookup("ProgressModeWaitMode");
    /// <summary>Gets the localized Progress Listen mode label.</summary>
    public string ProgressModeListen => Lookup("ProgressModeListen");
    /// <summary>Gets the localized Progress Full Song section scope label.</summary>
    public string ProgressScopeFullSong => Lookup("ProgressScopeFullSong");
    /// <summary>Gets the localized Progress All Songs filter item label.</summary>
    public string ProgressFilterAllSongs => Lookup("ProgressFilterAllSongs");
    /// <summary>Gets the localized Progress chart best-score format string.</summary>
    public string ProgressChartBestFormat => Lookup("ProgressChartBestFormat");

    /// <summary>Gets the localized Settings title.</summary>
    public string SettingsTitle => Lookup("Settings_Title");
    /// <summary>Gets the localized Settings subtitle.</summary>
    public string SettingsSubtitle => Lookup("Settings_Subtitle");
    /// <summary>Gets the localized Settings MIDI &amp; Audio section header.</summary>
    public string SettingsSectionMidiAudio => Lookup("Settings_SectionMidiAudio");
    /// <summary>Gets the localized Settings MIDI Input Device label.</summary>
    public string SettingsMidiInputDevice => Lookup("Settings_MidiInputDevice");
    /// <summary>Gets the localized Settings Playback Output Mode label.</summary>
    public string SettingsPlaybackOutputMode => Lookup("Settings_PlaybackOutputMode");
    /// <summary>Gets the localized Settings Playback Output Mode description.</summary>
    public string SettingsPlaybackOutputModeDesc => Lookup("Settings_PlaybackOutputModeDesc");
    /// <summary>Gets the localized Settings MIDI Output Port label.</summary>
    public string SettingsMidiOutputPort => Lookup("Settings_MidiOutputPort");
    /// <summary>Gets the localized Settings MIDI-Thru label.</summary>
    public string SettingsMidiThru => Lookup("Settings_MidiThru");
    /// <summary>Gets the localized Settings MIDI-Thru description.</summary>
    public string SettingsMidiThruDesc => Lookup("Settings_MidiThruDesc");
    /// <summary>Gets the localized Settings Device Discovery label.</summary>
    public string SettingsDeviceDiscovery => Lookup("Settings_DeviceDiscovery");
    /// <summary>Gets the localized Settings Device Discovery description.</summary>
    public string SettingsDeviceDiscoveryDesc => Lookup("Settings_DeviceDiscoveryDesc");
    /// <summary>Gets the localized Settings Refresh Devices button label.</summary>
    public string SettingsRefreshDevices => Lookup("Settings_RefreshDevices");
    /// <summary>Gets the localized Settings Retry Connection button label.</summary>
    public string SettingsRetryConnection => Lookup("Settings_RetryConnection");
    /// <summary>Gets the localized Settings Timing &amp; Grading section header.</summary>
    public string SettingsSectionTimingGrading => Lookup("Settings_SectionTimingGrading");
    /// <summary>Gets the localized Settings Latency Offset label.</summary>
    public string SettingsLatencyOffset => Lookup("Settings_LatencyOffset");
    /// <summary>Gets the localized Settings Latency Offset description.</summary>
    public string SettingsLatencyOffsetDesc => Lookup("Settings_LatencyOffsetDesc");
    /// <summary>Gets the localized Settings Calibrate button label.</summary>
    public string SettingsCalibrate => Lookup("Settings_Calibrate");
    /// <summary>Gets the localized Settings Reset button label.</summary>
    public string SettingsReset => Lookup("Settings_Reset");
    /// <summary>Gets the localized Settings Timing Windows label.</summary>
    public string SettingsTimingWindows => Lookup("Settings_TimingWindows");
    /// <summary>Gets the localized Settings Timing Windows description.</summary>
    public string SettingsTimingWindowsDesc => Lookup("Settings_TimingWindowsDesc");
    /// <summary>Gets the localized Settings Appearance section header.</summary>
    public string SettingsSectionAppearance => Lookup("Settings_SectionAppearance");
    /// <summary>Gets the localized Settings App Theme label.</summary>
    public string SettingsAppTheme => Lookup("Settings_AppTheme");
    /// <summary>Gets the localized Settings App Theme description.</summary>
    public string SettingsAppThemeDesc => Lookup("Settings_AppThemeDesc");
    /// <summary>Gets the localized Settings Interface Text Size label.</summary>
    public string SettingsInterfaceTextSize => Lookup("Settings_InterfaceTextSize");
    /// <summary>Gets the localized Settings Interface Text Size description.</summary>
    public string SettingsInterfaceTextSizeDesc => Lookup("Settings_InterfaceTextSizeDesc");
    /// <summary>Gets the localized Settings Display Language label.</summary>
    public string SettingsDisplayLanguage => Lookup("Settings_DisplayLanguage");
    /// <summary>Gets the localized Settings Display Language description.</summary>
    public string SettingsDisplayLanguageDesc => Lookup("Settings_DisplayLanguageDesc");
    /// <summary>Gets the localized Settings Default Fall Speed label.</summary>
    public string SettingsDefaultFallSpeed => Lookup("Settings_DefaultFallSpeed");
    /// <summary>Gets the localized Settings Note Names label.</summary>
    public string SettingsNoteNamesOnKeys => Lookup("Settings_NoteNamesOnKeys");
    /// <summary>Gets the localized Settings Default Split Point label.</summary>
    public string SettingsDefaultSplitPoint => Lookup("Settings_DefaultSplitPoint");
    /// <summary>Gets the localized Settings Hand Colors section header.</summary>
    public string SettingsSectionHandColors => Lookup("Settings_SectionHandColors");
    /// <summary>Gets the localized Settings Right Hand Color label.</summary>
    public string SettingsRightHandColor => Lookup("Settings_RightHandColor");
    /// <summary>Gets the localized Settings Left Hand Color label.</summary>
    public string SettingsLeftHandColor => Lookup("Settings_LeftHandColor");
    /// <summary>Gets the localized Settings Data &amp; About section header.</summary>
    public string SettingsSectionDataAbout => Lookup("Settings_SectionDataAbout");
    /// <summary>Gets the localized Settings Library Backup label.</summary>
    public string SettingsLibraryBackup => Lookup("Settings_LibraryBackup");
    /// <summary>Gets the localized Settings Library Backup description.</summary>
    public string SettingsLibraryBackupDesc => Lookup("Settings_LibraryBackupDesc");
    /// <summary>Gets the localized Settings Export Backup button label.</summary>
    public string SettingsExportBackup => Lookup("Settings_ExportBackup");
    /// <summary>Gets the localized Settings Restore Backup button label.</summary>
    public string SettingsRestoreBackup => Lookup("Settings_RestoreBackup");
    /// <summary>Gets the localized Settings Open Logs button label.</summary>
    public string SettingsOpenLogs => Lookup("Settings_OpenLogs");
    /// <summary>Gets the localized Settings Reset Defaults button label.</summary>
    public string SettingsResetDefaults => Lookup("Settings_ResetDefaults");
    /// <summary>Gets the localized Settings About Stavefall label.</summary>
    public string SettingsAboutStavefall => Lookup("Settings_AboutStavefall");
    /// <summary>Gets the localized Settings Privacy Policy link label.</summary>
    public string SettingsPrivacyPolicy => Lookup("Settings_PrivacyPolicy");
    /// <summary>Gets the localized Settings Help &amp; Support link label.</summary>
    public string SettingsHelpSupport => Lookup("Settings_HelpSupport");
    /// <summary>Gets the localized Settings GitHub Repository link label.</summary>
    public string SettingsGitHubRepo => Lookup("Settings_GitHubRepo");
    /// <summary>Gets the localized Settings Third-Party Notices header.</summary>
    public string SettingsThirdPartyNotices => Lookup("Settings_ThirdPartyNotices");
    /// <summary>Gets the localized Settings Perfect timing window label.</summary>
    public string SettingsTimingPerfectMs => Lookup("Settings_TimingPerfectMs");
    /// <summary>Gets the localized Settings Good timing window label.</summary>
    public string SettingsTimingGoodMs => Lookup("Settings_TimingGoodMs");
    /// <summary>Gets the localized Settings OK timing window label.</summary>
    public string SettingsTimingOkMs => Lookup("Settings_TimingOkMs");
    /// <summary>Gets the localized Settings Play-mode start readiness label.</summary>
    public string SettingsPlayModeStartReadiness => Lookup("Settings_PlayModeStartReadiness");
    /// <summary>Gets the localized Settings Play-mode start readiness description.</summary>
    public string SettingsPlayModeStartReadinessDesc => Lookup("Settings_PlayModeStartReadinessDesc");
    /// <summary>Gets the localized Settings Play-mode countdown seconds label.</summary>
    public string SettingsPlayModeCountdownSeconds => Lookup("Settings_PlayModeCountdownSeconds");
    /// <summary>Gets the localized Settings Default Fall Speed description.</summary>
    public string SettingsDefaultFallSpeedDesc => Lookup("Settings_DefaultFallSpeedDesc");
    /// <summary>Gets the localized Settings Note Names description.</summary>
    public string SettingsNoteNamesOnKeysDesc => Lookup("Settings_NoteNamesOnKeysDesc");
    /// <summary>Gets the localized Settings Default Split Point description.</summary>
    public string SettingsDefaultSplitPointDesc => Lookup("Settings_DefaultSplitPointDesc");
    /// <summary>Gets the localized Settings Right Hand Color description.</summary>
    public string SettingsRightHandColorDesc => Lookup("Settings_RightHandColorDesc");
    /// <summary>Gets the localized Settings Right Hand Color validation error.</summary>
    public string SettingsRightHandColorError => Lookup("Settings_RightHandColorError");
    /// <summary>Gets the localized Settings Left Hand Color description.</summary>
    public string SettingsLeftHandColorDesc => Lookup("Settings_LeftHandColorDesc");
    /// <summary>Gets the localized Settings Left Hand Color validation error.</summary>
    public string SettingsLeftHandColorError => Lookup("Settings_LeftHandColorError");
    /// <summary>Gets the localized Settings Windows Contrast Theme notice title.</summary>
    public string SettingsContrastThemeTitle => Lookup("Settings_ContrastThemeTitle");
    /// <summary>Gets the localized Settings Windows Contrast Theme notice message.</summary>
    public string SettingsContrastThemeMessage => Lookup("Settings_ContrastThemeMessage");

    /// <summary>Gets the localized Post-Run Summary header.</summary>
    public string SummaryRunComplete => Lookup("Summary_RunComplete");
    /// <summary>Gets the localized Post-Run Summary Overall Accuracy label.</summary>
    public string SummaryOverallAccuracy => Lookup("Summary_OverallAccuracy");
    /// <summary>Gets the localized Post-Run Summary Max Combo label.</summary>
    public string SummaryMaxCombo => Lookup("Summary_MaxCombo");
    /// <summary>Gets the localized Post-Run Summary Perfect label.</summary>
    public string SummaryPerfect => Lookup("Summary_Perfect");
    /// <summary>Gets the localized Post-Run Summary Good label.</summary>
    public string SummaryGood => Lookup("Summary_Good");
    /// <summary>Gets the localized Post-Run Summary OK label.</summary>
    public string SummaryOk => Lookup("Summary_Ok");
    /// <summary>Gets the localized Post-Run Summary Missed label.</summary>
    public string SummaryMissed => Lookup("Summary_Missed");
    /// <summary>Gets the localized Post-Run Summary Wrong label.</summary>
    public string SummaryWrong => Lookup("Summary_Wrong");
    /// <summary>Gets the localized Post-Run Summary Bars to Practice Next label.</summary>
    public string SummaryBarsToPracticeNext => Lookup("Summary_BarsToPracticeNext");
    /// <summary>Gets the localized Post-Run Summary Loop this bar label.</summary>
    public string SummaryLoopWorstBar => Lookup("Summary_LoopWorstBar");
    /// <summary>Gets the localized Post-Run Summary Practice Again button label.</summary>
    public string SummaryPracticeAgain => Lookup("Summary_PracticeAgain");
    /// <summary>Gets the localized Post-Run Summary View Progress button label.</summary>
    public string SummaryViewProgress => Lookup("Summary_ViewProgress");
    /// <summary>Gets the localized Post-Run Summary Back to Library button label.</summary>
    public string SummaryBackToLibrary => Lookup("Summary_BackToLibrary");
    /// <summary>Gets the localized Post-Run Summary Close button label.</summary>
    public string SummaryClose => Lookup("Summary_Close");

    /// <summary>Gets the localized Calibration dialog title.</summary>
    public string CalTitle => Lookup("Cal_Title");
    /// <summary>Gets the localized Calibration dialog subtitle.</summary>
    public string CalSubtitle => Lookup("Cal_Subtitle");
    /// <summary>Gets the localized Calibration Tempo label.</summary>
    public string CalTempo => Lookup("Cal_Tempo");
    /// <summary>Gets the localized Calibration Tempo description.</summary>
    public string CalTempoDesc => Lookup("Cal_TempoDesc");
    /// <summary>Gets the localized Calibration Tap Here button label.</summary>
    public string CalTapHere => Lookup("Cal_TapHere");
    /// <summary>Gets the localized Calibration Measured Offset label.</summary>
    public string CalMeasuredOffset => Lookup("Cal_MeasuredOffset");
    /// <summary>Gets the localized Calibration Save &amp; Apply button label.</summary>
    public string CalSaveApply => Lookup("Cal_SaveApply");
    /// <summary>Gets the localized Calibration Cancel button label.</summary>
    public string CalCancel => Lookup("Cal_Cancel");

    /// <summary>Gets the localized Shortcuts Help overlay title.</summary>
    public string HelpTitle => Lookup("Help_Title");
    /// <summary>Gets the localized Shortcuts Help overlay subtitle.</summary>
    public string HelpSubtitle => Lookup("Help_Subtitle");
    /// <summary>Gets the localized Shortcuts Help overlay Close button label.</summary>
    public string HelpClose => Lookup("Help_Close");
    /// <summary>Gets the localized Shortcuts Help description for the Auto Fingering shortcut.</summary>
    public string HelpShortcutAutoFingering => Lookup("Help_ShortcutAutoFingering");

    /// <summary>Gets the localized Auto Fingering dialog title.</summary>
    public string AutoFingeringTitle => Lookup("AutoFingering_Title");
    /// <summary>Gets the localized Auto Fingering dialog subtitle.</summary>
    public string AutoFingeringSubtitle => Lookup("AutoFingering_Subtitle");
    /// <summary>Gets the localized Auto Fingering Generate button label.</summary>
    public string AutoFingeringGenerateButton => Lookup("AutoFingering_GenerateButton");
    /// <summary>Gets the localized Auto Fingering Cancel button label.</summary>
    public string AutoFingeringCancelButton => Lookup("AutoFingering_CancelButton");
    /// <summary>Gets the localized Auto Fingering Hand Size label.</summary>
    public string AutoFingeringHandSizeLabel => Lookup("AutoFingering_HandSizeLabel");
    /// <summary>Gets the localized Auto Fingering Hand Size automation name.</summary>
    public string AutoFingeringHandSizeAutomationName => Lookup("AutoFingering_HandSizeAutomationName");
    /// <summary>Gets the localized Auto Fingering Hands to Finger label.</summary>
    public string AutoFingeringHandsLabel => Lookup("AutoFingering_HandsLabel");
    /// <summary>Gets the localized Auto Fingering Hands to Finger automation name.</summary>
    public string AutoFingeringHandsAutomationName => Lookup("AutoFingering_HandsAutomationName");
    /// <summary>Gets the localized Auto Fingering Both Hands option.</summary>
    public string AutoFingeringHandsBoth => Lookup("AutoFingering_HandsBoth");
    /// <summary>Gets the localized Auto Fingering Right Hand Only option.</summary>
    public string AutoFingeringHandsRightOnly => Lookup("AutoFingering_HandsRightOnly");
    /// <summary>Gets the localized Auto Fingering Left Hand Only option.</summary>
    public string AutoFingeringHandsLeftOnly => Lookup("AutoFingering_HandsLeftOnly");
    /// <summary>Gets the localized Auto Fingering Existing Fingerings label.</summary>
    public string AutoFingeringExistingLabel => Lookup("AutoFingering_ExistingLabel");
    /// <summary>Gets the localized Auto Fingering Existing Fingerings automation name.</summary>
    public string AutoFingeringExistingAutomationName => Lookup("AutoFingering_ExistingAutomationName");
    /// <summary>Gets the localized Auto Fingering Keep Existing as Anchors option.</summary>
    public string AutoFingeringExistingKeepAnchors => Lookup("AutoFingering_ExistingKeepAnchors");
    /// <summary>Gets the localized Auto Fingering Replace All option.</summary>
    public string AutoFingeringExistingReplaceAll => Lookup("AutoFingering_ExistingReplaceAll");
    /// <summary>Gets the localized Auto Fingering Advanced Options expander header.</summary>
    public string AutoFingeringAdvancedHeader => Lookup("AutoFingering_AdvancedHeader");
    /// <summary>Gets the localized Auto Fingering Search Depth label.</summary>
    public string AutoFingeringDepthLabel => Lookup("AutoFingering_DepthLabel");
    /// <summary>Gets the localized Auto Fingering Search Depth description.</summary>
    public string AutoFingeringDepthDesc => Lookup("AutoFingering_DepthDesc");
    /// <summary>Gets the localized Auto Fingering Search Depth automation name.</summary>
    public string AutoFingeringDepthAutomationName => Lookup("AutoFingering_DepthAutomationName");
    /// <summary>Gets the localized Auto Fingering Measure Range label.</summary>
    public string AutoFingeringRangeLabel => Lookup("AutoFingering_RangeLabel");
    /// <summary>Gets the localized Auto Fingering Measure Range automation name.</summary>
    public string AutoFingeringRangeAutomationName => Lookup("AutoFingering_RangeAutomationName");
    /// <summary>Gets the localized Auto Fingering Whole Song option.</summary>
    public string AutoFingeringRangeWholeSong => Lookup("AutoFingering_RangeWholeSong");
    /// <summary>Gets the localized Auto Fingering Bar Range option.</summary>
    public string AutoFingeringRangeBarRange => Lookup("AutoFingering_RangeBarRange");
    /// <summary>Gets the localized Auto Fingering From Bar label.</summary>
    public string AutoFingeringRangeFrom => Lookup("AutoFingering_RangeFrom");
    /// <summary>Gets the localized Auto Fingering To Bar label.</summary>
    public string AutoFingeringRangeTo => Lookup("AutoFingering_RangeTo");
    /// <summary>Gets the localized Auto Fingering preparing status text.</summary>
    public string AutoFingeringProgressPreparing => Lookup("AutoFingering_ProgressPreparing");

    /// <summary>Gets the localized Practice Auto Fingering button label.</summary>
    public string PracticeAutoFingering => Lookup("Practice_AutoFingering");
    /// <summary>Gets the localized Practice Auto Fingering automation name.</summary>
    public string PracticeAutoFingeringAutomationName => Lookup("Practice_AutoFingeringAutomationName");
    /// <summary>Gets the localized Practice Auto Fingering tooltip.</summary>
    public string PracticeAutoFingeringToolTip => Lookup("Practice_AutoFingeringToolTip");
    /// <summary>Gets the localized Practice Configure Auto Fingering menu item.</summary>
    public string PracticeAutoFingeringConfigure => Lookup("Practice_AutoFingeringConfigure");
    /// <summary>Gets the localized Practice Show Fingerings menu label.</summary>
    public string PracticeShowFingerings => Lookup("Practice_ShowFingerings");
    /// <summary>Gets the localized Practice Show Fingerings short checkbox label.</summary>
    public string PracticeShowFingeringsShort => Lookup("Practice_ShowFingeringsShort");
    /// <summary>Gets the localized Practice Show Fingerings automation name.</summary>
    public string PracticeShowFingeringsAutomationName => Lookup("Practice_ShowFingeringsAutomationName");
    /// <summary>Gets the localized Practice Clear Fingerings menu item.</summary>
    public string PracticeClearFingerings => Lookup("Practice_ClearFingerings");
    /// <summary>Gets the localized Practice Restore Original MusicXML Fingerings menu item.</summary>
    public string PracticeRestoreMusicXmlFingerings => Lookup("Practice_RestoreMusicXmlFingerings");
    /// <summary>Gets the localized Undo button label.</summary>
    public string PracticeUndo => Lookup("Practice_Undo");
    /// <summary>Gets the localized Auto Fingering TeachingTip title.</summary>
    public string PracticeFingeringTipTitle => Lookup("Practice_FingeringTipTitle");
    /// <summary>Gets the localized Auto Fingering TeachingTip subtitle.</summary>
    public string PracticeFingeringTipSubtitle => Lookup("Practice_FingeringTipSubtitle");
    /// <summary>Gets the localized Auto Fingering TeachingTip action button label.</summary>
    public string PracticeFingeringTipAction => Lookup("Practice_FingeringTipAction");

    /// <summary>Gets the localized Library Fingerings inspector heading.</summary>
    public string LibraryFingeringsTitle => Lookup("Library_FingeringsTitle");
    /// <summary>Gets the localized Library Generate Fingerings button label.</summary>
    public string LibraryFingeringsGenerateButton => Lookup("Library_FingeringsGenerateButton");
    /// <summary>Gets the localized Library Generate Fingerings automation name.</summary>
    public string LibraryFingeringsGenerateAutomationName => Lookup("Library_FingeringsGenerateAutomationName");
    /// <summary>Gets the localized Library Clear Fingerings button label.</summary>
    public string LibraryFingeringsClearButton => Lookup("Library_FingeringsClearButton");
    /// <summary>Gets the localized Library Clear Fingerings automation name.</summary>
    public string LibraryFingeringsClearAutomationName => Lookup("Library_FingeringsClearAutomationName");

    /// <summary>Gets the localized Settings Auto Fingering section header.</summary>
    public string SettingsSectionAutoFingering => Lookup("Settings_SectionAutoFingering");
    /// <summary>Gets the localized Settings Show Fingerings label.</summary>
    public string SettingsShowFingerings => Lookup("Settings_ShowFingerings");
    /// <summary>Gets the localized Settings Show Fingerings description.</summary>
    public string SettingsShowFingeringsDesc => Lookup("Settings_ShowFingeringsDesc");
    /// <summary>Gets the localized Settings Show Fingerings automation name.</summary>
    public string SettingsShowFingeringsAutomationName => Lookup("Settings_ShowFingeringsAutomationName");
    /// <summary>Gets the localized Settings Default Hand Size label.</summary>
    public string SettingsDefaultHandSize => Lookup("Settings_DefaultHandSize");
    /// <summary>Gets the localized Settings Default Hand Size description.</summary>
    public string SettingsDefaultHandSizeDesc => Lookup("Settings_DefaultHandSizeDesc");
    /// <summary>Gets the localized Settings Default Hand Size automation name.</summary>
    public string SettingsDefaultHandSizeAutomationName => Lookup("Settings_DefaultHandSizeAutomationName");
    /// <summary>Gets the localized Settings Default Search Depth label.</summary>
    public string SettingsDefaultFingeringDepth => Lookup("Settings_DefaultFingeringDepth");
    /// <summary>Gets the localized Settings Default Search Depth description.</summary>
    public string SettingsDefaultFingeringDepthDesc => Lookup("Settings_DefaultFingeringDepthDesc");
    /// <summary>Gets the localized Settings Default Search Depth automation name.</summary>
    public string SettingsDefaultFingeringDepthAutomationName => Lookup("Settings_DefaultFingeringDepthAutomationName");
    /// <summary>Gets the localized Settings Default Hands to Finger label.</summary>
    public string SettingsDefaultHandScope => Lookup("Settings_DefaultHandScope");
    /// <summary>Gets the localized Settings Default Hands to Finger description.</summary>
    public string SettingsDefaultHandScopeDesc => Lookup("Settings_DefaultHandScopeDesc");
    /// <summary>Gets the localized Settings Default Hands to Finger automation name.</summary>
    public string SettingsDefaultHandScopeAutomationName => Lookup("Settings_DefaultHandScopeAutomationName");
}
