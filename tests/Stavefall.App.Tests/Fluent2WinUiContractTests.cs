using System.Xml.Linq;
using Microsoft.UI.Xaml;
using Stavefall.App.Converters;
using Stavefall.App.Localization;
using Stavefall.App.ViewModels;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Xunit;

namespace Stavefall.Core.Tests;

/// <summary>
/// Verifies WinUI 3 + Microsoft Fluent 2 XAML architecture contracts, accessibility annotations,
/// converter humanization, and complete retirement of Avalonia from <c>src/</c>.
/// </summary>
[Collection("WinMmSerialHardware")]
public sealed class Fluent2WinUiContractTests
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void SourceTree_ContainsZeroAvaloniaNamespaceImportsOrAxamlFiles()
    {
        string srcRoot = Path.Combine(TestRepoPaths.GetRepoRoot(), "src");
        string[] axamlFiles = Directory.GetFiles(srcRoot, "*.axaml", SearchOption.AllDirectories);
        Assert.Empty(axamlFiles);

        var offendingCs = new List<string>();
        foreach (string cs in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (cs.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                || cs.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string text = File.ReadAllText(cs);
            if (text.Contains("using Avalonia", StringComparison.Ordinal))
            {
                offendingCs.Add(Path.GetRelativePath(srcRoot, cs));
            }
        }
        Assert.Empty(offendingCs);
    }

    [Fact]
    public void MainWindowXaml_UsesMicaBackdrop_NativeNavigationView_TitleBar_AndPreservesAutomationIds()
    {
        string xamlPath = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "MainWindow.xaml");
        string content = File.ReadAllText(xamlPath);

        Assert.Contains("<MicaBackdrop", content, StringComparison.Ordinal);
        Assert.Contains("<NavigationView", content, StringComparison.Ordinal);
        Assert.Contains("PaneDisplayMode=\"Left\"", content, StringComparison.Ordinal);
        Assert.Contains("SelectionChanged=\"OnNavSelectionChanged\"", content, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AppTitleBar\"", content, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AppTitleBarIcon\"", content, StringComparison.Ordinal);
        Assert.Contains("ms-appx:///Assets/stavefall-256.png", content, StringComparison.Ordinal);
        Assert.Contains("AllowDrop=\"True\"", content, StringComparison.Ordinal);

        string mainCs = File.ReadAllText(Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "MainWindow.xaml.cs"));
        Assert.Contains("TitleBarHeightOption.Tall", mainCs, StringComparison.Ordinal);
        Assert.Contains("DisableSplitViewPaneTransitions", mainCs, StringComparison.Ordinal);
        Assert.Contains("LibrarySongPracticeStarted", mainCs, StringComparison.Ordinal);

        string tokensXaml = File.ReadAllText(Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "Styles", "Fluent2Tokens.xaml"));
        Assert.Contains("x:Key=\"NavigationViewDefaultPaneBackground\" Color=\"Transparent\"", tokensXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"NavigationViewExpandedPaneBackground\" Color=\"Transparent\"", tokensXaml, StringComparison.Ordinal);

        string[] requiredIds =
        [
            "NavLibraryButton",
            "NavPracticeButton",
            "NavProgressButton",
            "NavSettingsButton",
            "NavHelpButton",
            "HeaderInputDeviceComboBox",
            "HeaderOutputModeComboBox",
            "PcPianoToggleButton"
        ];
        foreach (string id in requiredIds)
        {
            Assert.Contains($"AutomationProperties.AutomationId=\"{id}\"", content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AllAppXamlViews_DeclareNonEmptyAutomationNamesOnInteractiveInputs_AndNoHardcodedBannerHexes()
    {
        string appRoot = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App");
        var xamlFiles = new List<string> { Path.Combine(appRoot, "MainWindow.xaml") };
        foreach (string subDir in new[] { "Views", "Controls" })
        {
            string fullSubDir = Path.Combine(appRoot, subDir);
            if (Directory.Exists(fullSubDir))
            {
                xamlFiles.AddRange(Directory.GetFiles(fullSubDir, "*.xaml", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
            }
        }

        Assert.Contains(
            xamlFiles,
            p => p.EndsWith($"{Path.DirectorySeparatorChar}AutoFingeringDialog.xaml", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            xamlFiles,
            p => p.EndsWith($"{Path.DirectorySeparatorChar}SettingsCard.xaml", StringComparison.OrdinalIgnoreCase));

        HashSet<string> mustHaveAutomationName = new(StringComparer.Ordinal)
        {
            "ComboBox", "NumberBox", "TextBox", "Slider", "ToggleSwitch", "NavigationViewItem"
        };

        var violations = new List<string>();
        foreach (string path in xamlFiles)
        {
            Assert.True(File.Exists(path), $"Missing expected XAML file: {path}");
            XDocument doc = XDocument.Load(path);
            string file = Path.GetFileName(path);

            foreach (XElement el in doc.Descendants())
            {
                if (!mustHaveAutomationName.Contains(el.Name.LocalName))
                {
                    continue;
                }
                string? nameAttr = el.Attribute("AutomationProperties.Name")?.Value;
                if (string.IsNullOrWhiteSpace(nameAttr))
                {
                    string id = el.Attribute(XNs + "Name")?.Value ?? el.Attribute("AutomationProperties.AutomationId")?.Value ?? "(unnamed)";
                    violations.Add($"{file}: <{el.Name.LocalName} {id}> missing AutomationProperties.Name");
                }
            }
        }

        Assert.True(violations.Count == 0, "Missing AutomationProperties.Name:\n" + string.Join("\n", violations));

        // LibraryView must use native InfoBar with theme tokens, never the legacy hardcoded hex strings.
        string libraryXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "LibraryView.xaml"));
        Assert.Contains("<InfoBar", libraryXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("#CC10B981", libraryXaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("#CCF59E0B", libraryXaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("#CCEF4444", libraryXaml, StringComparison.OrdinalIgnoreCase);

        // Live announcements must be declared on live-updating regions.
        Assert.Contains("AutomationProperties.LiveSetting=\"Polite\"", File.ReadAllText(Path.Combine(appRoot, "Views", "PracticeView.xaml")), StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.LiveSetting=\"Polite\"", File.ReadAllText(Path.Combine(appRoot, "Views", "CalibrationDialog.xaml")), StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.LiveSetting=\"Polite\"", File.ReadAllText(Path.Combine(appRoot, "Views", "PostRunSummaryView.xaml")), StringComparison.Ordinal);

        // Fluent 2 ThemeShadow must be defined and applied via per-overlay local instances (sibling receiver).
        string controlsXaml = File.ReadAllText(Path.Combine(appRoot, "Styles", "Fluent2Controls.xaml"));
        Assert.Contains("<ThemeShadow", controlsXaml, StringComparison.Ordinal);
        Assert.Contains("Shadow=\"{StaticResource LocalDialogShadow}\"", File.ReadAllText(Path.Combine(appRoot, "Views", "CalibrationDialog.xaml")), StringComparison.Ordinal);

        // Wave 2 Settings/Summary XAML contracts.
        string settingsXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "SettingsView.xaml"));
        Assert.Contains("RestoreBackupButton", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("SettingsLanguageComboBox", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("MidiThruToggleSwitch", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("PrivacyPolicyLinkButton", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("SupportLinkButton", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("RepositoryLinkButton", settingsXaml, StringComparison.Ordinal);

        string summaryXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "PostRunSummaryView.xaml"));
        Assert.Contains("LoopWorstBarButton", summaryXaml, StringComparison.Ordinal);
        Assert.Contains("SummaryScrollViewer", summaryXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void FluentConverters_HumanizeEnums_AndConvertNumericAndVisibilityValuesCleanly()
    {
        LocalizationService.Instance.ApplyLanguage("en-US");
        var outputConv = new OutputModeDisplayConverter();
        Assert.Equal("Built-in Piano", outputConv.Convert(MidiOutputMode.BuiltInPiano, typeof(string), null!, string.Empty));
        Assert.Equal("Piano speakers (MIDI Out)", outputConv.Convert(MidiOutputMode.PianoMidiOut, typeof(string), null!, string.Empty));
        Assert.Equal("PC synth (GS Wavetable)", outputConv.Convert(MidiOutputMode.GsWavetableSynth, typeof(string), null!, string.Empty));
        Assert.Equal("Muted (No MIDI Out)", outputConv.Convert(MidiOutputMode.None, typeof(string), null!, string.Empty));

        var modeConv = new PracticeModeDisplayConverter();
        Assert.Equal("Play Along", modeConv.Convert(PracticeMode.PlayAlong, typeof(string), null!, string.Empty));
        Assert.Equal("Wait", modeConv.Convert(PracticeMode.Wait, typeof(string), null!, string.Empty));
        Assert.Equal("Listen", modeConv.Convert(PracticeMode.Listen, typeof(string), null!, string.Empty));

        var decConv = new DecimalToDoubleConverter();
        Assert.Equal(42.5, (double)decConv.Convert(42.5m, typeof(double), null!, string.Empty));
        Assert.True(double.IsNaN((double)decConv.Convert(null!, typeof(double), null!, string.Empty)));
        Assert.Equal(90m, (decimal?)decConv.ConvertBack(90.0, typeof(decimal?), null!, string.Empty));
        Assert.Null(decConv.ConvertBack(double.NaN, typeof(decimal?), null!, string.Empty));

        var intConv = new IntToDoubleConverter();
        Assert.Equal(105.0, (double)intConv.Convert(105, typeof(double), null!, string.Empty));
        Assert.Equal(60, (int)intConv.ConvertBack(60.4, typeof(int), null!, string.Empty));

        var visConv = new BoolToVisibilityConverter();
        Assert.Equal(Visibility.Visible, visConv.Convert(true, typeof(Visibility), null!, string.Empty));
        Assert.Equal(Visibility.Collapsed, visConv.Convert(false, typeof(Visibility), null!, string.Empty));

        var invVisConv = new BoolToVisibilityConverter { Invert = true };
        Assert.Equal(Visibility.Collapsed, invVisConv.Convert(true, typeof(Visibility), null!, string.Empty));
        Assert.Equal(Visibility.Visible, invVisConv.Convert(false, typeof(Visibility), null!, string.Empty));

        var negConv = new BoolNegationConverter();
        Assert.Equal(false, negConv.Convert(true, typeof(bool), null!, string.Empty));
        Assert.Equal(true, negConv.Convert(false, typeof(bool), null!, string.Empty));

        var strConv = new StringNotEmptyToVisibilityConverter();
        Assert.Equal(Visibility.Visible, strConv.Convert("ok", typeof(Visibility), null!, string.Empty));
        Assert.Equal(Visibility.Collapsed, strConv.Convert("   ", typeof(Visibility), null!, string.Empty));
    }

    [Fact]
    public void HexColorParser_ParsesValid6And8DigitHex_AndRejectsInvalidInput()
    {
        Assert.True(HexColorParser.TryParse("#2563EB", out string normBlue, out uint blue));
        Assert.Equal("#2563EB", normBlue);
        Assert.Equal(0xFF2563EBu, blue);

        Assert.True(HexColorParser.TryParse("#16a34a", out string normGreen, out uint green));
        Assert.Equal("#16A34A", normGreen);
        Assert.Equal(0xFF16A34Au, green);

        Assert.False(HexColorParser.TryParse("not-a-color", out _, out _));
        Assert.False(HexColorParser.TryParse("#12345", out _, out _));
        Assert.Equal(0xFF2563EBu, HexColorParser.ParseOrDefault("bad"));
    }
}
