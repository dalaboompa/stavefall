using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Stavefall.App.Converters;
using Stavefall.App.Localization;
using Stavefall.App.Views;
using Xunit;

namespace Stavefall.Core.Tests;

/// <summary>
/// Verifies Stavefall v1.4.0 WinUI 3 XAML, Fluent 2, High Contrast, UIA accessibility,
/// localization, virtualization, picker migration, and <c>WinUIAnalyzer</c> zero-warning contracts.
/// </summary>
[Collection("WinMmSerialHardware")]
public sealed partial class XamlA11yV14ContractTests
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly HashSet<string> InteractiveAndUiaTypes = new(StringComparer.Ordinal)
    {
        "Button", "ToggleButton", "SplitButton", "HyperlinkButton", "TextBox", "NumberBox", "ComboBox",
        "CheckBox", "RadioButton", "ToggleSwitch", "Slider", "ListView", "NavigationView", "NavigationViewItem",
        "Expander", "MenuFlyoutItem", "ToggleMenuFlyoutItem", "ContentDialog",
        "FallingNotesControl", "SheetMusicControl", "TopTimelineControl", "AccuracyChartControl",
        "InfoBar", "RadioButtons", "TeachingTip", "ProgressBar"
    };

    private static string GetAppRoot() => Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App");

    private static string[] GetAllAppXamlFiles()
    {
        string appRoot = GetAppRoot();
        return Directory.GetFiles(appRoot, "*.xaml", SearchOption.AllDirectories)
            .Where(static p =>
                !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    [Fact]
    public void AllAppXamlFiles_AreWellFormedXml_HaveZeroHardcodedEnglishUiaNamesOrTooltips_AndLocalizeShortcutsHelp()
    {
        string[] xamlFiles = GetAllAppXamlFiles();
        Assert.Equal(13, xamlFiles.Length);

        var violations = new List<string>();
        foreach (string path in xamlFiles)
        {
            XDocument doc = XDocument.Load(path);
            string file = Path.GetFileName(path);

            foreach (XElement el in doc.Descendants())
            {
                if (el.Attribute("AutomationProperties.Name") is { } nameAttr
                    && !nameAttr.Value.StartsWith('{'))
                {
                    violations.Add($"{file}: hardcoded AutomationProperties.Name='{nameAttr.Value}' on <{el.Name.LocalName}>");
                }

                if (el.Attribute("ToolTipService.ToolTip") is { } ttAttr
                    && !ttAttr.Value.StartsWith('{'))
                {
                    violations.Add($"{file}: hardcoded ToolTipService.ToolTip='{ttAttr.Value}' on <{el.Name.LocalName}>");
                }

                if (el.Attribute("Style") is { } styleAttr
                    && styleAttr.Value.Contains("ThemeResource", StringComparison.Ordinal))
                {
                    violations.Add($"{file}: Style uses ThemeResource ('{styleAttr.Value}') on <{el.Name.LocalName}>");
                }
            }
        }

        Assert.True(violations.Count == 0, "XAML localization/style violations:\n" + string.Join("\n", violations));

        // ShortcutsHelpOverlay must localize every TextBlock and isolate keycap borders LTR.
        string helpPath = Path.Combine(GetAppRoot(), "Views", "ShortcutsHelpOverlay.xaml");
        XDocument helpDoc = XDocument.Load(helpPath);
        foreach (XElement tb in helpDoc.Descendants(XamlNs + "TextBlock"))
        {
            string? text = tb.Attribute("Text")?.Value;
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.StartsWith("{x:Bind loc:LocalizationService.Instance.", text, StringComparison.Ordinal);
        }

        XElement[] keycaps = helpDoc.Descendants(XamlNs + "Border")
            .Where(static b => string.Equals(b.Attribute("Style")?.Value, "{StaticResource FluentKeycapBorderStyle}", StringComparison.Ordinal))
            .ToArray();
        Assert.True(keycaps.Length >= 17, $"Expected >= 17 keycap badges in ShortcutsHelpOverlay, found {keycaps.Length}.");
        Assert.All(keycaps, static b => Assert.Equal("LeftToRight", b.Attribute("FlowDirection")?.Value));
    }

    [Fact]
    public void AllInteractiveControlsAndInfoBars_HaveUniqueExplicitAutomationIds()
    {
        var missing = new List<string>();
        var duplicates = new List<string>();
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (string path in GetAllAppXamlFiles())
        {
            XDocument doc = XDocument.Load(path);
            string file = Path.GetFileName(path);

            foreach (XElement el in doc.Descendants())
            {
                string? autoId = el.Attribute("AutomationProperties.AutomationId")?.Value;
                if (InteractiveAndUiaTypes.Contains(el.Name.LocalName) && string.IsNullOrWhiteSpace(autoId))
                {
                    string xName = el.Attribute(XNs + "Name")?.Value ?? "(unnamed)";
                    missing.Add($"{file}: <{el.Name.LocalName} x:Name='{xName}'> missing AutomationProperties.AutomationId");
                }

                if (!string.IsNullOrWhiteSpace(autoId))
                {
                    if (seen.TryGetValue(autoId, out string? firstFile))
                    {
                        duplicates.Add($"Duplicate AutomationId '{autoId}' in {firstFile} and {file}");
                    }
                    else
                    {
                        seen[autoId] = file;
                    }
                }
            }
        }

        Assert.True(missing.Count == 0, "Missing AutomationIds:\n" + string.Join("\n", missing));
        Assert.True(duplicates.Count == 0, "Duplicate AutomationIds:\n" + string.Join("\n", duplicates));
    }

    [Fact]
    public void AllCompiledXBindExpressions_DeclareExplicitMode_FallbackValueOnNestedPaths_AndValidLocProperties()
    {
        HashSet<string> locProperties = typeof(LocalizationService)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(static p => p.Name)
            .ToHashSet(StringComparer.Ordinal);

        var violations = new List<string>();
        int totalXBind = 0;
        int totalLocXBind = 0;

        foreach (string path in GetAllAppXamlFiles())
        {
            string file = Path.GetFileName(path);
            string raw = File.ReadAllText(path);

            foreach (Match match in XBindRegex().Matches(raw))
            {
                totalXBind++;
                string expr = match.Groups[1].Value;
                if (!ModeClauseRegex().IsMatch(expr))
                {
                    violations.Add($"{file}: WUI2011 missing explicit Mode in '{{x:Bind {expr}}}'");
                }

                string bindingPath = expr.Split(',', 2)[0].Trim();
                if (bindingPath.StartsWith("loc:LocalizationService.Instance.", StringComparison.Ordinal))
                {
                    totalLocXBind++;
                    string propName = bindingPath["loc:LocalizationService.Instance.".Length..];
                    if (!locProperties.Contains(propName))
                    {
                        violations.Add($"{file}: LocalizationService.{propName} does not exist");
                    }
                    if (!FallbackClauseRegex().IsMatch(expr))
                    {
                        violations.Add($"{file}: WUI2010 missing FallbackValue in '{{x:Bind {expr}}}'");
                    }
                }
                else if (bindingPath.Split('.').Length >= 3 && !FallbackClauseRegex().IsMatch(expr))
                {
                    violations.Add($"{file}: WUI2010 nested path missing FallbackValue in '{{x:Bind {expr}}}'");
                }
            }
        }

        Assert.True(totalXBind >= 350, $"Expected >= 350 compiled x:Bind expressions, found {totalXBind}.");
        Assert.True(totalLocXBind >= 300, $"Expected >= 300 LocalizationService x:Bind expressions, found {totalLocXBind}.");
        Assert.True(violations.Count == 0, "x:Bind / WinUIAnalyzer contract violations:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void FilePickers_UseWindowsAppSdkPickers_AtomicExports_LogFlush_DropDeferral_AndDebugParentWalk()
    {
        string viewsDir = Path.Combine(GetAppRoot(), "Views");
        foreach (string csPath in Directory.GetFiles(viewsDir, "*.cs", SearchOption.AllDirectories))
        {
            string src = File.ReadAllText(csPath);
            Assert.DoesNotContain("using Windows.Storage.Pickers;", src, StringComparison.Ordinal);
            Assert.DoesNotContain("InitializeWithWindow", src, StringComparison.Ordinal);
        }

        string helpersCs = File.ReadAllText(Path.Combine(viewsDir, "ViewLayoutHelpers.cs"));
        Assert.Contains("using Microsoft.Windows.Storage.Pickers;", helpersCs, StringComparison.Ordinal);
        Assert.Contains("window.AppWindow.Id", helpersCs, StringComparison.Ordinal);
        Assert.Contains("WriteFileAtomically", helpersCs, StringComparison.Ordinal);

        string libraryCs = File.ReadAllText(Path.Combine(viewsDir, "LibraryView.xaml.cs"));
        Assert.Contains("e.GetDeferral()", libraryCs, StringComparison.Ordinal);
        Assert.Contains("Dialog_RemoveSong_Title", libraryCs, StringComparison.Ordinal);
        Assert.Contains("UiDialogGate.Shared.ShowAsync", libraryCs, StringComparison.Ordinal);

        string progressCs = File.ReadAllText(Path.Combine(viewsDir, "ProgressView.xaml.cs"));
        Assert.Contains("WriteFileAtomically", progressCs, StringComparison.Ordinal);

        string settingsCs = File.ReadAllText(Path.Combine(viewsDir, "SettingsView.xaml.cs"));
        Assert.Contains("WriteFileAtomically", settingsCs, StringComparison.Ordinal);
        Assert.Contains("Dialog_ResetDefaults_Title", settingsCs, StringComparison.Ordinal);
        Assert.Contains("#if DEBUG", settingsCs, StringComparison.Ordinal);
        int flushIdx = settingsCs.IndexOf("AppDiagnostics.Flush();", StringComparison.Ordinal);
        int launchIdx = settingsCs.IndexOf("LaunchFolderPathAsync", StringComparison.Ordinal);
        Assert.True(flushIdx > 0 && launchIdx > flushIdx, "SettingsView must flush AppDiagnostics logs before launching Explorer.");
    }

    [Fact]
    public void AutoFingeringDialog_StopsTrackingOnClosed_AndSkiaViewsExposeDisposalHooks()
    {
        string dialogCs = File.ReadAllText(Path.Combine(GetAppRoot(), "Views", "AutoFingeringDialog.xaml.cs"));
        Assert.Contains("Closed += OnDialogClosed;", dialogCs, StringComparison.Ordinal);
        Assert.Contains("Bindings.StopTracking();", dialogCs, StringComparison.Ordinal);

        MethodInfo? practiceDispose = typeof(PracticeView).GetMethod(
            nameof(PracticeView.DisposeSkiaControls),
            BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(practiceDispose);

        MethodInfo? progressDispose = typeof(ProgressView).GetMethod(
            nameof(ProgressView.DisposeSkiaControls),
            BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(progressDispose);
    }

    [Fact]
    public void HighContrastTokens_UiScaleResources_AndFluentCheckBoxStyle_MeetV14Contracts()
    {
        string tokensPath = Path.Combine(GetAppRoot(), "Styles", "Fluent2Tokens.xaml");
        XDocument tokensDoc = XDocument.Load(tokensPath);

        string[] expectedFontTokens =
        [
            "AppFontSizeCaption",
            "AppFontSizeBody",
            "AppFontSizeBodyLarge",
            "AppFontSizeSubtitle",
            "AppFontSizeTitle",
            "AppFontSizeDisplay"
        ];
        HashSet<string> doubleKeys = tokensDoc.Descendants(XNs + "Double")
            .Select(static e => e.Attribute(XNs + "Key")?.Value ?? string.Empty)
            .ToHashSet(StringComparer.Ordinal);
        foreach (string token in expectedFontTokens)
        {
            Assert.Contains(token, doubleKeys);
        }

        Dictionary<string, XElement> themeDicts = tokensDoc.Descendants(XamlNs + "ResourceDictionary")
            .Where(static d => d.Attribute(XNs + "Key") is not null)
            .ToDictionary(static d => d.Attribute(XNs + "Key")!.Value, StringComparer.Ordinal);

        Dictionary<string, string> hcBrushes = themeDicts["HighContrast"].Elements(XamlNs + "SolidColorBrush")
            .ToDictionary(static e => e.Attribute(XNs + "Key")!.Value, static e => e.Attribute("Color")?.Value ?? string.Empty, StringComparer.Ordinal);

        Assert.DoesNotContain("SystemColorHighlightColor", hcBrushes["FluentSuccessTextBrush"], StringComparison.Ordinal);
        Assert.Contains("SystemColorWindowTextColor", hcBrushes["FluentSuccessTextBrush"], StringComparison.Ordinal);
        Assert.Contains("SystemColorWindowColor", hcBrushes["FluentKeycapFillBrush"], StringComparison.Ordinal);
        Assert.Contains("SystemColorButtonTextColor", hcBrushes["FluentSubtleButtonBorderBrush"], StringComparison.Ordinal);

        string controlsXaml = File.ReadAllText(Path.Combine(GetAppRoot(), "Styles", "Fluent2Controls.xaml"));
        Assert.Contains("x:Key=\"FluentCheckBoxStyle\" TargetType=\"CheckBox\" BasedOn=\"{StaticResource DefaultCheckBoxStyle}\"", controlsXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<ControlTemplate", controlsXaml, StringComparison.Ordinal);
        Assert.Contains("FluentSubtleButtonBorderBrush", controlsXaml, StringComparison.Ordinal);

        string calXaml = File.ReadAllText(Path.Combine(GetAppRoot(), "Views", "CalibrationDialog.xaml"));
        Assert.Contains("Background=\"{ThemeResource AccentFillColorDefaultBrush}\"", calXaml, StringComparison.Ordinal);

        string practiceXaml = File.ReadAllText(Path.Combine(GetAppRoot(), "Views", "PracticeView.xaml"));
        Assert.DoesNotContain("Opacity=\"0.6\"", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"SplitViewDivider\"", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("IsTabStop=\"True\"", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("KeyDown=\"OnSplitDividerKeyDown\"", practiceXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void WorkspaceViews_MeetVirtualization_Hotspots_Volume_EmptyCta_AndMainWindowContracts()
    {
        string appRoot = GetAppRoot();

        // ProgressView: virtualized ListView with Header, x:Phase="1", Mistake Hotspots, Mode Filter, Empty CTA.
        XDocument progressDoc = XDocument.Load(Path.Combine(appRoot, "Views", "ProgressView.xaml"));
        XElement runHistory = progressDoc.Descendants(XamlNs + "ListView")
            .Single(static e => string.Equals(e.Attribute(XNs + "Name")?.Value, "RunHistoryList", StringComparison.Ordinal));
        Assert.NotNull(runHistory.Element(XamlNs + "ListView.Header"));
        string progressRaw = File.ReadAllText(Path.Combine(appRoot, "Views", "ProgressView.xaml"));
        Assert.Contains("x:DataType=\"vm:ProgressRunItemViewModel\"", progressRaw, StringComparison.Ordinal);
        Assert.Contains("x:DataType=\"vm:BarHotspotItem\"", progressRaw, StringComparison.Ordinal);
        Assert.Contains("x:Phase=\"1\"", progressRaw, StringComparison.Ordinal);
        Assert.Contains("ProgressModeFilterComboBox", progressRaw, StringComparison.Ordinal);
        Assert.Contains("ProgressEmptyCtaButton", progressRaw, StringComparison.Ordinal);

        // LibraryView: compiled x:Bind + x:Phase="1" in SongListView, Enter activation, FallbackValue on SelectedSong.*, and scrollbar gutter outside InspectorCard content.
        string libraryRaw = File.ReadAllText(Path.Combine(appRoot, "Views", "LibraryView.xaml"));
        Assert.Contains("KeyDown=\"OnSongListKeyDown\"", libraryRaw, StringComparison.Ordinal);
        Assert.Contains("x:Phase=\"1\"", libraryRaw, StringComparison.Ordinal);
        Assert.Contains("{Binding SelectedSong.Title, FallbackValue=''}", libraryRaw, StringComparison.Ordinal);
        Assert.Contains("Background=\"Transparent\"", libraryRaw, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"InspectorCard\" Grid.Row=\"0\" Grid.Column=\"1\" Style=\"{StaticResource FluentCardBorderStyle}\" Padding=\"0\"", libraryRaw, StringComparison.Ordinal);

        // PracticeView: Empty CTA, no duplicate Ctrl+Shift+F accelerator.
        string practiceRaw = File.ReadAllText(Path.Combine(appRoot, "Views", "PracticeView.xaml"));
        Assert.Contains("PracticeEmptyOpenLibraryButton", practiceRaw, StringComparison.Ordinal);
        Assert.Contains("GoToLibraryCommand", practiceRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("SplitButton.KeyboardAccelerators", practiceRaw, StringComparison.Ordinal);

        // SettingsView: volume sliders, HyperlinkButton links, LTR hex boxes and third-party notices.
        string settingsRaw = File.ReadAllText(Path.Combine(appRoot, "Views", "SettingsView.xaml"));
        Assert.Contains("SettingsPianoVolumeSlider", settingsRaw, StringComparison.Ordinal);
        Assert.Contains("SettingsMetronomeVolumeSlider", settingsRaw, StringComparison.Ordinal);
        Assert.Contains("<HyperlinkButton x:Name=\"PrivacyPolicyLinkButton\"", settingsRaw, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RightHandHexTextBox\" Grid.Row=\"0\" Grid.Column=\"2\" FlowDirection=\"LeftToRight\"", settingsRaw, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"LeftHandHexTextBox\" Grid.Row=\"0\" Grid.Column=\"2\" FlowDirection=\"LeftToRight\"", settingsRaw, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ThirdPartyNoticesText\" FlowDirection=\"LeftToRight\"", settingsRaw, StringComparison.Ordinal);

        // MainWindow: LTR WindowCaptureHost (prevents RTL RenderTargetBitmap offset) with RTL-bound RootLayoutGrid,
        // PreviewKeyUp, TwoWay PcPianoToggleButton, IsMidiErrorOrBusy, recovery InfoBars, overlays in Row 1.
        string mainRaw = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        Assert.Contains("x:Name=\"WindowCaptureHost\" FlowDirection=\"LeftToRight\"", mainRaw, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RootLayoutGrid\" FlowDirection=\"{x:Bind loc:LocalizationService.Instance.CurrentFlowDirection", mainRaw, StringComparison.Ordinal);
        Assert.Contains("PreviewKeyUp=\"OnRootKeyUp\"", mainRaw, StringComparison.Ordinal);
        Assert.Contains("IsChecked=\"{Binding IsKeyboardPianoEnabled, Mode=TwoWay}\"", mainRaw, StringComparison.Ordinal);
        Assert.Contains("IsMidiErrorOrBusy", mainRaw, StringComparison.Ordinal);
        Assert.Contains("AudioFallbackInfoBar", mainRaw, StringComparison.Ordinal);
        Assert.Contains("StorageRecoveryInfoBar", mainRaw, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PostRunSummaryOverlay\" Grid.Row=\"1\"", mainRaw, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"CalibrationOverlay\" Grid.Row=\"1\"", mainRaw, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"HelpOverlay\" Grid.Row=\"1\"", mainRaw, StringComparison.Ordinal);

        // V14-REG-01: Each modal overlay declares its own local ThemeShadow and keeps SmokeBackdropGrid as a sibling behind the caster Border.
        (string FileName, string CasterName)[] modalOverlays =
        [
            ("ShortcutsHelpOverlay.xaml", "HelpOverlayCard"),
            ("CalibrationDialog.xaml", "DialogCard"),
            ("PostRunSummaryView.xaml", "SummaryDialogCard")
        ];
        foreach ((string fileName, string casterName) in modalOverlays)
        {
            XDocument overlayDoc = XDocument.Load(Path.Combine(appRoot, "Views", fileName));
            XElement? localShadow = overlayDoc.Descendants(XamlNs + "ThemeShadow")
                .FirstOrDefault(static e => string.Equals(e.Attribute(XNs + "Key")?.Value, "LocalDialogShadow", StringComparison.Ordinal));
            Assert.NotNull(localShadow);

            XElement backdrop = overlayDoc.Descendants(XamlNs + "Grid")
                .Single(static e => string.Equals(e.Attribute(XNs + "Name")?.Value, "SmokeBackdropGrid", StringComparison.Ordinal));
            XElement caster = overlayDoc.Descendants(XamlNs + "Border")
                .Single(e => string.Equals(e.Attribute(XNs + "Name")?.Value, casterName, StringComparison.Ordinal));
            Assert.Equal("{StaticResource LocalDialogShadow}", caster.Attribute("Shadow")?.Value);
            Assert.Equal(backdrop.Parent, caster.Parent);
            Assert.DoesNotContain(backdrop, caster.Ancestors());
            Assert.Empty(backdrop.Elements());
        }

        // V14-REG-03: MainWindow must not overwrite InputBadgeBorder.Height with a fixed pixel value.
        string mainCs = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml.cs"));
        Assert.Contains("InputBadgeBorder.Height = double.NaN;", mainCs, StringComparison.Ordinal);
        Assert.DoesNotContain("InputBadgeBorder.Height = InputBadgeBorder.MinHeight", mainCs, StringComparison.Ordinal);

        // V14-REG-04: PracticeView FingeringInfoBar declares LiveSetting="Polite".
        XDocument practiceDoc = XDocument.Load(Path.Combine(appRoot, "Views", "PracticeView.xaml"));
        XElement fingeringInfoBar = practiceDoc.Descendants(XamlNs + "InfoBar")
            .Single(static e => string.Equals(e.Attribute(XNs + "Name")?.Value, "FingeringInfoBar", StringComparison.Ordinal));
        Assert.Equal("Polite", fingeringInfoBar.Attribute("AutomationProperties.LiveSetting")?.Value);
    }

    [Fact]
    public void ViewLayoutHelpers_WriteFileAtomically_ReplacesDestinationAndPreservesOriginalOnFailure()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"stavefall-atomic-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string target = Path.Combine(tempDir, "export.csv");
            File.WriteAllText(target, "original-content");

            int written = ViewLayoutHelpers.WriteFileAtomically(target, path =>
            {
                File.WriteAllText(path, "updated-content");
                return 42;
            });

            Assert.Equal(42, written);
            Assert.Equal("updated-content", File.ReadAllText(target));
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));

            Assert.Throws<InvalidOperationException>(() =>
                ViewLayoutHelpers.WriteFileAtomically<int>(target, path =>
                {
                    File.WriteAllText(path, "partial-corrupt");
                    throw new InvalidOperationException("Simulated write failure");
                }));

            Assert.Equal("updated-content", File.ReadAllText(target));
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FluentConverters_IntToDoubleAndDecimalToDouble_HandleNumericEdgeCasesSafely()
    {
        var intConv = new IntToDoubleConverter();
        Assert.Equal(75.0, (double)intConv.Convert(75, typeof(double), null!, string.Empty));
        Assert.Equal(62.5, (double)intConv.Convert(62.5, typeof(double), null!, string.Empty));
        Assert.Equal(88, (int)intConv.ConvertBack(87.6, typeof(int), null!, string.Empty));
        Assert.Equal(87.6, (double)intConv.ConvertBack(87.6, typeof(double), null!, string.Empty));

        var decConv = new DecimalToDoubleConverter();
        Assert.Null(decConv.ConvertBack(double.MaxValue, typeof(decimal?), null!, string.Empty));
        Assert.Null(decConv.ConvertBack(double.NegativeInfinity, typeof(decimal?), null!, string.Empty));
    }

    [GeneratedRegex(@"\{x:Bind\s+([^}]+)\}")]
    private static partial Regex XBindRegex();

    [GeneratedRegex(@"\bMode\s*=")]
    private static partial Regex ModeClauseRegex();

    [GeneratedRegex(@"\bFallbackValue\s*=")]
    private static partial Regex FallbackClauseRegex();
}
