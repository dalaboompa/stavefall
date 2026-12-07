using System.Xml.Linq;
using Stavefall.App.Input;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

public sealed class R2TouchTargetsAndUiaTests
{
    [Fact]
    public void T1_R2_01_NavigationAndNumericInputs_AndFocusShortcutSuppression_WorkCleanly()
    {
        using var harness = new E2EAppHarness("t1_r2_01");
        harness.ImportSample("tempo_and_meter_changes.mid", selectInLibrary: true);

        harness.ViewModel.NavigateToSettingsCommand.Execute(null);
        Assert.True(harness.ViewModel.IsSettingsActive);

        harness.ViewModel.Settings.LatencyOffsetMs = 15m;
        harness.ViewModel.Settings.ResetLatencyCommand.Execute(null);
        Assert.Equal(0m, harness.ViewModel.Settings.LatencyOffsetMs);

        // Text input focus suppresses shortcut routing
        Assert.False(harness.ViewModel.HandleKeyDown(AppKey.Space, AppKeyModifiers.None, isTextInputFocused: true));

        harness.ViewModel.NavigateToProgressCommand.Execute(null);
        Assert.True(harness.ViewModel.IsProgressActive);

        harness.ViewModel.NavigateToLibraryCommand.Execute(null);
        Assert.True(harness.ViewModel.IsLibraryActive);

        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        Assert.True(harness.ViewModel.IsPracticeActive);
    }

    [Fact]
    public void T1_R2_02_InteractiveTouchStylesAndNamedComboBoxesAndNumberBoxes_HaveUiaNamesInWinUiXaml()
    {
        string controlsXaml = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "Styles", "Fluent2Controls.xaml"));
        Assert.Contains("FluentTouchButtonStyle", controlsXaml, StringComparison.Ordinal);
        Assert.Contains("FluentComboBoxStyle", controlsXaml, StringComparison.Ordinal);
        Assert.Contains("FluentNumberBoxStyle", controlsXaml, StringComparison.Ordinal);
        Assert.Contains("MinHeight\" Value=\"36\"", controlsXaml, StringComparison.Ordinal);

        string[] xamlFiles =
        [
            "MainWindow.xaml",
            Path.Combine("Views", "LibraryView.xaml"),
            Path.Combine("Views", "PracticeView.xaml"),
            Path.Combine("Views", "ProgressView.xaml"),
            Path.Combine("Views", "SettingsView.xaml"),
            Path.Combine("Views", "CalibrationDialog.xaml")
        ];

        int comboCount = 0;
        int numberBoxCount = 0;
        foreach (string relPath in xamlFiles)
        {
            XDocument doc = HeadlessUiProbe.LoadAppXaml(relPath);
            foreach (XElement combo in doc.Descendants().Where(e => e.Name.LocalName == "ComboBox"))
            {
                comboCount++;
                string? name = combo.Attributes().FirstOrDefault(a => a.Name.LocalName == "Name" && a.Name.NamespaceName == string.Empty && a.Name.ToString().Contains("AutomationProperties", StringComparison.Ordinal))?.Value
                    ?? combo.Attributes().FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.Name")?.Value;
                Assert.False(string.IsNullOrWhiteSpace(name), $"ComboBox in {relPath} missing AutomationProperties.Name.");
            }

            foreach (XElement nb in doc.Descendants().Where(e => e.Name.LocalName == "NumberBox"))
            {
                numberBoxCount++;
                string? name = nb.Attributes().FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.Name")?.Value;
                Assert.False(string.IsNullOrWhiteSpace(name), $"NumberBox in {relPath} missing AutomationProperties.Name.");
                string? spinMode = nb.Attribute("SpinButtonPlacementMode")?.Value;
                Assert.True(spinMode is "Inline" or "Compact", $"NumberBox in {relPath} must enable touch spinners (Inline or Compact), found '{spinMode}'.");
            }
        }

        Assert.True(comboCount >= 10, $"Expected >= 10 ComboBoxes across WinUI XAML, found {comboCount}.");
        Assert.True(numberBoxCount >= 9, $"Expected >= 9 inline-spinner NumberBoxes across WinUI XAML, found {numberBoxCount}.");
    }

    [Fact]
    public void T1_R2_03_PracticeNumericInputs_AndKeyboardPianoTouchParity_WorkWithoutHardwareKeyboard()
    {
        using var harness = new E2EAppHarness("t1_r2_03");
        harness.ImportSample("tempo_and_meter_changes.mid", selectInLibrary: true);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        harness.ViewModel.Practice.LoopStartBar = 1m;
        harness.ViewModel.Practice.LoopEndBar = 3m;
        harness.ViewModel.Practice.ApplyLoopCommand.Execute(null);
        Assert.True(harness.ViewModel.Practice.IsLoopEnabled);
        Assert.Equal(1, harness.Engine.Loop.StartBar);
        Assert.Equal(3, harness.Engine.Loop.EndBar);

        harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
        harness.ViewModel.Practice.SpeedTrainerStartTempo = 65m;
        harness.ViewModel.Practice.SpeedTrainerThreshold = 85m;
        Assert.Equal(65m, harness.ViewModel.Practice.SpeedTrainerStartTempo);
        Assert.Equal(85m, harness.ViewModel.Practice.SpeedTrainerThreshold);

        // Focus inside a numeric input suppresses shortcuts cleanly
        Assert.False(harness.ViewModel.HandleKeyDown(AppKey.Space, AppKeyModifiers.None, isTextInputFocused: true));
        Assert.False(harness.ViewModel.HandleKeyDown(AppKey.W, AppKeyModifiers.Control, isTextInputFocused: true));
    }
}

