using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.Input;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class M4HeadlessUiTests : IDisposable
{
    private readonly string _scratchRoot;
    private readonly string _libraryDir;
    private readonly string _settingsDir;
    private readonly string _historyDir;

    public M4HeadlessUiTests()
    {
        _scratchRoot = Path.Combine(AppContext.BaseDirectory, "test_scratch_m4_ui", Guid.NewGuid().ToString("N"));
        _libraryDir = Path.Combine(_scratchRoot, "Library");
        _settingsDir = Path.Combine(_scratchRoot, "Settings");
        _historyDir = Path.Combine(_scratchRoot, "History");
        Directory.CreateDirectory(_libraryDir);
        Directory.CreateDirectory(_settingsDir);
        Directory.CreateDirectory(_historyDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            Directory.Delete(_scratchRoot, recursive: true);
        }
    }

    [AvaloniaFact]
    public void MainWindow_LightAndDarkThemes_RenderNonEmpty1280x720Frames_AndPersistTheme()
    {
        using var harness = CreateHarness();
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            Assert.Equal(1280, window.Width);
            Assert.Equal(720, window.Height);

            harness.ViewModel.SelectedTheme = "Light";
            Dispatcher.UIThread.RunJobs();
            Assert.False(harness.ViewModel.IsDarkTheme);
            Assert.Equal("Light", harness.SettingsStore.Load().Theme);

            using WriteableBitmap? lightFrame = window.CaptureRenderedFrame();
            Assert.NotNull(lightFrame);
            Assert.Equal(1280, lightFrame.PixelSize.Width);
            Assert.Equal(720, lightFrame.PixelSize.Height);
            Assert.True(FrameHasMultipleColors(lightFrame));

            harness.ViewModel.SelectedTheme = "Dark";
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness.ViewModel.IsDarkTheme);
            Assert.Equal("Dark", harness.SettingsStore.Load().Theme);

            using WriteableBitmap? darkFrame = window.CaptureRenderedFrame();
            Assert.NotNull(darkFrame);
            Assert.Equal(1280, darkFrame.PixelSize.Width);
            Assert.Equal(720, darkFrame.PixelSize.Height);
            Assert.True(FrameHasMultipleColors(darkFrame));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task LibraryView_DragDrop_InvalidFileBanner_AndHandPreferences_WorkEndToEnd()
    {
        using var harness = CreateHarness();
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            string twoHandPath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
            string singleTrackPath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
            string corruptPath = Path.Combine(_scratchRoot, "corrupt.mid");
            await File.WriteAllTextAsync(corruptPath, "NOT_A_MIDI_FILE");

            // 1. Corrupt MIDI file shows dismissible error banner without crashing
            int failedImport = harness.ViewModel.Library.ImportFiles([corruptPath]);
            Assert.Equal(0, failedImport);
            Assert.True(harness.ViewModel.Library.HasBanner);
            Assert.True(harness.ViewModel.Library.IsBannerError);
            harness.ViewModel.Library.DismissBannerCommand.Execute(null);
            Assert.False(harness.ViewModel.Library.HasBanner);

            // 2. Non-obsolete DataTransfer drag-and-drop imports two-track MIDI file
            IStorageFile? storageFile = await window.StorageProvider.TryGetFileFromPathAsync(twoHandPath);
            Assert.NotNull(storageFile);

            var dataTransfer = new DataTransfer();
            dataTransfer.Add(DataTransferItem.CreateFile(storageFile));
            var dropPoint = new Point(400, 300);
            window.DragDrop(
                dropPoint,
                RawDragEventType.DragEnter,
                dataTransfer,
                DragDropEffects.Copy,
                RawInputModifiers.None);
            window.DragDrop(
                dropPoint,
                RawDragEventType.DragOver,
                dataTransfer,
                DragDropEffects.Copy,
                RawInputModifiers.None);
            window.DragDrop(
                dropPoint,
                RawDragEventType.Drop,
                dataTransfer,
                DragDropEffects.Copy,
                RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.Single(harness.ViewModel.Library.Songs);
            LibrarySongItemViewModel twoHandItem = harness.ViewModel.Library.Songs[0];
            Assert.Equal("Not practiced yet", twoHandItem.LastPracticedText);
            Assert.Equal("—", twoHandItem.BestScoreText);
            Assert.True(harness.ViewModel.Library.IsMultiTrackConfig);

            // Change track-to-hand assignment and verify persistence
            TrackHandItemViewModel firstTrack = harness.ViewModel.Library.TrackConfigs[0];
            firstTrack.SelectedHand = HandAssignment.Left;
            LibraryEntry? reloadedTwoHand = harness.LibraryService.GetById(twoHandItem.Id);
            Assert.NotNull(reloadedTwoHand?.TrackHandOverrides);
            Assert.Equal(HandAssignment.Left, reloadedTwoHand!.TrackHandOverrides![firstTrack.TrackIndex]);

            // 3. Import single-track MIDI and adjust pitch split point
            Assert.Equal(1, harness.ViewModel.Library.ImportFiles([singleTrackPath]));
            LibrarySongItemViewModel singleItem = harness.ViewModel.Library.Songs[1];
            harness.ViewModel.Library.SelectedSong = singleItem;
            Assert.True(harness.ViewModel.Library.UsesPitchSplit);
            harness.ViewModel.Library.SplitPoint = 64;
            Assert.Equal("E4 (MIDI 64)", harness.ViewModel.Library.SplitPointLabel);
            Assert.Equal(64, harness.LibraryService.GetById(singleItem.Id)?.SplitPoint);

            // 4. Click Practice Song -> navigates to Practice view and loads song
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness.ViewModel.IsPracticeActive);
            Assert.False(harness.ViewModel.IsLibraryActive);
            Assert.True(harness.ViewModel.Practice.HasLoadedSong);
            Assert.NotNull(harness.Engine.CurrentSong);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void PracticeView_LiveKeysSustain_TransportTempoLoop_MetronomeAll3OutputModes_AndShortcuts()
    {
        using var harness = CreateHarness(withOutputDevices: true);
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            string twoHandPath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
            Assert.Equal(1, harness.ViewModel.Library.ImportFiles([twoHandPath]));
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            // Verify idle frame-stop when stopped and no input active
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.False(harness.ViewModel.ShouldContinueRendering());

            // Live MIDI input note & CC64 sustain wake the render loop and update snapshot
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0xB0, MidiInputEvent.SustainControllerNumber, 127, MidiEventKind.Sustain));
            Assert.True(harness.ViewModel.ShouldContinueRendering());

            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[60]);
            Assert.True(harness.Engine.Snapshot.IsSustainPressed);
            Assert.True(harness.ViewModel.Practice.IsSustainPressed);
            Assert.True(harness.ViewModel.ShouldContinueRendering());

            // Release MIDI key & sustain -> after flash decay, idle frame-stop returns false
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0x80, 60, 0, MidiEventKind.NoteOff));
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0xB0, MidiInputEvent.SustainControllerNumber, 0, MidiEventKind.Sustain));
            harness.Clock.AdvanceMs(500.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.False(harness.ViewModel.ShouldContinueRendering());

            // Transport & Shortcuts: Space (Play), + (TempoUp), [ (LoopStart), ] (LoopEnd)
            Dispatcher.UIThread.RunJobs();
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness.ViewModel.Practice.IsPlaying);

            window.KeyPress(Key.OemPlus, RawInputModifiers.None, PhysicalKey.Equal, "+");
            Assert.Equal(105, harness.ViewModel.Practice.TempoPercent);
            window.KeyPress(Key.OemMinus, RawInputModifiers.None, PhysicalKey.Minus, "-");
            Assert.Equal(100, harness.ViewModel.Practice.TempoPercent);

            window.KeyPress(Key.OemOpenBrackets, RawInputModifiers.None, PhysicalKey.BracketLeft, "[");
            Assert.True(harness.ViewModel.Practice.IsLoopEnabled);

            // PC Piano ON -> Ctrl+W toggles Wait mode; W alone plays piano note
            harness.ViewModel.IsKeyboardPianoEnabled = true;
            window.KeyPress(Key.W, RawInputModifiers.None, PhysicalKey.W, "w");
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[62]); // W = D4 (62)
            window.KeyRelease(Key.W, RawInputModifiers.None, PhysicalKey.W, "w");
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);

            window.KeyPress(Key.W, RawInputModifiers.Control, PhysicalKey.W, null);
            Assert.Equal(PracticeMode.Wait, harness.Engine.Mode);

            // Help overlay via Shift+OemQuestion ('?') and Escape
            window.KeyPress(Key.OemQuestion, RawInputModifiers.Shift, PhysicalKey.Slash, "?");
            Assert.True(harness.ViewModel.IsHelpOverlayOpen);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.False(harness.ViewModel.IsHelpOverlayOpen);

            // Metronome across all 3 MidiOutputModes:
            harness.ViewModel.Practice.MetronomeEnabled = true;
            harness.Engine.SetMode(PracticeMode.Listen);
            harness.Engine.Restart();

            // Mode 1: PianoMidiOut -> sends MIDI Ch 9 notes, no PCM click fallback
            harness.ViewModel.SelectedOutputMode = MidiOutputMode.PianoMidiOut;
            int outMsgsBefore = harness.FakeOutput.SentMessages.Count;
            harness.Clock.AdvanceMs(600.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.Contains(harness.FakeOutput.SentMessages.Skip(outMsgsBefore), m => m.Channel == 9 && (m.Data1 == 76 || m.Data1 == 77));
            Assert.Equal(0, harness.ClickPlayer.PlayCount);

            // Mode 2: GsWavetableSynth -> switches to GS synth and sends MIDI Ch 9 notes
            harness.ViewModel.SelectedOutputMode = MidiOutputMode.GsWavetableSynth;
            Assert.Equal("Microsoft GS Wavetable Synth", harness.DeviceManager.CurrentOutputDevice?.Name);
            int gsMsgsBefore = harness.FakeOutput.SentMessages.Count;
            harness.Clock.AdvanceMs(600.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.Contains(harness.FakeOutput.SentMessages.Skip(gsMsgsBefore), m => m.Channel == 9 && (m.Data1 == 76 || m.Data1 == 77));
            Assert.Equal(0, harness.ClickPlayer.PlayCount);

            // Mode 3: None -> invokes WinMM PCM WAV click player
            harness.ViewModel.SelectedOutputMode = MidiOutputMode.None;
            harness.Clock.AdvanceMs(600.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.True(harness.ClickPlayer.PlayCount > 0);

            // Render PracticeView at 1280x720 in Dark mode and verify Skia pixels are non-empty
            harness.ViewModel.SelectedTheme = "Dark";
            Dispatcher.UIThread.RunJobs();
            using WriteableBitmap? practiceFrame = window.CaptureRenderedFrame();
            Assert.NotNull(practiceFrame);
            Assert.True(FrameHasMultipleColors(practiceFrame));

            // Stop sends AllNotesOff
            int allNotesOffBefore = harness.FakeOutput.SendAllNotesOffCount;
            harness.ViewModel.SelectedOutputMode = MidiOutputMode.PianoMidiOut;
            harness.ViewModel.Practice.StopCommand.Execute(null);
            Assert.True(harness.FakeOutput.SendAllNotesOffCount > allNotesOffBefore);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void MainWindow_PortBusyState_ShowsFriendlyMessageAndRetryRecovers()
    {
        using var harness = CreateHarness(withOutputDevices: true, portBusyInitially: true);
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            Assert.True(harness.ViewModel.IsPortBusy);
            Assert.Contains("already in use", harness.ViewModel.PortBusyMessage, StringComparison.OrdinalIgnoreCase);

            harness.FakeInput.NextOpenPortBusy = false;
            harness.ViewModel.RetryMidiConnectionCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.False(harness.ViewModel.IsPortBusy);
            Assert.True(harness.ViewModel.IsMidiInputConnected);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1280, 720)]
    [InlineData(1024, 640)]
    public void MainWindow_HeaderBar_ZeroOverlapAndZeroClipping_WithLongDevicePortBusyAndOutputWarning(
        double width,
        double height)
    {
        using var harness = CreateHarness(withOutputDevices: false, portBusyInitially: false);
        harness.FakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10 Digital Piano USB MIDI Interface", true));
        harness.FakeInput.NextOpenPortBusy = true;
        // Selecting GsWavetableSynth when no output device exists triggers HasOutputWarning ("!")
        harness.DeviceManager.RefreshDevices();
        harness.DeviceManager.SetOutputMode(MidiOutputMode.GsWavetableSynth);

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = width,
            Height = height
        };
        window.Show();

        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(harness.ViewModel.IsPortBusy);
            Assert.True(harness.ViewModel.HasOutputWarning);

            string[] headerControlNames =
            [
                "NavLibraryButton",
                "NavPracticeButton",
                "InputDeviceComboBox",
                "InputBadgeBorder",
                "RetryMidiButton",
                "OutputModeComboBox",
                "OutputWarningBorder",
                "PcPianoToggleButton",
                "ThemeComboBox",
                "HelpButton"
            ];

            var rects = new List<(string Name, Rect Bounds)>();
            foreach (string name in headerControlNames)
            {
                Control? control = window.FindControl<Control>(name);
                Assert.NotNull(control);
                if (!control!.IsVisible)
                {
                    continue;
                }

                Point? origin = control.TranslatePoint(new Point(0, 0), window);
                Assert.NotNull(origin);
                var rect = new Rect(origin!.Value, control.Bounds.Size);

                Assert.True(rect.Width > 0 && rect.Height > 0, $"{name} had zero bounds at {width}x{height}.");
                Assert.True(rect.Left >= -0.5 && rect.Right <= width + 0.5,
                    $"{name} clipped outside [0, {width}]: {rect}.");
                rects.Add((name, rect));
            }

            for (int i = 0; i < rects.Count; i++)
            {
                for (int j = i + 1; j < rects.Count; j++)
                {
                    Rect overlap = rects[i].Bounds.Intersect(rects[j].Bounds);
                    bool hasOverlap = overlap.Width > 0.5 && overlap.Height > 0.5;
                    Assert.False(hasOverlap,
                        $"Header controls {rects[i].Name} ({rects[i].Bounds}) and {rects[j].Name} ({rects[j].Bounds}) overlap by {overlap} at {width}x{height}.");
                }
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void MainWindow_HeaderBar_ZeroOverlapAndZeroClipping_WithLongConnectedDeviceName()
    {
        using var harness = CreateHarness(withOutputDevices: false, portBusyInitially: false);
        harness.FakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10 Digital Piano USB MIDI Interface", true));
        harness.FakeOutput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10 Digital Piano USB MIDI Interface", true));
        harness.DeviceManager.RefreshDevices();

        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(harness.ViewModel.IsMidiInputConnected);
            Assert.Contains("Roland FP-10 Digital Piano USB MIDI Interface", harness.ViewModel.InputBadgeText);

            var badge = window.FindControl<Border>("InputBadgeBorder");
            var outputCombo = window.FindControl<ComboBox>("OutputModeComboBox");
            var pcPiano = window.FindControl<Button>("PcPianoToggleButton");
            Assert.NotNull(badge);
            Assert.NotNull(outputCombo);
            Assert.NotNull(pcPiano);

            Rect badgeRect = new(badge!.TranslatePoint(new Point(0, 0), window)!.Value, badge.Bounds.Size);
            Rect outputRect = new(outputCombo!.TranslatePoint(new Point(0, 0), window)!.Value, outputCombo.Bounds.Size);
            Rect pcRect = new(pcPiano!.TranslatePoint(new Point(0, 0), window)!.Value, pcPiano.Bounds.Size);

            Assert.True(badgeRect.Right <= 1280.5 && outputRect.Right <= 1280.5 && pcRect.Right <= 1280.5);
            Assert.False(badgeRect.Intersect(outputRect).Width > 0.5 && badgeRect.Intersect(outputRect).Height > 0.5);
            Assert.False(outputRect.Intersect(pcRect).Width > 0.5 && outputRect.Intersect(pcRect).Height > 0.5);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ShortcutsHelpOverlay_At1280x720_FitsAllTextWithoutClipping_AndHasColumnGap()
    {
        using var harness = CreateHarness();
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            harness.ViewModel.IsHelpOverlayOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var overlay = window.FindControl<UserControl>("HelpOverlay");
            Assert.NotNull(overlay);
            var card = overlay!.FindControl<Border>("HelpOverlayCard");
            var practiceGrid = overlay.FindControl<Grid>("PracticeShortcutsGrid");
            var pcGrid = overlay.FindControl<Grid>("PcPianoShortcutsGrid");
            Assert.NotNull(card);
            Assert.NotNull(practiceGrid);
            Assert.NotNull(pcGrid);

            Rect cardRect = new(card!.TranslatePoint(new Point(0, 0), window)!.Value, card.Bounds.Size);
            Assert.True(cardRect.Left >= 0 && cardRect.Right <= 1280.0);

            foreach (Grid grid in new[] { practiceGrid!, pcGrid! })
            {
                var rowBlocks = grid.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .GroupBy(Grid.GetRow);

                foreach (IGrouping<int, TextBlock> row in rowBlocks)
                {
                    TextBlock? keyBlock = row.FirstOrDefault(tb => Grid.GetColumn(tb) == 0);
                    TextBlock? descBlock = row.FirstOrDefault(tb => Grid.GetColumn(tb) == 1);
                    Assert.NotNull(keyBlock);
                    Assert.NotNull(descBlock);

                    Assert.Equal(TextWrapping.Wrap, descBlock!.TextWrapping);

                    Point keyPos = keyBlock!.TranslatePoint(new Point(0, 0), grid)!.Value;
                    Point descPos = descBlock.TranslatePoint(new Point(0, 0), grid)!.Value;
                    double gap = descPos.X - (keyPos.X + keyBlock.Bounds.Width);
                    Assert.True(gap > 0.5, $"Row {row.Key} in {grid.Name} had insufficient column gap: {gap:F2} px.");

                    // Ensure TextLayout width fits inside allocated column bounds (no horizontal clipping)
                    Assert.True(descBlock.TextLayout.WidthIncludingTrailingWhitespace <= descBlock.Bounds.Width + 1.0,
                        $"Description '{descBlock.Text}' overflowed bounds ({descBlock.TextLayout.WidthIncludingTrailingWhitespace:F1} > {descBlock.Bounds.Width:F1}).");
                    Assert.True(descBlock.TextLayout.Height <= descBlock.Bounds.Height + 1.0,
                        $"Description '{descBlock.Text}' clipped vertically.");
                }
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void MainViewModel_StatusText_UpdatesLibrarySongCount_OnImportAndRemove()
    {
        using var harness = CreateHarness();
        Assert.Contains("Library songs: 0", harness.ViewModel.StatusText);

        string sample1 = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        string sample2 = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");

        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([sample1]));
        Assert.Contains("Library songs: 1", harness.ViewModel.StatusText);

        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([sample2]));
        Assert.Contains("Library songs: 2", harness.ViewModel.StatusText);

        harness.ViewModel.Library.RemoveSelectedSongCommand.Execute(null);
        Assert.Contains("Library songs: 1", harness.ViewModel.StatusText);
    }

    [AvaloniaFact]
    public async Task LibraryView_BannerStyling_DistinguishesErrorFromSuccess()
    {
        using var harness = CreateHarness();
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            string validPath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
            string corruptPath = Path.Combine(_scratchRoot, "corrupt_banner.mid");
            await File.WriteAllTextAsync(corruptPath, "NOT_MIDI");

            var libraryView = window.FindControl<UserControl>("LibraryWorkspace");
            Assert.NotNull(libraryView);
            var bannerBorder = libraryView!.FindControl<Border>("LibraryBannerBorder");
            Assert.NotNull(bannerBorder);

            // Success import -> non-error styling (green/teal, NOT red)
            Assert.Equal(1, harness.ViewModel.Library.ImportFiles([validPath]));
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness.ViewModel.Library.HasBanner);
            Assert.False(harness.ViewModel.Library.IsBannerError);
            Assert.DoesNotContain("error", bannerBorder!.Classes);
            Color successBorderColor = ((ISolidColorBrush)bannerBorder.BorderBrush!).Color;

            // Error import -> error styling (red)
            Assert.Equal(0, harness.ViewModel.Library.ImportFiles([corruptPath]));
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness.ViewModel.Library.HasBanner);
            Assert.True(harness.ViewModel.Library.IsBannerError);
            Assert.Contains("error", bannerBorder.Classes);
            Color errorBorderColor = ((ISolidColorBrush)bannerBorder.BorderBrush!).Color;

            Assert.NotEqual(successBorderColor, errorBorderColor);
            Assert.Equal(Color.Parse("#CC10B981"), successBorderColor);
            Assert.Equal(Color.Parse("#CCEF4444"), errorBorderColor);

            // Non-error warning state -> amber styling
            harness.ViewModel.Library.IsBannerError = false;
            harness.ViewModel.Library.IsBannerWarning = true;
            Dispatcher.UIThread.RunJobs();
            Color warningBorderColor = ((ISolidColorBrush)bannerBorder.BorderBrush!).Color;
            Assert.Equal(Color.Parse("#CCF59E0B"), warningBorderColor);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void MainViewModel_HandleKeyUp_WhenKeyboardPianoDisabled_ReturnsFalseAndDoesNotWake()
    {
        using var harness = CreateHarness();
        int wakeCount = 0;
        harness.ViewModel.WakeRequested += () => wakeCount++;

        harness.ViewModel.IsKeyboardPianoEnabled = false;
        wakeCount = 0;

        Assert.False(harness.ViewModel.HandleKeyUp(Key.W, isTextInputFocused: false));
        Assert.False(harness.ViewModel.HandleKeyUp(Key.R, isTextInputFocused: false));
        Assert.False(harness.ViewModel.HandleKeyUp(Key.H, isTextInputFocused: false));
        Assert.False(harness.ViewModel.HandleKeyUp(Key.Oem5, isTextInputFocused: false));
        Assert.Equal(0, wakeCount);
    }

    [AvaloniaFact]
    public void MainWindow_KeyUpWhileTextInputFocused_AndOpeningHelpOverlay_ReleaseHeldPcPianoKeysAndSustain()
    {
        using var harness = CreateHarness();
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            string twoHandPath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
            Assert.Equal(1, harness.ViewModel.Library.ImportFiles([twoHandPath]));
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            harness.ViewModel.IsKeyboardPianoEnabled = true;

            // 1. Hold Q (C4 = 60) and Oem5 (Sustain), then focus NumericUpDown (LoopStartInput) before releasing
            window.KeyPress(Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
            window.KeyPress(Key.Oem5, RawInputModifiers.None, PhysicalKey.Backslash, "\\");
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[60]);
            Assert.True(harness.Engine.Snapshot.IsSustainPressed);
            Assert.True(harness.ViewModel.ShouldContinueRendering());

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace");
            Assert.NotNull(practiceView);
            var loopStartInput = practiceView!.FindControl<NumericUpDown>("LoopStartInput");
            Assert.NotNull(loopStartInput);
            loopStartInput!.Focus();
            Dispatcher.UIThread.RunJobs();

            // KeyUp while NumericUpDown is focused must NOT mark e.Handled=true, yet MUST release note 60 and sustain
            Assert.False(harness.ViewModel.HandleKeyUp(Key.Q, isTextInputFocused: true));
            Assert.False(harness.ViewModel.HandleKeyUp(Key.Oem5, isTextInputFocused: true));
            harness.Clock.AdvanceMs(300.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.False(harness.Engine.Snapshot.ActiveInputKeys[60]);
            Assert.False(harness.Engine.Snapshot.IsSustainPressed);
            Assert.False(harness.ViewModel.ShouldContinueRendering());

            // Also verify real window KeyRelease routing while focused
            window.Focus();
            Dispatcher.UIThread.RunJobs();
            window.KeyPress(Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[60]);

            loopStartInput.Focus();
            Dispatcher.UIThread.RunJobs();
            window.KeyRelease(Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
            harness.Clock.AdvanceMs(300.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.False(harness.Engine.Snapshot.ActiveInputKeys[60]);
            Assert.False(harness.ViewModel.ShouldContinueRendering());

            // 2. Hold Q, then open HelpOverlay -> OnIsHelpOverlayOpenChanged immediately releases held keys
            window.Focus();
            Dispatcher.UIThread.RunJobs();
            window.KeyPress(Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[60]);

            harness.ViewModel.IsHelpOverlayOpen = true;
            harness.Clock.AdvanceMs(300.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.False(harness.Engine.Snapshot.ActiveInputKeys[60]);
            Assert.False(harness.ViewModel.ShouldContinueRendering());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void MainWindow_OpenComboBoxDropdown_SuppressesSpacePlayback_AndKeyUpReleasesHeldKeysWithoutHandling()
    {
        using var harness = CreateHarness();
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            string twoHandPath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
            Assert.Equal(1, harness.ViewModel.Library.ImportFiles([twoHandPath]));
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.CountInEnabled = false;
            harness.ViewModel.IsKeyboardPianoEnabled = true;
            Dispatcher.UIThread.RunJobs();

            // Hold Q (C4 = 60) before opening ComboBox dropdown
            window.Focus();
            Dispatcher.UIThread.RunJobs();
            window.KeyPress(Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[60]);

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace");
            Assert.NotNull(practiceView);
            var modeComboBox = practiceView!.FindControl<ComboBox>("ModeComboBox");
            Assert.NotNull(modeComboBox);

            modeComboBox!.Focus();
            modeComboBox.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();

            IInputElement? focusedWhenOpen = window.FocusManager?.GetFocusedElement();
            Assert.True(KeyboardInputRouter.IsTextInputFocused(focusedWhenOpen));

            // Releasing Q while ComboBox dropdown / ComboBoxItem is focused must NOT mark KeyUp Handled,
            // yet must still release held note 60.
            var keyUpArgs = new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = Avalonia.Input.InputElement.KeyUpEvent,
                Key = Key.Q,
                PhysicalKey = PhysicalKey.Q,
                Source = focusedWhenOpen
            };
            window.RaiseEvent(keyUpArgs);
            Assert.False(keyUpArgs.Handled);
            harness.Clock.AdvanceMs(300.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.False(harness.Engine.Snapshot.ActiveInputKeys[60]);

            // Pressing Space while ComboBox dropdown / ComboBoxItem is focused must NOT toggle playback
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(PracticeState.Stopped, harness.Engine.Snapshot.State);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void UsbMidiDisconnectAndDeviceSwitch_WhileKeysAndSustainHeld_ClearsSnapshotAndStopsRendering()
    {
        using var harness = CreateHarness(withOutputDevices: true);
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            string scalePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
            Assert.Equal(1, harness.ViewModel.Library.ImportFiles([scalePath]));
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            // Clean baseline render when stopped and idle (before any keys are pressed)
            harness.Clock.AdvanceMs(500.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Dispatcher.UIThread.RunJobs();
            Assert.False(harness.ViewModel.ShouldContinueRendering());

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var fallingCanvas = practiceView.FindControl<Stavefall.App.Controls.FallingNotesControl>("FallingNotesCanvas")!;
            Point? canvasOrigin = fallingCanvas.TranslatePoint(new Point(0, 0), window);
            Assert.NotNull(canvasOrigin);
            var canvasRegion = new PixelRect(
                (int)Math.Ceiling(canvasOrigin!.Value.X),
                (int)Math.Ceiling(canvasOrigin.Value.Y),
                Math.Max(1, (int)Math.Floor(fallingCanvas.Bounds.Width)),
                Math.Max(1, (int)Math.Floor(fallingCanvas.Bounds.Height)));

            using WriteableBitmap? baselineFrame = window.CaptureRenderedFrame();
            Assert.NotNull(baselineFrame);

            // 1. Connected & Stopped: holding NoteOn(60) + CC64 sustain keeps key lit and render loop active
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0xB0, MidiInputEvent.SustainControllerNumber, 127, MidiEventKind.Sustain));
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[60]);
            Assert.True(harness.Engine.Snapshot.IsSustainPressed);
            Assert.True(harness.ViewModel.ShouldContinueRendering());

            using WriteableBitmap? heldFrame = window.CaptureRenderedFrame();
            Assert.NotNull(heldFrame);
            Assert.True(CountDifferingPixelsInRegion(baselineFrame!, heldFrame!, canvasRegion) > 1000);

            // Still connected and stopped across subsequent frames -> key MUST remain lit
            harness.Clock.AdvanceMs(50.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[60]);
            Assert.True(harness.ViewModel.ShouldContinueRendering());

            // 2. USB unplug while Playing (and without calling Stop first) clears held keys immediately
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);

            harness.FakeInput.Devices.Clear();
            harness.DeviceManager.RefreshDevices();
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.False(harness.ViewModel.IsMidiInputConnected);
            Assert.False(harness.Engine.Snapshot.IsSustainPressed);
            Assert.False(harness.Engine.Snapshot.ActiveInputKeys[60]);

            // Stop and decay flashes -> ShouldContinueRendering returns false and FallingNotes has no stuck key pixels
            harness.ViewModel.Practice.StopCommand.Execute(null);
            harness.Clock.AdvanceMs(500.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Dispatcher.UIThread.RunJobs();
            Assert.False(harness.ViewModel.ShouldContinueRendering());

            using WriteableBitmap? afterUnplugFrame = window.CaptureRenderedFrame();
            Assert.NotNull(afterUnplugFrame);
            Assert.Equal(0, CountDifferingPixelsInRegion(baselineFrame!, afterUnplugFrame!, canvasRegion));

            // 3. Reconnect with two devices and switch input device while key 64 + sustain are held
            harness.FakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
            harness.FakeInput.Devices.Add(new MidiDeviceInfo(1, "Secondary USB MIDI", false));
            harness.DeviceManager.RefreshDevices();
            Assert.True(harness.ViewModel.IsMidiInputConnected);

            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 64, 100, MidiEventKind.NoteOn));
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0xB0, MidiInputEvent.SustainControllerNumber, 127, MidiEventKind.Sustain));
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[64]);
            Assert.True(harness.Engine.Snapshot.IsSustainPressed);

            Assert.True(harness.DeviceManager.SelectInputDevice(1, out string? switchError));
            Assert.Null(switchError);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.False(harness.Engine.Snapshot.ActiveInputKeys[64]);
            Assert.False(harness.Engine.Snapshot.IsSustainPressed);
            Assert.False(harness.ViewModel.ShouldContinueRendering());

            // 4. Disconnect while PC Piano is enabled -> QWERTY fallback keys continue working normally
            harness.ViewModel.IsKeyboardPianoEnabled = true;
            harness.DeviceManager.DisconnectInput();
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);

            window.KeyPress(Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[60]);

            window.KeyRelease(Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
            harness.Clock.AdvanceMs(500.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.False(harness.Engine.Snapshot.ActiveInputKeys[60]);
            Assert.False(harness.ViewModel.ShouldContinueRendering());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void MainViewModel_SustainHeldWhenHelpOverlayOpens_CanBeReleasedWithoutStuckSustain()
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        harness.ViewModel.Practice.LoadSong(song);
        harness.ViewModel.NavigateToPractice();
        harness.ViewModel.IsKeyboardPianoEnabled = true;

        // Hold sustain via Key.Oem5 while practicing.
        Assert.True(harness.ViewModel.HandleKeyDown(Key.Oem5, KeyModifiers.None, isTextInputFocused: false));
        harness.ViewModel.StepFrame(harness.Clock.NowTicks);
        Assert.True(harness.Engine.Snapshot.IsSustainPressed);

        // Open Help Overlay mid-hold, then release Key.Oem5.
        harness.ViewModel.ToggleHelpOverlayCommand.Execute(null);
        Assert.True(harness.ViewModel.IsHelpOverlayOpen);

        harness.ViewModel.HandleKeyUp(Key.Oem5, isTextInputFocused: false);
        harness.ViewModel.StepFrame(harness.Clock.NowTicks);
        Assert.False(harness.Engine.Snapshot.IsSustainPressed);
    }

    private static int CountDifferingPixelsInRegion(WriteableBitmap a, WriteableBitmap b, PixelRect region)
    {
        using ILockedFramebuffer fbA = a.Lock();
        using ILockedFramebuffer fbB = b.Lock();
        int width = Math.Min(fbA.Size.Width, fbB.Size.Width);
        int height = Math.Min(fbA.Size.Height, fbB.Size.Height);
        int byteCountA = fbA.RowBytes * fbA.Size.Height;
        int byteCountB = fbB.RowBytes * fbB.Size.Height;
        byte[] bufA = new byte[byteCountA];
        byte[] bufB = new byte[byteCountB];
        Marshal.Copy(fbA.Address, bufA, 0, byteCountA);
        Marshal.Copy(fbB.Address, bufB, 0, byteCountB);

        int xStart = Math.Clamp(region.X, 0, width);
        int xEnd = Math.Clamp(region.Right, 0, width);
        int yStart = Math.Clamp(region.Y, 0, height);
        int yEnd = Math.Clamp(region.Bottom, 0, height);

        int diffs = 0;
        for (int y = yStart; y < yEnd; y++)
        {
            int rowA = y * fbA.RowBytes;
            int rowB = y * fbB.RowBytes;
            for (int x = xStart; x < xEnd; x++)
            {
                int offA = rowA + x * 4;
                int offB = rowB + x * 4;
                if (BitConverter.ToUInt32(bufA, offA) != BitConverter.ToUInt32(bufB, offB))
                {
                    diffs++;
                }
            }
        }

        return diffs;
    }

    private TestHarness CreateHarness(bool withOutputDevices = false, bool portBusyInitially = false)
    {
        var clock = new FakePracticeClock();
        var settingsStore = new SettingsStore(_settingsDir);
        var libraryService = new LibraryService(_libraryDir);
        var runHistoryStore = new RunHistoryStore(_historyDir, libraryService);

        var fakeInput = new FakeMidiInput();
        var fakeOutput = new FakeMidiOutput();
        if (withOutputDevices)
        {
            fakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
            fakeInput.NextOpenPortBusy = portBusyInitially;
            fakeOutput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
            fakeOutput.Devices.Add(new MidiDeviceInfo(1, "Microsoft GS Wavetable Synth", false));
        }

        var deviceManager = new MidiDeviceManager(
            fakeInput,
            fakeOutput,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: true);

        TestSettings.UseFullToolbarPlayAlong(settingsStore);
        var engine = new PracticeEngine(
            clock: clock,
            inputQueue: deviceManager.InputQueue,
            midiOutput: deviceManager.OutputMode == MidiOutputMode.None ? null : deviceManager.Output,
            settings: settingsStore.Load(),
            runHistoryStore: runHistoryStore,
            libraryService: libraryService);

        var keyboardMapper = new KeyboardMidiMapper(clock);
        var clickPlayer = new RecordingMetronomeClickPlayer();

        var vm = new MainViewModel(
            libraryService,
            settingsStore,
            runHistoryStore,
            deviceManager,
            engine,
            clock,
            keyboardMapper,
            clickPlayer);

        return new TestHarness(clock, settingsStore, libraryService, fakeInput, fakeOutput, deviceManager, engine, clickPlayer, vm);
    }

    private static bool FrameHasMultipleColors(WriteableBitmap bitmap)
    {
        using ILockedFramebuffer fb = bitmap.Lock();
        int byteCount = fb.RowBytes * fb.Size.Height;
        byte[] buffer = new byte[byteCount];
        Marshal.Copy(fb.Address, buffer, 0, byteCount);

        if (buffer.Length < 8)
        {
            return false;
        }

        uint first = BitConverter.ToUInt32(buffer, 0);
        for (int i = 4; i + 4 <= buffer.Length; i += 256)
        {
            if (BitConverter.ToUInt32(buffer, i) != first)
            {
                return true;
            }
        }

        return false;
    }

    private sealed class RecordingMetronomeClickPlayer : IMetronomeClickPlayer
    {
        public int PlayCount
        {
            get; private set;
        }

        public void PlayClick(bool isDownbeat) => PlayCount++;

        public void Dispose()
        {
        }
    }

    private sealed class TestHarness : IDisposable
    {
        public TestHarness(
            FakePracticeClock clock,
            SettingsStore settingsStore,
            LibraryService libraryService,
            FakeMidiInput fakeInput,
            FakeMidiOutput fakeOutput,
            MidiDeviceManager deviceManager,
            PracticeEngine engine,
            RecordingMetronomeClickPlayer clickPlayer,
            MainViewModel viewModel)
        {
            Clock = clock;
            SettingsStore = settingsStore;
            LibraryService = libraryService;
            FakeInput = fakeInput;
            FakeOutput = fakeOutput;
            DeviceManager = deviceManager;
            Engine = engine;
            ClickPlayer = clickPlayer;
            ViewModel = viewModel;
        }

        public FakePracticeClock Clock
        {
            get;
        }
        public SettingsStore SettingsStore
        {
            get;
        }
        public LibraryService LibraryService
        {
            get;
        }
        public FakeMidiInput FakeInput
        {
            get;
        }
        public FakeMidiOutput FakeOutput
        {
            get;
        }
        public MidiDeviceManager DeviceManager
        {
            get;
        }
        public PracticeEngine Engine
        {
            get;
        }
        public RecordingMetronomeClickPlayer ClickPlayer
        {
            get;
        }
        public MainViewModel ViewModel
        {
            get;
        }

        public void Dispose()
        {
            ViewModel.Dispose();
            DeviceManager.Dispose();
            ClickPlayer.Dispose();
        }
    }
}
