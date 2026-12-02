using System.Reflection;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using HandsFree.App;
using HandsFree.App.Audio;
using HandsFree.App.Controls;
using HandsFree.App.Input;
using HandsFree.App.ViewModels;
using HandsFree.App.Views;
using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.Core.Storage;
using HandsFree.Midi.Devices;
using Xunit;

namespace HandsFree.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class UiCleanupRegressionTests
{
    [AvaloniaFact]
    public void BUG12_ReleaseDetachedPeers_ClearsWindowFocusPeerWhenPointingToDetachedControl()
    {
        var comboBox = new ComboBox
        {
            ItemsSource = new[] { "A", "B" },
            SelectedIndex = 0
        };
        var textBox = new TextBox { Text = "Focusable" };
        var panel = new StackPanel();
        panel.Children.Add(comboBox);
        panel.Children.Add(textBox);

        var window = new Window
        {
            Width = 400,
            Height = 300,
            Content = panel
        };

        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            textBox.Focus();
            Dispatcher.UIThread.RunJobs();

            AutomationPeer windowPeer = ControlAutomationPeer.CreatePeerForElement(window);
            AutomationPeer comboPeer = ControlAutomationPeer.CreatePeerForElement(comboBox);
            AutomationPeer textPeer = ControlAutomationPeer.CreatePeerForElement(textBox);
            Assert.NotNull(windowPeer);
            Assert.NotNull(comboPeer);
            Assert.NotNull(textPeer);

            Type? windowBasePeerType = typeof(ControlAutomationPeer).Assembly
                .GetType("Avalonia.Automation.Peers.WindowBaseAutomationPeer");
            FieldInfo? focusField = windowBasePeerType?
                .GetField("_focus", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.NotNull(windowBasePeerType);
            Assert.NotNull(focusField);
            Assert.True(windowBasePeerType!.IsInstanceOfType(windowPeer));

            window.Content = null;
            Dispatcher.UIThread.RunJobs();

            // Simulate stale _focus retention (as on Win32 UIA) after visual detach.
            focusField!.SetValue(windowPeer, textBox);
            Assert.Same(textBox, focusField.GetValue(windowPeer));

            UiaPeerCleanupHelper.ReleaseDetachedPeers(window, panel);

            Assert.Null(focusField.GetValue(windowPeer));
            Assert.Null(ControlAutomationPeer.FromElement(comboBox));
            Assert.Null(ControlAutomationPeer.FromElement(textBox));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void BUG12_ReleaseDetachedPeers_NullInputsAndAlreadyDetachedTree_DoNotThrow()
    {
        var panel = new StackPanel();
        var button = new Button { Content = "Orphan" };
        panel.Children.Add(button);

        var window = new Window
        {
            Width = 300,
            Height = 200,
            Content = panel
        };

        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            _ = ControlAutomationPeer.CreatePeerForElement(button);
            window.Content = null;
            Dispatcher.UIThread.RunJobs();

            UiaPeerCleanupHelper.ReleaseDetachedPeers(null!, null);
            UiaPeerCleanupHelper.ReleaseDetachedPeers(window, null);
            UiaPeerCleanupHelper.ReleaseDetachedPeers(null!, panel);
            UiaPeerCleanupHelper.ReleaseDetachedPeers(window, panel);
            UiaPeerCleanupHelper.ReleaseDetachedPeers(window, panel);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void BUG27_MainWindow_StartupDefersModalInstantiation_AndOpensWithoutContentTheft()
    {
        string root = CreateScratchDir("bug27");
        try
        {
            using MainViewModelHarness harness = CreateHarness(root);
            var window = new MainWindow { DataContext = harness.ViewModel };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();

                UserControl helpHost = window.FindControl<UserControl>("HelpOverlay")!;
                UserControl calHost = window.FindControl<UserControl>("CalibrationOverlay")!;
                UserControl sumHost = window.FindControl<UserControl>("PostRunSummaryOverlay")!;

                Assert.NotNull(helpHost);
                Assert.NotNull(calHost);
                Assert.NotNull(sumHost);
                Assert.IsNotType<ShortcutsHelpOverlay>(helpHost);
                Assert.IsNotType<CalibrationDialog>(calHost);
                Assert.IsNotType<PostRunSummaryView>(sumHost);
                Assert.Null(helpHost.Content);
                Assert.Null(calHost.Content);
                Assert.Null(sumHost.Content);

                harness.ViewModel.IsHelpOverlayOpen = true;
                Dispatcher.UIThread.RunJobs();
                Assert.NotNull(helpHost.FindControl<Button>("GotItHelpOverlayButton"));
                harness.ViewModel.IsHelpOverlayOpen = false;
                Dispatcher.UIThread.RunJobs();

                harness.ViewModel.OpenCalibrationCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.NotNull(calHost.FindControl<Button>("StartCalibrationButton"));
                harness.ViewModel.Calibration.CancelCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();

                harness.ViewModel.PostRunSummary.LoadResult(new PracticeRunResult(
                    "r-bug27", "s-bug27", "Modal Test", DateTime.UtcNow,
                    PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100,
                    95.0, 10, 9, 1, 0, 0, 0, 9, new Dictionary<int, int>()));
                harness.ViewModel.IsPostRunSummaryOpen = true;
                Dispatcher.UIThread.RunJobs();
                Assert.NotNull(sumHost.FindControl<Button>("SummaryDismissButton"));
                harness.ViewModel.PostRunSummary.DismissCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            DeleteScratchDir(root);
        }
    }

    [AvaloniaFact]
    public void BUG28_MainWindow_OnClosed_DetachesPracticeWorkspaceDataContextAndDisposesSkiaResources()
    {
        string root = CreateScratchDir("bug28");
        try
        {
            using MainViewModelHarness harness = CreateHarness(root);
            string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
            Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));

            var window = new MainWindow { DataContext = harness.ViewModel, Width = 1280, Height = 720 };
            window.Show();
            PracticeView? practiceView = null;
            SheetMusicControl? sheet = null;
            try
            {
                Dispatcher.UIThread.RunJobs();
                harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();

                practiceView = window.FindControl<PracticeView>("PracticeWorkspace");
                Assert.NotNull(practiceView);
                Assert.NotNull(practiceView!.DataContext);
                sheet = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas");
                Assert.NotNull(sheet);

                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }

            Assert.Null(practiceView!.DataContext);
            Assert.Equal(0, sheet!.RecordedChunkCountForTest);
        }
        finally
        {
            DeleteScratchDir(root);
        }
    }

    private static string CreateScratchDir(string tag)
    {
        string path = Path.Combine(AppContext.BaseDirectory, $"test_scratch_ui_{tag}", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteScratchDir(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static MainViewModelHarness CreateHarness(string root)
    {
        var settingsStore = new SettingsStore(Path.Combine(root, "Settings"));
        var library = new LibraryService(Path.Combine(root, "Library"));
        var history = new RunHistoryStore(Path.Combine(root, "History"), library);
        var clock = new FakePracticeClock();
        var midiIn = new FakeMidiInput();
        var midiOut = new FakeMidiOutput();
        var deviceManager = new MidiDeviceManager(
            midiIn,
            midiOut,
            settingsStore,
            enableBackgroundPolling: false,
            ownsDevices: false);
        var engine = new PracticeEngine(clock, deviceManager.InputQueue, midiOut, settingsStore.Load(), history, library);
        var vm = new MainViewModel(
            library,
            settingsStore,
            history,
            deviceManager,
            engine,
            clock,
            keyboardMapper: null,
            clickPlayer: NullMetronomeClickPlayer.Instance);
        return new MainViewModelHarness(vm, engine, deviceManager, midiIn, midiOut);
    }

    private sealed class MainViewModelHarness(
        MainViewModel viewModel,
        PracticeEngine engine,
        MidiDeviceManager deviceManager,
        FakeMidiInput midiInput,
        FakeMidiOutput midiOutput) : IDisposable
    {
        public MainViewModel ViewModel { get; } = viewModel;

        public void Dispose()
        {
            ViewModel.Dispose();
            engine.Dispose();
            deviceManager.Dispose();
            midiInput.Dispose();
            midiOutput.Dispose();
        }
    }
}