[Collection("MemoryAndPackagingSerial")]
public sealed class R2LiveUiaAutomationTests
{
    [Fact]
    public void T1_R2_04_LiveProcess_UiaEditAndComboBoxNames_AllPopulated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var sandbox = new IsolatedTempDir("t1_r2_04_live_uia");
        string exePath = LiveProcessProbe.ResolveAppExecutable(sandbox);
        string dataDir = sandbox.GetPath("data");
        var settings = new AppSettings
        {
            ViewMode = PracticeViewMode.SplitView,
            OutputMode = MidiOutputMode.None,
            ShowAllPracticeControls = true
        };
        LiveProcessProbe.SeedDataDirectory(dataDir, settings, E2ERepoPaths.GetSamplePath("simple_two_hands.mid"));

        using LiveProcessSession session = LiveProcessProbe.Launch(exePath, dataDir);
        var failures = new List<string>();
        int totalUniqueEdits = 0;
        var observedComboIds = new HashSet<string>(StringComparer.Ordinal);
        var settingsBaselineEditKeys = new HashSet<string>(StringComparer.Ordinal);
        var settingsBaselineComboKeys = new HashSet<string>(StringComparer.Ordinal);

        // 1. Library workspace
        Assert.True(session.WaitForAutomationId("ImportMidiButton", timeoutMs: 10_000), "LibraryView ImportMidiButton did not appear.");
        CollectUiaNameViolations(session, "LibraryView", failures, ref totalUniqueEdits, observedComboIds, excludeKeys: null);

        // 2. Practice workspace
        Assert.True(session.WaitForAutomationId("PracticeSelectedSongButton", timeoutMs: 10_000), "PracticeSelectedSongButton not enabled.");
        Assert.True(session.InvokeButton("PracticeSelectedSongButton"), "Failed to invoke PracticeSelectedSongButton.");
        Assert.True(session.WaitForAutomationId("PlayPauseButton", timeoutMs: 10_000), "PracticeView PlayPauseButton did not appear.");
        CollectUiaNameViolations(session, "PracticeView", failures, ref totalUniqueEdits, observedComboIds, excludeKeys: null);

        // 3. Progress workspace
        Assert.True(session.InvokeButton("NavProgressButton"), "Failed to invoke NavProgressButton.");
        Assert.True(session.WaitForAutomationId("ProgressSongFilterComboBox", timeoutMs: 10_000), "ProgressSongFilterComboBox did not appear.");
        CollectUiaNameViolations(session, "ProgressView", failures, ref totalUniqueEdits, observedComboIds, excludeKeys: null);

