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
    public override string ToString() => Tag is null ? LocalizationService.GetString("Settings_SystemDefaultLanguage") : DisplayName;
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

    /// <summary>
    /// Formats a count using culture-aware plural forms, including Arabic's four count bands
    /// (<c>1</c>, <c>2</c>, <c>3–10</c>, and <c>0</c>/<c>11+</c>).
    /// </summary>
    /// <param name="count">The integer quantity to format.</param>
    /// <param name="oneKey">Resource key for singular (<c>count == 1</c>).</param>
    /// <param name="twoKey">Resource key for dual (<c>count == 2</c>).</param>
    /// <param name="fewKey">Resource key for Arabic few plural (<c>3..10</c>, <c>103..110</c>, etc.).</param>
    /// <param name="manyKey">Resource key for general/many plural (<c>0</c>, <c>11+</c>).</param>
    /// <param name="culture">Optional culture override; defaults to <see cref="CurrentUiCulture"/>.</param>
    /// <returns>The localized, grammatically inflected count string.</returns>
    public static string FormatCount(
        int count,
        string oneKey,
        string twoKey,
        string fewKey,
        string manyKey,
        CultureInfo? culture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oneKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(twoKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(fewKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(manyKey);

        CultureInfo uiCulture = culture ?? Instance.CurrentUiCulture;
        CultureInfo formatCulture = culture ?? Instance.CurrentCulture;
        int absCount = Math.Abs(count);
        string selectedKey;

        if (absCount == 1)
        {
            selectedKey = oneKey;
        }
        else if (absCount == 2)
        {
            selectedKey = twoKey;
        }
        else if (string.Equals(uiCulture.TwoLetterISOLanguageName, "ar", StringComparison.OrdinalIgnoreCase)
            && absCount % 100 is >= 3 and <= 10)
        {
            selectedKey = fewKey;
        }
        else
        {
            selectedKey = manyKey;
        }

        string template = GetStringForCulture(selectedKey, uiCulture);
        return string.Format(formatCulture, template, count);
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

    // --- v1.4.0 Localization Foundation Properties ---

    /// <summary>Gets the localized Practice Transport &amp; Controls section header in Shortcuts Help.</summary>
    public string HelpSectionPractice => Lookup("Help_SectionPractice");
    /// <summary>Gets the localized Navigation &amp; Dialogs section header in Shortcuts Help.</summary>
    public string HelpSectionNavigation => Lookup("Help_SectionNavigation");
    /// <summary>Gets the localized PC Keyboard Piano section header in Shortcuts Help.</summary>
    public string HelpSectionPcPiano => Lookup("Help_SectionPcPiano");
    /// <summary>Gets the localized physical keyboard layout note in Shortcuts Help.</summary>
    public string HelpPcPianoLayoutNote => Lookup("Help_PcPianoLayoutNote");
    /// <summary>Gets the localized Touch, Pen &amp; Mouse Gestures section header in Shortcuts Help.</summary>
    public string HelpSectionGestures => Lookup("Help_SectionGestures");
    /// <summary>Gets the localized Space keycap label.</summary>
    public string HelpKeySpace => Lookup("Help_KeySpace");
    /// <summary>Gets the localized Play/Pause shortcut description.</summary>
    public string HelpShortcutPlayPause => Lookup("Help_ShortcutPlayPause");
    /// <summary>Gets the localized Restart keycap label.</summary>
    public string HelpKeyRestart => Lookup("Help_KeyRestart");
    /// <summary>Gets the localized Restart shortcut description.</summary>
    public string HelpShortcutRestart => Lookup("Help_ShortcutRestart");
    /// <summary>Gets the localized Loop A/B keycap label.</summary>
    public string HelpKeyLoop => Lookup("Help_KeyLoop");
    /// <summary>Gets the localized Loop A/B shortcut description.</summary>
    public string HelpShortcutLoop => Lookup("Help_ShortcutLoop");
    /// <summary>Gets the localized clear loop shortcut description.</summary>
    public string HelpShortcutLoopClear => Lookup("Help_ShortcutLoopClear");
    /// <summary>Gets the localized Tempo +/- keycap label.</summary>
    public string HelpKeyTempo => Lookup("Help_KeyTempo");
    /// <summary>Gets the localized Tempo +/- shortcut description.</summary>
    public string HelpShortcutTempo => Lookup("Help_ShortcutTempo");
    /// <summary>Gets the localized Toggle Wait/Play Along keycap label.</summary>
    public string HelpKeyToggleWait => Lookup("Help_KeyToggleWait");
    /// <summary>Gets the localized Play Along / Wait Mode toggle shortcut description.</summary>
    public string HelpShortcutToggleWait => Lookup("Help_ShortcutToggleWait");
    /// <summary>Gets the localized Cycle Hand keycap label.</summary>
    public string HelpKeyCycleHand => Lookup("Help_KeyCycleHand");
    /// <summary>Gets the localized Cycle Hand shortcut description.</summary>
    public string HelpShortcutCycleHand => Lookup("Help_ShortcutCycleHand");
    /// <summary>Gets the localized Auto Fingering keycap label.</summary>
    public string HelpKeyAutoFingering => Lookup("Help_KeyAutoFingering");
    /// <summary>Gets the localized Show Fingerings shortcut description.</summary>
    public string HelpShortcutShowFingerings => Lookup("Help_ShortcutShowFingerings");
    /// <summary>Gets the localized Sheet Music zoom keycap label.</summary>
    public string HelpKeyZoom => Lookup("Help_KeyZoom");
    /// <summary>Gets the localized Sheet Music zoom shortcut description.</summary>
    public string HelpShortcutZoom => Lookup("Help_ShortcutZoom");
    /// <summary>Gets the localized workspace navigation keycap label.</summary>
    public string HelpKeyNavigate => Lookup("Help_KeyNavigate");
    /// <summary>Gets the localized workspace navigation shortcut description.</summary>
    public string HelpShortcutNavigate => Lookup("Help_ShortcutNavigate");
    /// <summary>Gets the localized Help keycap label.</summary>
    public string HelpKeyHelp => Lookup("Help_KeyHelp");
    /// <summary>Gets the localized Help shortcut description.</summary>
    public string HelpShortcutHelp => Lookup("Help_ShortcutHelp");
    /// <summary>Gets the localized Escape keycap label.</summary>
    public string HelpKeyEscape => Lookup("Help_KeyEscape");
    /// <summary>Gets the localized Escape shortcut description.</summary>
    public string HelpShortcutEscape => Lookup("Help_ShortcutEscape");
    /// <summary>Gets the localized modal scroll keycap label.</summary>
    public string HelpKeyModalScroll => Lookup("Help_KeyModalScroll");
    /// <summary>Gets the localized modal scroll shortcut description.</summary>
    public string HelpShortcutModalScroll => Lookup("Help_ShortcutModalScroll");
    /// <summary>Gets the localized calibration tap keycap label.</summary>
    public string HelpKeyCalibrationTap => Lookup("Help_KeyCalibrationTap");
    /// <summary>Gets the localized calibration tap shortcut description.</summary>
    public string HelpShortcutCalibrationTap => Lookup("Help_ShortcutCalibrationTap");
    /// <summary>Gets the PC Piano lower octave white keys label.</summary>
    public string HelpPcPianoLowerKeys => Lookup("Help_PcPianoLowerKeys");
    /// <summary>Gets the localized PC Piano lower octave description.</summary>
    public string HelpPcPianoLowerDesc => Lookup("Help_PcPianoLowerDesc");
    /// <summary>Gets the PC Piano upper octave white keys label.</summary>
    public string HelpPcPianoUpperKeys => Lookup("Help_PcPianoUpperKeys");
    /// <summary>Gets the localized PC Piano upper octave description.</summary>
    public string HelpPcPianoUpperDesc => Lookup("Help_PcPianoUpperDesc");
    /// <summary>Gets the localized PC Piano octave shift keycap label.</summary>
    public string HelpPcPianoOctaveKeys => Lookup("Help_PcPianoOctaveKeys");
    /// <summary>Gets the localized PC Piano octave shift description.</summary>
    public string HelpPcPianoOctaveDesc => Lookup("Help_PcPianoOctaveDesc");
    /// <summary>Gets the localized PC Piano sustain pedal keycap label.</summary>
    public string HelpPcPianoSustainKeys => Lookup("Help_PcPianoSustainKeys");
    /// <summary>Gets the localized PC Piano sustain pedal description.</summary>
    public string HelpPcPianoSustainDesc => Lookup("Help_PcPianoSustainDesc");
    /// <summary>Gets the localized timeline gesture instruction in Shortcuts Help.</summary>
    public string HelpGestureTimeline => Lookup("Help_GestureTimeline");
    /// <summary>Gets the localized sheet music gesture instruction in Shortcuts Help.</summary>
    public string HelpGestureSheetMusic => Lookup("Help_GestureSheetMusic");
    /// <summary>Gets the localized piano keyboard gesture instruction in Shortcuts Help.</summary>
    public string HelpGestureKeyboard => Lookup("Help_GestureKeyboard");

    /// <summary>Gets the localized Ready to Calibrate phase header.</summary>
    public string CalibrationReadyPhase => Lookup("Calibration_ReadyPhase");
    /// <summary>Gets the localized calibration beat summary format ({0} lead-in, {1} target).</summary>
    public string CalibrationIntroBeatSummaryFormat => Lookup("Calibration_IntroBeatSummaryFormat");
    /// <summary>Gets the localized calibration intro instructions format ({0} lead-in, {1} target).</summary>
    public string CalibrationIntroInstructionsFormat => Lookup("Calibration_IntroInstructionsFormat");
    /// <summary>Gets the localized active calibration instructions text.</summary>
    public string CalibrationActiveInstructions => Lookup("Calibration_ActiveInstructions");
    /// <summary>Gets the localized Start Calibration button label.</summary>
    public string CalibrationStartButton => Lookup("Calibration_StartButton");
    /// <summary>Gets the localized Restart calibration button label.</summary>
    public string CalibrationRestartButton => Lookup("Calibration_RestartButton");
    /// <summary>Gets the localized Try Again calibration button label.</summary>
    public string CalibrationTryAgainButton => Lookup("Calibration_TryAgainButton");
    /// <summary>Gets the localized lead-in phase header.</summary>
    public string CalibrationLeadInPhase => Lookup("Calibration_LeadInPhase");
    /// <summary>Gets the localized lead-in beat counter format ({0} current, {1} total).</summary>
    public string CalibrationLeadInBeatFormat => Lookup("Calibration_LeadInBeatFormat");
    /// <summary>Gets the localized tapping phase header.</summary>
    public string CalibrationListeningPhase => Lookup("Calibration_ListeningPhase");
    /// <summary>Gets the localized target beat counter format ({0} current, {1} total).</summary>
    public string CalibrationTargetBeatFormat => Lookup("Calibration_TargetBeatFormat");
    /// <summary>Gets the localized matched taps counter format ({0} matched, {1} total, {2} min).</summary>
    public string CalibrationMatchedTapsFormat => Lookup("Calibration_MatchedTapsFormat");
    /// <summary>Gets the localized Calibration Complete header.</summary>
    public string CalibrationCompletePhase => Lookup("Calibration_CompletePhase");
    /// <summary>Gets the localized Calibration Needs Another Try header.</summary>
    public string CalibrationFailedPhase => Lookup("Calibration_FailedPhase");
    /// <summary>Gets the localized measured latency offset format in milliseconds ({0} signed number).</summary>
    public string CalibrationOffsetMsFormat => Lookup("Calibration_OffsetMsFormat");
    /// <summary>Gets the localized calibration success summary with outlier count ({0} kept, {1} matched, {2} rejected).</summary>
    public string CalibrationSuccessWithOutliersFormat => Lookup("Calibration_SuccessWithOutliersFormat");
    /// <summary>Gets the localized calibration success summary for consistent taps ({0} kept).</summary>
    public string CalibrationSuccessConsistentFormat => Lookup("Calibration_SuccessConsistentFormat");
    /// <summary>Gets the localized calibration not-started error message.</summary>
    public string CalibrationErrorNotStarted => Lookup("Calibration_ErrorNotStarted");
    /// <summary>Gets the localized not-enough-taps error format ({0} recorded, {1} required).</summary>
    public string CalibrationErrorNotEnoughTapsFormat => Lookup("Calibration_ErrorNotEnoughTapsFormat");
    /// <summary>Gets the localized inconsistent-taps error format ({0} consistent, {1} required).</summary>
    public string CalibrationErrorInconsistentTapsFormat => Lookup("Calibration_ErrorInconsistentTapsFormat");
    /// <summary>Gets the localized fallback calibration failure message.</summary>
    public string CalibrationErrorGeneric => Lookup("Calibration_ErrorGeneric");

    /// <summary>Gets the localized Remove Song confirmation dialog title.</summary>
    public string DialogRemoveSongTitle => Lookup("Dialog_RemoveSong_Title");
    /// <summary>Gets the localized Remove Song confirmation dialog body format ({0} song title).</summary>
    public string DialogRemoveSongBodyFormat => Lookup("Dialog_RemoveSong_BodyFormat");
    /// <summary>Gets the localized Remove Song destructive primary button label.</summary>
    public string DialogRemoveSongPrimary => Lookup("Dialog_RemoveSong_Primary");
    /// <summary>Gets the localized Remove Song dialog Cancel button label.</summary>
    public string DialogRemoveSongCancel => Lookup("Dialog_RemoveSong_Cancel");
    /// <summary>Gets the localized Reset Defaults confirmation dialog title.</summary>
    public string DialogResetDefaultsTitle => Lookup("Dialog_ResetDefaults_Title");
    /// <summary>Gets the localized Reset Defaults confirmation dialog body.</summary>
    public string DialogResetDefaultsBody => Lookup("Dialog_ResetDefaults_Body");
    /// <summary>Gets the localized Reset Defaults destructive primary button label.</summary>
    public string DialogResetDefaultsPrimary => Lookup("Dialog_ResetDefaults_Primary");
    /// <summary>Gets the localized Reset Defaults dialog Cancel button label.</summary>
    public string DialogResetDefaultsCancel => Lookup("Dialog_ResetDefaults_Cancel");

    /// <summary>Gets the localized Waiting for chord canvas overlay and screen-reader message.</summary>
    public string CanvasWaitingForChord => Lookup("Canvas_WaitingForChord");
    /// <summary>Gets the localized Waiting for chord remaining notes format ({0} count).</summary>
    public string CanvasWaitingForChordRemainingFormat => Lookup("Canvas_WaitingForChordRemainingFormat");
    /// <summary>Gets the localized Sustain label for canvas indicators.</summary>
    public string CanvasSustain => Lookup("Canvas_Sustain");
    /// <summary>Gets the localized active Sustain (CC64) canvas indicator text.</summary>
    public string CanvasSustainActive => Lookup("Canvas_SustainActive");
    /// <summary>Gets the localized idle Sustain Off canvas indicator text.</summary>
    public string CanvasSustainOff => Lookup("Canvas_SustainOff");
    /// <summary>Gets the localized wrong-note canvas callout format ({0} pitch name).</summary>
    public string CanvasWrongNoteFormat => Lookup("Canvas_WrongNoteFormat");
    /// <summary>Gets the localized Count-In canvas label.</summary>
    public string CanvasCountIn => Lookup("Canvas_CountIn");
    /// <summary>Gets the localized Count-In canvas badge format ({0} beat, {1} total).</summary>
    public string CanvasCountInFormat => Lookup("Canvas_CountInFormat");
    /// <summary>Gets the localized Count-In screen-reader announcement format ({0} beat, {1} total).</summary>
    public string CanvasCountInAnnouncementFormat => Lookup("Canvas_CountInAnnouncementFormat");
    /// <summary>Gets the localized Falling Notes empty canvas prompt.</summary>
    public string CanvasNoSongFallingNotes => Lookup("Canvas_NoSongFallingNotes");
    /// <summary>Gets the localized Sheet Music empty canvas prompt.</summary>
    public string CanvasNoSongSheetMusic => Lookup("Canvas_NoSongSheetMusic");
    /// <summary>Gets the localized empty accuracy chart message.</summary>
    public string CanvasNoPracticeRuns => Lookup("Canvas_NoPracticeRuns");
    /// <summary>Gets the localized Falling Notes canvas UIA name.</summary>
    public string CanvasFallingNotesName => Lookup("Canvas_FallingNotesName");
    /// <summary>Gets the localized keyboard-only canvas UIA name.</summary>
    public string CanvasKeyboardOnlyName => Lookup("Canvas_KeyboardOnlyName");
    /// <summary>Gets the localized Sheet Music grand staff canvas UIA name.</summary>
    public string CanvasSheetMusicName => Lookup("Canvas_SheetMusicName");
    /// <summary>Gets the localized Song timeline canvas UIA name.</summary>
    public string CanvasTimelineName => Lookup("Canvas_TimelineName");
    /// <summary>Gets the localized Accuracy trend chart canvas UIA name.</summary>
    public string CanvasAccuracyChartName => Lookup("Canvas_AccuracyChartName");
    /// <summary>Gets the localized UIA format when no song is loaded ({0} canvas name).</summary>
    public string CanvasNoSongLoadedSuffix => Lookup("Canvas_NoSongLoadedSuffix");
    /// <summary>Gets the localized UIA format when no score is loaded ({0} canvas name).</summary>
    public string CanvasNoScoreLoadedSuffix => Lookup("Canvas_NoScoreLoadedSuffix");
    /// <summary>Gets the localized UIA format for keyboard-only mode with no song loaded ({0} canvas name).</summary>
    public string CanvasKeyboardOnlyNoSongSuffix => Lookup("Canvas_KeyboardOnlyNoSongSuffix");
    /// <summary>Gets the localized Falling Notes UIA live-state format ({0} prefix, {1} song, {2} mode, {3} hand, {4} bar, {5} tempo%).</summary>
    public string CanvasFallingNotesStateFormat => Lookup("Canvas_FallingNotesStateFormat");
    /// <summary>Gets the localized keyboard-only UIA suffix tag.</summary>
    public string CanvasKeyboardOnlyTag => Lookup("Canvas_KeyboardOnlyTag");
    /// <summary>Gets the localized Sheet Music UIA live-state format ({0} prefix, {1} song, {2} key, {3} num, {4} den, {5} bar, {6} total bars, {7} hand, {8} mode).</summary>
    public string CanvasSheetMusicStateFormat => Lookup("Canvas_SheetMusicStateFormat");
    /// <summary>Gets the localized Timeline UIA live-state format ({0} prefix, {1} cur time, {2} total time, {3} bar, {4} total bars, {5} tempo%).</summary>
    public string CanvasTimelineStateFormat => Lookup("Canvas_TimelineStateFormat");
    /// <summary>Gets the localized Timeline UIA loop suffix format ({0} start bar, {1} end bar).</summary>
    public string CanvasTimelineLoopSuffixFormat => Lookup("Canvas_TimelineLoopSuffixFormat");
    /// <summary>Gets the localized empty Accuracy Chart UIA name format ({0} prefix).</summary>
    public string CanvasAccuracyChartEmptyFormat => Lookup("Canvas_AccuracyChartEmptyFormat");
    /// <summary>Gets the localized Accuracy Chart UIA summary format ({0} prefix, {1} sessions, {2} latest%, {3} avg%, {4} best%).</summary>
    public string CanvasAccuracyChartSummaryFormat => Lookup("Canvas_AccuracyChartSummaryFormat");
    /// <summary>Gets the localized Accuracy Chart UIA latest run format ({0} song title).</summary>
    public string CanvasAccuracyChartLatestRunFormat => Lookup("Canvas_AccuracyChartLatestRunFormat");
    /// <summary>Gets the localized Falling Notes UIA help text.</summary>
    public string CanvasHelpFallingNotes => Lookup("Canvas_HelpFallingNotes");
    /// <summary>Gets the localized Falling Notes UIA help text when sustain pedal is active.</summary>
    public string CanvasHelpFallingNotesSustain => Lookup("Canvas_HelpFallingNotesSustain");
    /// <summary>Gets the localized Sheet Music UIA help text.</summary>
    public string CanvasHelpSheetMusic => Lookup("Canvas_HelpSheetMusic");
    /// <summary>Gets the localized Timeline UIA help text when a song is loaded.</summary>
    public string CanvasHelpTimeline => Lookup("Canvas_HelpTimeline");
    /// <summary>Gets the localized Timeline UIA help text when no song is loaded.</summary>
    public string CanvasHelpTimelineEmpty => Lookup("Canvas_HelpTimelineEmpty");
    /// <summary>Gets the localized Accuracy Chart UIA help text.</summary>
    public string CanvasHelpAccuracyChart => Lookup("Canvas_HelpAccuracyChart");
    /// <summary>Gets the localized Accuracy Chart UIA help text when no runs exist.</summary>
    public string CanvasHelpAccuracyChartEmpty => Lookup("Canvas_HelpAccuracyChartEmpty");
    /// <summary>Gets the localized major key-mode label for screen readers.</summary>
    public string CanvasKeyMajor => Lookup("Canvas_KeyMajor");
    /// <summary>Gets the localized minor key-mode label for screen readers.</summary>
    public string CanvasKeyMinor => Lookup("Canvas_KeyMinor");
    /// <summary>Gets the localized key signature sharps count format ({0} count).</summary>
    public string CanvasKeySharpsFormat => Lookup("Canvas_KeySharpsFormat");
    /// <summary>Gets the localized key signature flats count format ({0} count).</summary>
    public string CanvasKeyFlatsFormat => Lookup("Canvas_KeyFlatsFormat");
    /// <summary>Gets the localized Both hands screen-reader label.</summary>
    public string CanvasHandBoth => Lookup("Canvas_HandBoth");
    /// <summary>Gets the localized Right hand screen-reader label.</summary>
    public string CanvasHandRight => Lookup("Canvas_HandRight");
    /// <summary>Gets the localized Left hand screen-reader label.</summary>
    public string CanvasHandLeft => Lookup("Canvas_HandLeft");

    /// <summary>Gets the localized Progress Mistake Hotspots section header.</summary>
    public string ProgressHotspotsHeader => Lookup("Progress_Hotspots_Header");
    /// <summary>Gets the localized Progress Mistake Hotspots section subtitle.</summary>
    public string ProgressHotspotsSubtitle => Lookup("Progress_Hotspots_Subtitle");
    /// <summary>Gets the localized Progress hotspot bar mistake count format ({0} bar, {1} mistakes).</summary>
    public string ProgressHotspotsBarMistakeFormat => Lookup("Progress_Hotspots_BarMistakeFormat");
    /// <summary>Gets the localized Progress hotspot bar single-mistake format ({0} bar).</summary>
    public string ProgressHotspotsBarMistakeSingleFormat => Lookup("Progress_Hotspots_BarMistakeSingleFormat");
    /// <summary>Gets the localized Practice Bar button label on Progress mistake hotspots.</summary>
    public string ProgressHotspotsPracticeBar => Lookup("Progress_Hotspots_PracticeBar");
    /// <summary>Gets the localized Practice Bar tooltip format ({0} bar).</summary>
    public string ProgressHotspotsPracticeBarTooltipFormat => Lookup("Progress_Hotspots_PracticeBarTooltipFormat");
    /// <summary>Gets the localized empty mistake hotspots message.</summary>
    public string ProgressHotspotsEmpty => Lookup("Progress_Hotspots_Empty");
    /// <summary>Gets the localized All Modes filter option in Progress.</summary>
    public string ProgressFilterAllModes => Lookup("Progress_Filter_AllModes");
    /// <summary>Gets the localized Play Along filter option in Progress.</summary>
    public string ProgressFilterPlayAlong => Lookup("Progress_Filter_PlayAlong");
    /// <summary>Gets the localized Wait Mode filter option in Progress.</summary>
    public string ProgressFilterWaitMode => Lookup("Progress_Filter_WaitMode");
    /// <summary>Gets the localized Full Song scope filter option in Progress.</summary>
    public string ProgressFilterFullSong => Lookup("Progress_Filter_FullSong");
    /// <summary>Gets the localized All Sections scope filter option in Progress.</summary>
    public string ProgressFilterAllScopes => Lookup("Progress_Filter_AllScopes");
    /// <summary>Gets the localized Loops Only scope filter option in Progress.</summary>
    public string ProgressFilterLoopOnly => Lookup("Progress_Filter_LoopOnly");
    /// <summary>Gets the localized Progress mode filter UIA name.</summary>
    public string ProgressFilterModeAutomationName => Lookup("Progress_Filter_ModeAutomationName");
    /// <summary>Gets the localized Progress section scope filter UIA name.</summary>
    public string ProgressFilterScopeAutomationName => Lookup("Progress_Filter_ScopeAutomationName");

    /// <summary>Gets the localized audio backend fallback notice.</summary>
    public string AudioFallbackNotice => Lookup("Audio_FallbackNotice");
    /// <summary>Gets the localized audio standby notice when no output device is available.</summary>
    public string AudioStandbyNotice => Lookup("Audio_StandbyNotice");
    /// <summary>Gets the localized storage recovery banner message.</summary>
    public string StorageRecoveryNotice => Lookup("Storage_RecoveryNotice");
    /// <summary>Gets the localized settings save error notice.</summary>
    public string StorageSaveErrorNotice => Lookup("Storage_SaveErrorNotice");
    /// <summary>Gets the localized unexpected crash recovery banner format ({0} localized timestamp).</summary>
    public string CrashUnexpectedNotice => Lookup("Crash_UnexpectedNotice");
    /// <summary>Gets the localized Not connected sentinel label for MIDI device selectors.</summary>
    public string MidiNotConnectedOption => Lookup("Midi_NotConnectedOption");
    /// <summary>Gets the localized No MIDI piano connected status text.</summary>
    public string MidiNoInputStatus => Lookup("Midi_NoInputStatus");
    /// <summary>Gets the localized MIDI device scan failure format ({0} error message).</summary>
    public string MidiScanFailedFormat => Lookup("Midi_ScanFailedFormat");
    /// <summary>Gets the localized About version and MIDI backend caption format ({0} version, {1} backend).</summary>
    public string MidiBackendCaptionFormat => Lookup("Midi_BackendCaptionFormat");
    /// <summary>Gets the localized Practice empty-state Open Library button label.</summary>
    public string PracticeEmptyCta => Lookup("Practice_EmptyCta");
    /// <summary>Gets the localized Progress empty-state Start Practicing button label.</summary>
    public string ProgressEmptyCta => Lookup("Progress_EmptyCta");
    /// <summary>Gets the localized Built-in Piano Volume setting label.</summary>
    public string SettingsPianoVolume => Lookup("Settings_PianoVolume");
    /// <summary>Gets the localized Metronome Volume setting label.</summary>
    public string SettingsMetronomeVolume => Lookup("Settings_MetronomeVolume");
    /// <summary>Gets the localized Built-in Piano Volume description in Settings.</summary>
    public string SettingsPianoVolumeDesc => Lookup("Settings_PianoVolumeDesc");
    /// <summary>Gets the localized Metronome Volume description in Settings.</summary>
    public string SettingsMetronomeVolumeDesc => Lookup("Settings_MetronomeVolumeDesc");
    /// <summary>Gets the localized volume sliders description in Settings.</summary>
    public string SettingsVolumeDescription => Lookup("Settings_VolumeDescription");
    /// <summary>Gets the localized System Default display language option label.</summary>
    public string SettingsSystemDefaultLanguage => Lookup("Settings_SystemDefaultLanguage");
    /// <summary>Gets the localized link label to Windows Ease of Access text size settings.</summary>
    public string SettingsEaseOfAccessLink => Lookup("Settings_EaseOfAccessLink");
    /// <summary>Gets the localized common Cancel label.</summary>
    public string CommonCancel => Lookup("Common_Cancel");

    /// <summary>Gets the localized Blue hand color preset name.</summary>
    public string ColorBlue => Lookup("Color_Blue");
    /// <summary>Gets the localized Sky hand color preset name.</summary>
    public string ColorSky => Lookup("Color_Sky");
    /// <summary>Gets the localized Violet hand color preset name.</summary>
    public string ColorViolet => Lookup("Color_Violet");
    /// <summary>Gets the localized Rose hand color preset name.</summary>
    public string ColorRose => Lookup("Color_Rose");
    /// <summary>Gets the localized Green hand color preset name.</summary>
    public string ColorGreen => Lookup("Color_Green");
    /// <summary>Gets the localized Teal hand color preset name.</summary>
    public string ColorTeal => Lookup("Color_Teal");
    /// <summary>Gets the localized Orange hand color preset name.</summary>
    public string ColorOrange => Lookup("Color_Orange");
    /// <summary>Gets the localized Crimson hand color preset name.</summary>
    public string ColorCrimson => Lookup("Color_Crimson");

    /// <summary>Gets the localized drag-and-drop caption for Library imports.</summary>
    public string LibraryDragDropCaption => Lookup("Library_DragDropCaption");
    /// <summary>Gets the localized file picker commit button label for Library import.</summary>
    public string LibraryImportPickerCommit => Lookup("Library_ImportPickerCommit");
    /// <summary>Gets the localized banner text shown after importing one song.</summary>
    public string LibraryImportSuccessOne => Lookup("Library_ImportSuccessOne");
    /// <summary>Gets the localized banner format shown after importing multiple songs ({0} count).</summary>
    public string LibraryImportSuccessManyFormat => Lookup("Library_ImportSuccessManyFormat");
    /// <summary>Gets the localized error format when practice history fails to load ({0} details).</summary>
    public string ProgressHistoryLoadFailedFormat => Lookup("Progress_HistoryLoadFailedFormat");
    /// <summary>Gets the localized status notice format when practice history fails to update ({0} details).</summary>
    public string MainHistoryUpdateFailedFormat => Lookup("Main_HistoryUpdateFailedFormat");
    /// <summary>Gets the localized song file picker error format ({0} details).</summary>
    public string LibraryImportErrorPickerFormat => Lookup("Library_ImportErrorPickerFormat");
    /// <summary>Gets the localized dropped file import error format ({0} details).</summary>
    public string LibraryImportErrorDropFormat => Lookup("Library_ImportErrorDropFormat");
    /// <summary>Gets the localized generic import failure banner for MIDI or MusicXML files.</summary>
    public string LibraryImportErrorSelected => Lookup("Library_ImportErrorSelected");
    /// <summary>Gets the localized missing external song file error format ({0} filename).</summary>
    public string LibraryImportErrorFileNotFoundFormat => Lookup("Library_ImportErrorFileNotFoundFormat");
    /// <summary>Gets the localized song load error banner.</summary>
    public string LibraryLoadErrorSelected => Lookup("Library_LoadErrorSelected");
    /// <summary>Gets the localized unnamed MIDI track format ({0} 1-based track number).</summary>
    public string LibraryTrackDefaultNameFormat => Lookup("Library_TrackDefaultNameFormat");
    /// <summary>Gets the localized Library loading status message.</summary>
    public string LibraryLoadingStatus => Lookup("Library_LoadingStatus");
    /// <summary>Gets the localized Progress history loading status message.</summary>
    public string ProgressLoadingStatus => Lookup("Progress_LoadingStatus");
    /// <summary>Gets the localized CSV save picker file type label.</summary>
    public string ProgressExportCsvFileType => Lookup("Progress_ExportCsvFileType");
    /// <summary>Gets the localized single-run CSV export success format ({0} file name).</summary>
    public string ProgressExportCsvSuccessSingleFormat => Lookup("Progress_ExportCsvSuccessSingleFormat");
    /// <summary>Gets the localized multi-run CSV export success format ({0} run count, {1} file name).</summary>
    public string ProgressExportCsvSuccessFormat => Lookup("Progress_ExportCsvSuccessFormat");
    /// <summary>Gets the localized CSV export error format ({0} details).</summary>
    public string ProgressExportCsvErrorFormat => Lookup("Progress_ExportCsvErrorFormat");
    /// <summary>Gets the localized ZIP backup save picker file type label.</summary>
    public string SettingsBackupZipFileType => Lookup("Settings_BackupZipFileType");
    /// <summary>Gets the localized backup export success format ({0} file count, {1} file name).</summary>
    public string SettingsBackupSuccessFormat => Lookup("Settings_BackupSuccessFormat");
    /// <summary>Gets the localized backup export error format ({0} details).</summary>
    public string SettingsBackupErrorFormat => Lookup("Settings_BackupErrorFormat");
    /// <summary>Gets the localized backup restore error format ({0} details).</summary>
    public string SettingsRestoreErrorFormat => Lookup("Settings_RestoreErrorFormat");
    /// <summary>Gets the localized info notice when the diagnostic log folder does not exist yet.</summary>
    public string SettingsLogsNotCreated => Lookup("Settings_LogsNotCreated");
    /// <summary>Gets the localized log folder open error format ({0} details).</summary>
    public string SettingsLogsOpenErrorFormat => Lookup("Settings_LogsOpenErrorFormat");
    /// <summary>Gets the localized external link launch error format ({0} details).</summary>
    public string SettingsLinkOpenErrorFormat => Lookup("Settings_LinkOpenErrorFormat");

    /// <summary>Gets the localized tooltip for the MIDI input keyboard selector.</summary>
    public string TooltipSelectMidiInput => Lookup("Tooltip_SelectMidiInput");
    /// <summary>Gets the localized tooltip for the playback audio output selector.</summary>
    public string TooltipSelectAudioOutput => Lookup("Tooltip_SelectAudioOutput");
    /// <summary>Gets the localized tooltip for the PC Piano toggle button.</summary>
    public string TooltipPcPiano => Lookup("Tooltip_PcPiano");
    /// <summary>Gets the localized tooltip for the Library navigation item.</summary>
    public string TooltipNavLibrary => Lookup("Tooltip_NavLibrary");
    /// <summary>Gets the localized tooltip for the Practice navigation item.</summary>
    public string TooltipNavPractice => Lookup("Tooltip_NavPractice");
    /// <summary>Gets the localized tooltip for the Progress navigation item.</summary>
    public string TooltipNavProgress => Lookup("Tooltip_NavProgress");
    /// <summary>Gets the localized tooltip for the Shortcuts Help navigation item.</summary>
    public string TooltipNavHelp => Lookup("Tooltip_NavHelp");
    /// <summary>Gets the localized tooltip for the Settings navigation item.</summary>
    public string TooltipNavSettings => Lookup("Tooltip_NavSettings");
    /// <summary>Gets the localized tooltip for the Remove Song button.</summary>
    public string TooltipRemoveSong => Lookup("Tooltip_RemoveSong");
    /// <summary>Gets the localized tooltip for the inline Practice song button.</summary>
    public string TooltipPracticeSong => Lookup("Tooltip_PracticeSong");
    /// <summary>Gets the localized tooltip for the Practice mode selector.</summary>
    public string TooltipPracticeMode => Lookup("Tooltip_PracticeMode");
    /// <summary>Gets the localized tooltip for the active Practice hand selector.</summary>
    public string TooltipPracticeHand => Lookup("Tooltip_PracticeHand");
    /// <summary>Gets the localized tooltip for the visualization view mode selector.</summary>
    public string TooltipViewMode => Lookup("Tooltip_ViewMode");
    /// <summary>Gets the localized tooltip for the loop start bar input.</summary>
    public string TooltipLoopStartBar => Lookup("Tooltip_LoopStartBar");
    /// <summary>Gets the localized tooltip for the loop end bar input.</summary>
    public string TooltipLoopEndBar => Lookup("Tooltip_LoopEndBar");
    /// <summary>Gets the localized tooltip for the Speed Trainer starting tempo input.</summary>
    public string TooltipSpeedTrainerStart => Lookup("Tooltip_SpeedTrainerStart");
    /// <summary>Gets the localized tooltip for the Speed Trainer clean-pass accuracy goal input.</summary>
    public string TooltipSpeedTrainerGoal => Lookup("Tooltip_SpeedTrainerGoal");
    /// <summary>Gets the localized tooltip for the sheet music quantization grid selector.</summary>
    public string TooltipQuantizationGrid => Lookup("Tooltip_QuantizationGrid");
    /// <summary>Gets the localized tooltip for the Split View resize divider.</summary>
    public string TooltipSplitViewDivider => Lookup("Tooltip_SplitViewDivider");

    /// <summary>Gets the localized UIA name for the title-bar MIDI and keyboard status button.</summary>
    public string A11yInputStatusButton => Lookup("A11y_InputStatusButton");
    /// <summary>Gets the localized UIA name for MIDI input device selectors.</summary>
    public string A11yMidiInputDevice => Lookup("A11y_MidiInputDevice");
    /// <summary>Gets the localized UIA name for playback output mode selectors.</summary>
    public string A11yPlaybackOutputMode => Lookup("A11y_PlaybackOutputMode");
    /// <summary>Gets the localized UIA name for the MIDI output port selector.</summary>
    public string A11yMidiOutputPort => Lookup("A11y_MidiOutputPort");
    /// <summary>Gets the localized UIA name for the MIDI-Thru toggle switch.</summary>
    public string A11yMidiThruToggle => Lookup("A11y_MidiThruToggle");
    /// <summary>Gets the localized UIA name for the PC Piano toggle button.</summary>
    public string A11yPcPianoToggle => Lookup("A11y_PcPianoToggle");
    /// <summary>Gets the localized UIA name for the Song Library ListView.</summary>
    public string A11ySongLibraryList => Lookup("A11y_SongLibraryList");
    /// <summary>Gets the localized UIA name for the per-song pitch split slider.</summary>
    public string A11ySongPitchSplit => Lookup("A11y_SongPitchSplit");
    /// <summary>Gets the localized UIA name for per-track hand assignment dropdowns.</summary>
    public string A11yTrackHandAssignment => Lookup("A11y_TrackHandAssignment");
    /// <summary>Gets the localized UIA name for the metronome visual beat pulse indicator.</summary>
    public string A11yMetronomeBeatPulse => Lookup("A11y_MetronomeBeatPulse");
    /// <summary>Gets the localized UIA name for the Play/Pause transport button.</summary>
    public string A11yPlayPauseSong => Lookup("A11y_PlayPauseSong");
    /// <summary>Gets the localized UIA name for the Practice mode dropdown.</summary>
    public string A11yPracticeMode => Lookup("A11y_PracticeMode");
    /// <summary>Gets the localized UIA name for the Practice hand dropdown.</summary>
    public string A11yPracticeHand => Lookup("A11y_PracticeHand");
    /// <summary>Gets the localized UIA name for the visualization view mode dropdown.</summary>
    public string A11yViewMode => Lookup("A11y_ViewMode");
    /// <summary>Gets the localized UIA name for the -5% tempo button.</summary>
    public string A11yTempoDecrease => Lookup("A11y_TempoDecrease");
    /// <summary>Gets the localized UIA name for the tempo percentage slider.</summary>
    public string A11yTempoSlider => Lookup("A11y_TempoSlider");
    /// <summary>Gets the localized UIA name for the +5% tempo button.</summary>
    public string A11yTempoIncrease => Lookup("A11y_TempoIncrease");
    /// <summary>Gets the localized UIA name for the Practice options drawer toggle.</summary>
    public string A11yMoreOptionsToggle => Lookup("A11y_MoreOptionsToggle");
    /// <summary>Gets the localized UIA name for the loop start bar NumberBox.</summary>
    public string A11yLoopStartBar => Lookup("A11y_LoopStartBar");
    /// <summary>Gets the localized UIA name for the loop end bar NumberBox.</summary>
    public string A11yLoopEndBar => Lookup("A11y_LoopEndBar");
    /// <summary>Gets the localized UIA name for the Speed Trainer starting tempo NumberBox.</summary>
    public string A11ySpeedTrainerStart => Lookup("A11y_SpeedTrainerStart");
    /// <summary>Gets the localized UIA name for the Speed Trainer accuracy threshold NumberBox.</summary>
    public string A11ySpeedTrainerGoal => Lookup("A11y_SpeedTrainerGoal");
    /// <summary>Gets the localized UIA name for the sheet music quantization grid ComboBox.</summary>
    public string A11yQuantizationGrid => Lookup("A11y_QuantizationGrid");
    /// <summary>Gets the localized UIA name for the Practice falling note speed slider.</summary>
    public string A11yFallSpeedSlider => Lookup("A11y_FallSpeedSlider");
    /// <summary>Gets the localized UIA name for the keyboard-operable Split View divider.</summary>
    public string A11ySplitViewDivider => Lookup("A11y_SplitViewDivider");
    /// <summary>Gets the localized UIA name for the Progress song filter ComboBox.</summary>
    public string A11yProgressSongFilter => Lookup("A11y_ProgressSongFilter");
    /// <summary>Gets the localized UIA name for the latency offset NumberBox.</summary>
    public string A11yLatencyOffsetMs => Lookup("A11y_LatencyOffsetMs");
    /// <summary>Gets the localized UIA name for the Perfect timing window NumberBox.</summary>
    public string A11yPerfectWindowMs => Lookup("A11y_PerfectWindowMs");
    /// <summary>Gets the localized UIA name for the Good timing window NumberBox.</summary>
    public string A11yGoodWindowMs => Lookup("A11y_GoodWindowMs");
    /// <summary>Gets the localized UIA name for the OK timing window NumberBox.</summary>
    public string A11yOkWindowMs => Lookup("A11y_OkWindowMs");
    /// <summary>Gets the localized UIA name for the Play-mode start readiness ComboBox.</summary>
    public string A11yPlayModeStartReadiness => Lookup("A11y_PlayModeStartReadiness");
    /// <summary>Gets the localized UIA name for the Play-mode countdown seconds NumberBox.</summary>
    public string A11yPlayModeCountdownSeconds => Lookup("A11y_PlayModeCountdownSeconds");
    /// <summary>Gets the localized UIA name for the application theme ComboBox.</summary>
    public string A11yAppTheme => Lookup("A11y_AppTheme");
    /// <summary>Gets the localized UIA name for the interface text size ComboBox.</summary>
    public string A11yInterfaceTextSize => Lookup("A11y_InterfaceTextSize");
    /// <summary>Gets the localized UIA name for the display language ComboBox.</summary>
    public string A11yDisplayLanguage => Lookup("A11y_DisplayLanguage");
    /// <summary>Gets the localized UIA name for the default falling note speed slider.</summary>
    public string A11yDefaultFallSpeed => Lookup("A11y_DefaultFallSpeed");
    /// <summary>Gets the localized UIA name for the Show Note Names toggle switch.</summary>
    public string A11yShowNoteNamesToggle => Lookup("A11y_ShowNoteNamesToggle");
    /// <summary>Gets the localized UIA name for the default single-track split point slider.</summary>
    public string A11yDefaultSplitPoint => Lookup("A11y_DefaultSplitPoint");
    /// <summary>Gets the localized UIA name for the Right Hand hex color TextBox.</summary>
    public string A11yRightHandHexColor => Lookup("A11y_RightHandHexColor");
    /// <summary>Gets the localized UIA name for the Left Hand hex color TextBox.</summary>
    public string A11yLeftHandHexColor => Lookup("A11y_LeftHandHexColor");
    /// <summary>Gets the localized UIA name for the Built-in Piano volume slider.</summary>
    public string A11yPianoVolumeSlider => Lookup("A11y_PianoVolumeSlider");
    /// <summary>Gets the localized UIA name for the Metronome volume slider.</summary>
    public string A11yMetronomeVolumeSlider => Lookup("A11y_MetronomeVolumeSlider");
    /// <summary>Gets the localized UIA name for the Calibration tempo NumberBox.</summary>
    public string A11yCalibrationTempo => Lookup("A11y_CalibrationTempo");
    /// <summary>Gets the localized UIA name for the Calibration beat progress bar.</summary>
    public string A11yCalibrationBeatProgress => Lookup("A11y_CalibrationBeatProgress");
    /// <summary>Gets the localized UIA name for the Third-Party Notices Expander.</summary>
    public string A11yThirdPartyNotices => Lookup("A11y_ThirdPartyNotices");

    /// <summary>Gets the localized singular 1-note count label.</summary>
    public string CountNotesOne => Lookup("Count_Notes_One");
    /// <summary>Gets the localized dual 2-notes count label.</summary>
    public string CountNotesTwo => Lookup("Count_Notes_Two");
    /// <summary>Gets the localized few (3–10) notes count format ({0} count).</summary>
    public string CountNotesFew => Lookup("Count_Notes_Few");
    /// <summary>Gets the localized many (0, 11+) notes count format ({0} count).</summary>
    public string CountNotesMany => Lookup("Count_Notes_Many");
    /// <summary>Gets the localized singular 1-track count label.</summary>
    public string CountTracksOne => Lookup("Count_Tracks_One");
    /// <summary>Gets the localized dual 2-tracks count label.</summary>
    public string CountTracksTwo => Lookup("Count_Tracks_Two");
    /// <summary>Gets the localized few (3–10) tracks count format ({0} count).</summary>
    public string CountTracksFew => Lookup("Count_Tracks_Few");
    /// <summary>Gets the localized many (0, 11+) tracks count format ({0} count).</summary>
    public string CountTracksMany => Lookup("Count_Tracks_Many");
    /// <summary>Gets the localized singular 1-mistake count label.</summary>
    public string CountMistakesOne => Lookup("Count_Mistakes_One");
    /// <summary>Gets the localized dual 2-mistakes count label.</summary>
    public string CountMistakesTwo => Lookup("Count_Mistakes_Two");
    /// <summary>Gets the localized few (3–10) mistakes count format ({0} count).</summary>
    public string CountMistakesFew => Lookup("Count_Mistakes_Few");
    /// <summary>Gets the localized many (0, 11+) mistakes count format ({0} count).</summary>
    public string CountMistakesMany => Lookup("Count_Mistakes_Many");
    /// <summary>Gets the localized singular 1-song count label.</summary>
    public string CountSongsOne => Lookup("Count_Songs_One");
    /// <summary>Gets the localized dual 2-songs count label.</summary>
    public string CountSongsTwo => Lookup("Count_Songs_Two");
    /// <summary>Gets the localized few (3–10) songs count format ({0} count).</summary>
    public string CountSongsFew => Lookup("Count_Songs_Few");
    /// <summary>Gets the localized many (0, 11+) songs count format ({0} count).</summary>
    public string CountSongsMany => Lookup("Count_Songs_Many");
    /// <summary>Gets the localized singular 1-session count label.</summary>
    public string CountRunsOne => Lookup("Count_Runs_One");
    /// <summary>Gets the localized dual 2-sessions count label.</summary>
    public string CountRunsTwo => Lookup("Count_Runs_Two");
    /// <summary>Gets the localized few (3–10) sessions count format ({0} count).</summary>
    public string CountRunsFew => Lookup("Count_Runs_Few");
    /// <summary>Gets the localized many (0, 11+) sessions count format ({0} count).</summary>
    public string CountRunsMany => Lookup("Count_Runs_Many");
}