        // 4. Settings workspace
        Assert.True(session.InvokeButton("NavSettingsButton"), "Failed to invoke NavSettingsButton.");
        Assert.True(session.WaitForAutomationId("SettingsInputDeviceComboBox", timeoutMs: 10_000), "SettingsInputDeviceComboBox did not appear.");
        CollectUiaNameViolations(
            session,
            "SettingsView",
            failures,
            ref totalUniqueEdits,
            observedComboIds,
            excludeKeys: null,
            capturedEditKeys: settingsBaselineEditKeys,
            capturedComboKeys: settingsBaselineComboKeys);

        // 5. Calibration overlay
        Assert.True(session.WaitForAutomationId("LaunchCalibrationButton", timeoutMs: 10_000), "SettingsView LaunchCalibrationButton did not appear.");
        Assert.True(session.InvokeButton("LaunchCalibrationButton"), "Failed to invoke LaunchCalibrationButton.");
        Assert.True(
            session.WaitForAutomationId("StartCalibrationButton", timeoutMs: 10_000, requireEnabled: false),
            "CalibrationDialog StartCalibrationButton did not appear.");

        var calExcludeKeys = new HashSet<string>(settingsBaselineEditKeys, StringComparer.Ordinal);
        calExcludeKeys.UnionWith(settingsBaselineComboKeys);
        CollectUiaNameViolations(session, "CalibrationDialog", failures, ref totalUniqueEdits, observedComboIds, excludeKeys: calExcludeKeys);

        var (cleanClose, exitCode) = session.CloseCleanly();
        Assert.True(cleanClose, "Stavefall.App.exe did not close cleanly after live UIA inspection.");
        Assert.Equal(0, exitCode);

        Assert.True(totalUniqueEdits >= 11, $"Expected at least 11 unique live Edit UIA nodes across views (4 Practice + 6 Settings + 1 Calibration), observed {totalUniqueEdits}.");
        Assert.Contains("ProgressSongFilterComboBox", observedComboIds);
        Assert.Contains("SettingsInputDeviceComboBox", observedComboIds);
        Assert.Contains("SettingsOutputModeComboBox", observedComboIds);
        Assert.Contains("SettingsOutputDeviceComboBox", observedComboIds);
        Assert.Contains("SettingsThemeComboBox", observedComboIds);

        Assert.True(
            failures.Count == 0,
            $"Live Win32 UIA tree contained {failures.Count} Edit/ComboBox node(s) with empty Name:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}");
    }

    private static void CollectUiaNameViolations(
        LiveProcessSession session,
        string viewLabel,
        List<string> failures,
        ref int totalUniqueEdits,
        HashSet<string> observedComboIds,
        HashSet<string>? excludeKeys,
        HashSet<string>? capturedEditKeys = null,
        HashSet<string>? capturedComboKeys = null)
    {
        var (edits, combos) = session.InspectUiaEditAndComboBoxes();

        foreach (WinUiaNodeInfo edit in edits)
        {
            string key = BuildNodeKey(edit);
            capturedEditKeys?.Add(key);
            if (excludeKeys is not null && excludeKeys.Contains(key))
            {
                continue;
            }

            totalUniqueEdits++;
            if (string.IsNullOrWhiteSpace(edit.Name))
            {
                failures.Add($"[{viewLabel}] ControlType.Edit (AutomationId='{edit.AutomationId}', Class='{edit.ClassName}', Offscreen={edit.IsOffscreen}) has empty UIA Name.");
            }
        }

        foreach (WinUiaNodeInfo combo in combos)
        {
            if (!string.IsNullOrWhiteSpace(combo.AutomationId))
            {
                observedComboIds.Add(combo.AutomationId);
            }

            string key = BuildNodeKey(combo);
            capturedComboKeys?.Add(key);
            if (excludeKeys is not null && excludeKeys.Contains(key))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(combo.Name))
            {
                failures.Add($"[{viewLabel}] ControlType.ComboBox (AutomationId='{combo.AutomationId}', Class='{combo.ClassName}', Offscreen={combo.IsOffscreen}) has empty UIA Name.");
            }
        }
    }

    private static string BuildNodeKey(WinUiaNodeInfo node)
        => FormattableString.Invariant(
            $"{node.ControlTypeId}|{node.AutomationId}|{node.ClassName}|{Math.Round(node.BoundingRectangle.X)}|{Math.Round(node.BoundingRectangle.Y)}|{Math.Round(node.BoundingRectangle.Width)}|{Math.Round(node.BoundingRectangle.Height)}");
}
