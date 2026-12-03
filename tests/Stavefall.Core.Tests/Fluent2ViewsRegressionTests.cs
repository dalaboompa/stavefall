using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.Input;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class Fluent2ViewsRegressionTests : IDisposable
{
    private readonly string _scratchRoot;
    private readonly string _libraryDir;
    private readonly string _settingsDir;
    private readonly string _historyDir;

    public Fluent2ViewsRegressionTests()
    {
        _scratchRoot = Path.Combine(AppContext.BaseDirectory, "test_scratch_m4_views", Guid.NewGuid().ToString("N"));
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
    public async Task LibraryView_At1024x640_TitleNotClipped_BannerIconMatchesSeverity_AndDragDropOverlayToggles()
    {
        using var harness = CreateHarness();
        string sampleSrc = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        string longSongPath = Path.Combine(_scratchRoot, "A Very Long Classical Piano Etude For Narrow Layout Testing.mid");
        File.Copy(sampleSrc, longSongPath);
        string corruptPath = Path.Combine(_scratchRoot, "corrupt_banner_check.mid");
        await File.WriteAllTextAsync(corruptPath, "NOT_MIDI");
        string dropSongPath = Path.Combine(_scratchRoot, "Dropped_Etude.mid");
        File.Copy(sampleSrc, dropSongPath);

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = 1024,
            Height = 640
        };
        window.Show();

        try
        {
            Assert.Equal(1, harness.ViewModel.Library.ImportFiles([longSongPath]));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var libraryView = window.FindControl<UserControl>("LibraryWorkspace")!;
            var bannerBorder = libraryView.FindControl<Border>("LibraryBannerBorder")!;
            var bannerIcon = libraryView.FindControl<PathIcon>("LibraryBannerIcon")!;
            var dragOverlay = libraryView.FindControl<Border>("DragDropOverlayBorder")!;

            // 1. Title width & LastPracticedText FontSize at 1024x640
            LibrarySongItemViewModel item = harness.ViewModel.Library.Songs[0];
            ListBox songListBox = libraryView.GetVisualDescendants().OfType<ListBox>().First();
            TextBlock? titleBlock = songListBox.GetVisualDescendants()
                .OfType<TextBlock>()
                .FirstOrDefault(tb => string.Equals(tb.Text, item.Title, StringComparison.Ordinal));
            Assert.NotNull(titleBlock);
            Assert.True(titleBlock!.Bounds.Width >= 120.0, $"Expected Title width >= 120px, got {titleBlock.Bounds.Width:F1}");

            TextBlock? lastPracticedBlock = libraryView.GetVisualDescendants()
                .OfType<TextBlock>()
                .FirstOrDefault(tb => string.Equals(tb.Name, "LastPracticedText", StringComparison.Ordinal)
                    || string.Equals(tb.Text, item.LastPracticedText, StringComparison.Ordinal));
            Assert.NotNull(lastPracticedBlock);
            Assert.True(lastPracticedBlock!.FontSize >= 12.0);

            // 2. Banner icon & border match severity
            Geometry checkCircleGeo = GetGeometry("IconCheckCircle");
            Geometry warningGeo = GetGeometry("IconWarning");

            Assert.Equal(Color.Parse("#CC10B981"), Assert.IsAssignableFrom<ISolidColorBrush>(bannerBorder.BorderBrush).Color);
            Assert.Equal(checkCircleGeo, bannerIcon.Data);
            AssertBrushMatchesResource(bannerIcon.Foreground, "FluentSuccessTextBrush", ThemeVariant.Light);

            harness.ViewModel.Library.IsBannerError = false;
            harness.ViewModel.Library.IsBannerWarning = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Color.Parse("#CCF59E0B"), Assert.IsAssignableFrom<ISolidColorBrush>(bannerBorder.BorderBrush).Color);
            Assert.Equal(warningGeo, bannerIcon.Data);
            AssertBrushMatchesResource(bannerIcon.Foreground, "FluentWarningTextBrush", ThemeVariant.Light);

            Assert.Equal(0, harness.ViewModel.Library.ImportFiles([corruptPath]));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Color.Parse("#CCEF4444"), Assert.IsAssignableFrom<ISolidColorBrush>(bannerBorder.BorderBrush).Color);
            Assert.Equal(warningGeo, bannerIcon.Data);
            AssertBrushMatchesResource(bannerIcon.Foreground, "FluentDangerTextBrush", ThemeVariant.Light);

            // 3. Drag-over overlay toggles on DragEnter/DragOver, DragLeave, and Drop
            Assert.False(dragOverlay.IsVisible);
            var dataTransfer = new DataTransfer();
            IStorageFile? storageFile = await window.StorageProvider.TryGetFileFromPathAsync(dropSongPath);
            Assert.NotNull(storageFile);
            dataTransfer.Add(DataTransferItem.CreateFile(storageFile!));

            Point insidePt = new(400, 300);
            Point outsidePt = new(-10, -10);
            window.DragDrop(insidePt, RawDragEventType.DragEnter, dataTransfer, DragDropEffects.Copy, RawInputModifiers.None);
            window.DragDrop(insidePt, RawDragEventType.DragOver, dataTransfer, DragDropEffects.Copy, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(dragOverlay.IsVisible);

            window.DragDrop(outsidePt, RawDragEventType.DragLeave, dataTransfer, DragDropEffects.Copy, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.False(dragOverlay.IsVisible);

            int countBeforeDrop = harness.ViewModel.Library.Songs.Count;
            window.DragDrop(insidePt, RawDragEventType.DragEnter, dataTransfer, DragDropEffects.Copy, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(dragOverlay.IsVisible);

            window.DragDrop(insidePt, RawDragEventType.Drop, dataTransfer, DragDropEffects.Copy, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.False(dragOverlay.IsVisible);
            Assert.Equal(countBeforeDrop + 1, harness.ViewModel.Library.Songs.Count);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ProgressView_At1024x640_ColumnsAndKpiNotClipped_NonAutoHideScrollbar_AndZeroOverlap()
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));
        string songId = harness.ViewModel.Library.Songs[0].Id;

        DateTime baseUtc = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 14; i++)
        {
            harness.RunHistoryStore.RecordRun(new PracticeRunResult(
                $"prog-{i}", songId, "Chopin Nocturne Op. 9 No. 2 Extended Edition", baseUtc.AddMinutes(i * 5),
                PracticeMode.PlayAlong, PracticeHand.Both, false, 1, 4, 100,
                82.5 + (i % 15), 175, 120, 35, 12, 8, 4, 24, new Dictionary<int, int> { [2] = 3 }));
        }

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = 1024,
            Height = 640
        };
        window.Show();

        try
        {
            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var progressView = window.FindControl<UserControl>("ProgressWorkspace")!;
            TextBlock? avgAccHeader = progressView.GetVisualDescendants()
                .OfType<TextBlock>()
                .FirstOrDefault(tb => string.Equals(tb.Text, "AVERAGE ACCURACY", StringComparison.Ordinal));
            Assert.NotNull(avgAccHeader);
            Assert.True(
                avgAccHeader!.TextLayout.WidthIncludingTrailingWhitespace <= avgAccHeader.Bounds.Width + 0.5,
                $"AVERAGE ACCURACY clipped: {avgAccHeader.TextLayout.WidthIncludingTrailingWhitespace:F1} > {avgAccHeader.Bounds.Width:F1}");

            var headerGrid = progressView.FindControl<Grid>("ProgressHistoryHeaderGrid")!;
            TextBlock? songHeader = headerGrid.GetVisualDescendants()
                .OfType<TextBlock>()
                .FirstOrDefault(tb => string.Equals(tb.Text, "SONG", StringComparison.Ordinal));
            Assert.NotNull(songHeader);
            Assert.True(songHeader!.Bounds.Width >= 80.0, $"Expected SONG header width >= 80px, got {songHeader.Bounds.Width:F1}");
            Assert.True(songHeader.TextLayout.WidthIncludingTrailingWhitespace <= songHeader.Bounds.Width + 0.5);

            var listBox = progressView.FindControl<ListBox>("ProgressHistoryListBox")!;
            Assert.False(ScrollViewer.GetAllowAutoHide(listBox));

            ScrollViewer? sv = listBox.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            Assert.NotNull(sv);
            double scrollbarInset = sv!.Bounds.Width - sv.Viewport.Width;
            Assert.True(scrollbarInset >= 15.5, $"Expected scrollbarInset >= 15.5px, got {scrollbarInset:F1}");
            Assert.True(headerGrid.Margin.Right >= 31.5, $"Expected headerGrid right margin >= 31.5px, got {headerGrid.Margin.Right:F1}");

            ScrollBar? vbar = sv.GetVisualDescendants()
                .OfType<ScrollBar>()
                .FirstOrDefault(sb => sb.Orientation == Avalonia.Layout.Orientation.Vertical && sb.IsVisible);
            Assert.NotNull(vbar);
            Rect vbarRect = GetControlRectInWindow(vbar!, window);

            int checkedRows = 0;
            foreach (ProgressRunItemViewModel item in harness.ViewModel.Progress.RunHistoryItems)
            {
                TextBlock? detailsBlock = listBox.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .FirstOrDefault(tb => string.Equals(tb.Text, item.DetailsText, StringComparison.Ordinal));
                if (detailsBlock is null || !detailsBlock.IsEffectivelyVisible || detailsBlock.Bounds.Width <= 0)
                {
                    continue;
                }

                checkedRows++;
                Rect detailsRect = GetControlRectInWindow(detailsBlock, window);
                Assert.True(
                    detailsRect.Right <= vbarRect.Left + 0.5,
                    $"DetailsText overlapped vertical ScrollBar ({detailsRect.Right:F1} > {vbarRect.Left:F1}).");
                Assert.True(
                    detailsBlock.TextLayout.Height <= detailsBlock.Bounds.Height + 1.0,
                    $"DetailsText clipped vertically ({detailsBlock.TextLayout.Height:F1} > {detailsBlock.Bounds.Height:F1}).");
            }

            Assert.True(checkedRows > 0, "Expected at least one realized run history row.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ProgressView_NarrowInitialAndScrolledRows_SyncColumnsAfterTemplateMaterialization_AndResetOnWideRecycle()
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));
        string songId = harness.ViewModel.Library.Songs[0].Id;

        DateTime baseUtc = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 40; i++)
        {
            harness.RunHistoryStore.RecordRun(new PracticeRunResult(
                $"prog-narrow-{i}", songId, $"Etude {i}", baseUtc.AddMinutes(i * 5),
                PracticeMode.PlayAlong, PracticeHand.Both, false, 1, 4, 100,
                80.0 + (i % 15), 100, 80, 15, 5, 0, 0, 12, new Dictionary<int, int>()));
        }

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = 620,
            Height = 850
        };
        window.Show();

        try
        {
            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var progressView = window.FindControl<UserControl>("ProgressWorkspace")!;
            var headerGrid = progressView.FindControl<Grid>("ProgressHistoryHeaderGrid")!;
            var listBox = progressView.FindControl<ListBox>("ProgressHistoryListBox")!;
            ScrollViewer sv = listBox.GetVisualDescendants().OfType<ScrollViewer>().First();

            const string narrowCols = "76,1*,46,36,50,40,46,1.6*";
            const string wideCols = "104,1*,62,42,68,46,50,2*";

            Assert.Equal(narrowCols, headerGrid.ColumnDefinitions.ToString());
            AssertRealizedRowColumns(listBox, narrowCols);

            // Scroll to bottom while still narrow to realize brand-new containers.
            sv.Offset = new Vector(0, sv.Extent.Height);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            AssertRealizedRowColumns(listBox, narrowCols);

            // Resize to wide and scroll back to top so recycled narrow containers must reset.
            window.Width = 1200;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(wideCols, headerGrid.ColumnDefinitions.ToString());
            AssertRealizedRowColumns(listBox, wideCols);

            sv.Offset = new Vector(0, 0);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            AssertRealizedRowColumns(listBox, wideCols);

            // Resize back to narrow and verify recycled wide containers switch to narrow.
            window.Width = 620;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            AssertRealizedRowColumns(listBox, narrowCols);
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertRealizedRowColumns(ListBox listBox, string expectedColumns)
    {
        List<Control> realized = listBox.GetRealizedContainers().ToList();
        Assert.NotEmpty(realized);
        foreach (Control container in realized)
        {
            Grid? grid = container.FindDescendantOfType<Grid>();
            Assert.NotNull(grid);
            Assert.Equal(expectedColumns, grid!.ColumnDefinitions.ToString());
        }
    }

    [AvaloniaTheory]
    [InlineData(1024, 640)]
    [InlineData(1280, 720)]
    public void PracticeView_SustainToggleCausesZeroReflow_AndSpeedTrainerStartTempoSnapsTo5(double width, double height)
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = width,
            Height = height
        };
        window.Show();

        try
        {
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes
                .First(v => v.Mode == PracticeViewMode.SplitView);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var viewModeCombo = practiceView.FindControl<ComboBox>("ViewModeComboBox")!;
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;

            Rect viewModeBefore = GetControlRectInWindow(viewModeCombo, window);
            Rect sheetBefore = GetControlRectInWindow(sheetCanvas, window);
            Rect fallingBefore = GetControlRectInWindow(fallingCanvas, window);

            // Emit CC64=127 sustain on
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0xB0, MidiInputEvent.SustainControllerNumber, 127, MidiEventKind.Sustain));
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(harness.ViewModel.Practice.IsSustainPressed);

            AssertRectEqual(viewModeBefore, GetControlRectInWindow(viewModeCombo, window), "ViewModeComboBox on CC64=127");
            AssertRectEqual(sheetBefore, GetControlRectInWindow(sheetCanvas, window), "SheetMusicCanvas on CC64=127");
            AssertRectEqual(fallingBefore, GetControlRectInWindow(fallingCanvas, window), "FallingNotesCanvas on CC64=127");

            // Emit CC64=0 sustain off
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0xB0, MidiInputEvent.SustainControllerNumber, 0, MidiEventKind.Sustain));
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.False(harness.ViewModel.Practice.IsSustainPressed);

            AssertRectEqual(viewModeBefore, GetControlRectInWindow(viewModeCombo, window), "ViewModeComboBox on CC64=0");
            AssertRectEqual(sheetBefore, GetControlRectInWindow(sheetCanvas, window), "SheetMusicCanvas on CC64=0");
            AssertRectEqual(fallingBefore, GetControlRectInWindow(fallingCanvas, window), "FallingNotesCanvas on CC64=0");

            // SpeedTrainerStartTempo snaps 73 -> 75
            harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            var startInput = practiceView.FindControl<NumericUpDown>("SpeedTrainerStartInput")!;
            startInput.Value = 73m;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(75m, harness.ViewModel.Practice.SpeedTrainerStartTempo);
            Assert.Equal(75m, startInput.Value);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SettingsView_At1024x640_NoteNamesCheckBoxFits_OutputDeviceEnablement_AndSwatchChipActiveState()
    {
        using var harness = CreateHarness(withOutputDevices: true);
        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = 1024,
            Height = 640
        };
        window.Show();

        try
        {
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var settingsView = window.FindControl<UserControl>("SettingsWorkspace")!;
            var noteNamesCheckBox = settingsView.FindControl<CheckBox>("SettingsNoteNamesCheckBox")!;
            Rect checkBoxRect = GetControlRectInWindow(noteNamesCheckBox, window);
            Assert.True(checkBoxRect.Width > 0 && checkBoxRect.Height > 0);
            Assert.True(checkBoxRect.Right <= window.ClientSize.Width - 10.0,
                $"SettingsNoteNamesCheckBox overflowed window at 1024x640 ({checkBoxRect.Right:F1} > {window.ClientSize.Width - 10.0:F1}).");

            // Wrapped TextBlock inside CheckBox must fit within CheckBox bounds without horizontal clipping
            TextBlock? checkBoxText = noteNamesCheckBox.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault();
            Assert.NotNull(checkBoxText);
            Assert.Equal(TextWrapping.Wrap, checkBoxText!.TextWrapping);
            Assert.True(checkBoxText.Bounds.Right <= noteNamesCheckBox.Bounds.Width + 1.0,
                $"SettingsNoteNamesCheckBox label exceeded CheckBox width ({checkBoxText.Bounds.Right:F1} > {noteNamesCheckBox.Bounds.Width:F1}).");
            Assert.True(checkBoxText.TextLayout.Height <= checkBoxText.Bounds.Height + 1.0,
                $"SettingsNoteNamesCheckBox wrapped label clipped vertically ({checkBoxText.TextLayout.Height:F1} > {checkBoxText.Bounds.Height:F1}).");

            // Output device ComboBox enablement reflects output mode
            var outputDeviceCombo = settingsView.FindControl<ComboBox>("SettingsOutputDeviceComboBox")!;
            harness.ViewModel.Settings.SelectedOutputMode = MidiOutputMode.PianoMidiOut;
            Dispatcher.UIThread.RunJobs();
            Assert.True(outputDeviceCombo.IsEnabled);

            harness.ViewModel.Settings.SelectedOutputMode = MidiOutputMode.GsWavetableSynth;
            Dispatcher.UIThread.RunJobs();
            Assert.False(outputDeviceCombo.IsEnabled);

            harness.ViewModel.Settings.SelectedOutputMode = MidiOutputMode.None;
            Dispatcher.UIThread.RunJobs();
            Assert.False(outputDeviceCombo.IsEnabled);

            harness.ViewModel.Settings.SelectedOutputMode = MidiOutputMode.PianoMidiOut;
            Dispatcher.UIThread.RunJobs();
            Assert.True(outputDeviceCombo.IsEnabled);

            // Right hand swatch chips .active state
            List<Button> swatchChips = settingsView.GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.Classes.Contains("swatch-chip")
                    && b.DataContext is HandColorPresetItem)
                .ToList();
            Assert.True(swatchChips.Count >= 16);

            // First 8 belong to Right Hand presets
            List<Button> rightChips = swatchChips.Take(8).ToList();
            Assert.Single(rightChips, b => b.Classes.Contains("active"));
            Button? defaultRight = rightChips.FirstOrDefault(b =>
                string.Equals(((HandColorPresetItem)b.DataContext!).HexColor, "#2563EB", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(defaultRight);
            Assert.Contains("active", defaultRight!.Classes);

            harness.ViewModel.Settings.SelectRightHandPresetCommand.Execute("#7C3AED");
            Dispatcher.UIThread.RunJobs();
            Button? purpleRight = rightChips.FirstOrDefault(b =>
                string.Equals(((HandColorPresetItem)b.DataContext!).HexColor, "#7C3AED", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(purpleRight);
            Assert.Contains("active", purpleRight!.Classes);
            Assert.DoesNotContain("active", defaultRight.Classes);

            harness.ViewModel.Settings.RightHandColor = "#123456";
            Dispatcher.UIThread.RunJobs();
            Assert.All(rightChips, b => Assert.DoesNotContain("active", b.Classes));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ShortcutsHelpOverlay_HasGotItButton_TabCycle_AndScrollViewer()
    {
        using var harness = CreateHarness();
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            harness.ViewModel.IsHelpOverlayOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var helpOverlay = window.FindControl<UserControl>("HelpOverlay")!;
            var card = helpOverlay.FindControl<Border>("HelpOverlayCard")!;
            Assert.Equal(KeyboardNavigationMode.Cycle, KeyboardNavigation.GetTabNavigation(card));
            Assert.Equal(580.0, card.MaxHeight);

            ScrollViewer? sv = card.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            Assert.NotNull(sv);
            Assert.Equal(ScrollBarVisibility.Auto, sv!.VerticalScrollBarVisibility);

            var gotItBtn = helpOverlay.FindControl<Button>("GotItHelpOverlayButton")!;
            Assert.True(gotItBtn.IsEffectivelyVisible);
            Assert.True(gotItBtn.IsEffectivelyEnabled);
            gotItBtn.Command!.Execute(gotItBtn.CommandParameter);
            Dispatcher.UIThread.RunJobs();
            Assert.False(harness.ViewModel.IsHelpOverlayOpen);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void CalibrationDialog_IdleSuccessFailureAndReset_ApplyFluentSemanticBrushesInLightAndDark(string themeName)
    {
        using var harness = CreateHarness(withOutputDevices: true);
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            ThemeVariant tv = themeName == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
            harness.ViewModel.SelectedTheme = themeName;
            harness.ViewModel.OpenCalibrationCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var calOverlay = window.FindControl<UserControl>("CalibrationOverlay")!;
            var resultBorder = calOverlay.FindControl<Border>("CalibrationResultBorder")!;
            var resultOffsetText = calOverlay.FindControl<TextBlock>("CalibrationResultOffsetTextBlock")!;

            // Idle
            Assert.DoesNotContain("success", resultBorder.Classes);
            Assert.DoesNotContain("failure", resultBorder.Classes);
            AssertBrushMatchesResource(resultOffsetText.Foreground, "FluentAccentBrush", tv);

            // Success (4/4 matched taps)
            harness.ViewModel.Calibration.Start(bpm: 120.0, leadInBeats: 2, targetBeats: 4, minRequiredTaps: 4);
            long startTicks = harness.Clock.NowTicks;
            for (int beat = 0; beat < 6; beat++)
            {
                long beatTicks = startTicks + harness.Clock.MillisecondsToTicks(beat * 500.0);
                harness.Clock.NowTicks = beatTicks;
                harness.ViewModel.Calibration.StepCalibration();
                if (beat >= 2)
                {
                    long tapTicks = beatTicks + harness.Clock.MillisecondsToTicks(15.0);
                    harness.Clock.NowTicks = tapTicks;
                    harness.FakeInput.Emit(new MidiInputEvent(tapTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
                    harness.ViewModel.Calibration.StepCalibration();
                }
            }
            harness.Clock.NowTicks = startTicks + harness.Clock.MillisecondsToTicks(6 * 500.0);
            harness.ViewModel.Calibration.StepCalibration();
            Dispatcher.UIThread.RunJobs();

            Assert.True(harness.ViewModel.Calibration.IsResultSuccess);
            Assert.False(harness.ViewModel.Calibration.IsResultFailure);
            Assert.Contains("success", resultBorder.Classes);
            AssertBrushMatchesResource(resultBorder.Background, "FluentSuccessFillBrush", tv);
            AssertBrushMatchesResource(resultBorder.BorderBrush, "FluentSuccessBorderBrush", tv);
            AssertBrushMatchesResource(resultOffsetText.Foreground, "FluentSuccessTextBrush", tv);

            // Failure (only 1 tap)
            harness.ViewModel.Calibration.Start(bpm: 120.0, leadInBeats: 2, targetBeats: 4, minRequiredTaps: 4);
            long failStart = harness.Clock.NowTicks;
            harness.Clock.NowTicks = failStart + harness.Clock.MillisecondsToTicks(1000.0);
            harness.ViewModel.Calibration.StepCalibration();
            harness.ViewModel.Calibration.TapBeatCommand.Execute(null);
            harness.Clock.NowTicks = failStart + harness.Clock.MillisecondsToTicks(3500.0);
            harness.ViewModel.Calibration.StepCalibration();
            Dispatcher.UIThread.RunJobs();

            Assert.False(harness.ViewModel.Calibration.IsResultSuccess);
            Assert.True(harness.ViewModel.Calibration.IsResultFailure);
            Assert.Contains("failure", resultBorder.Classes);
            AssertBrushMatchesResource(resultBorder.Background, "FluentDangerFillBrush", tv);
            AssertBrushMatchesResource(resultBorder.BorderBrush, "FluentDangerBorderBrush", tv);
            AssertBrushMatchesResource(resultOffsetText.Foreground, "FluentDangerTextBrush", tv);

            // Reset back to Idle
            harness.ViewModel.Calibration.ResetSessionCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("success", resultBorder.Classes);
            Assert.DoesNotContain("failure", resultBorder.Classes);
            AssertBrushMatchesResource(resultOffsetText.Foreground, "FluentAccentBrush", tv);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void PostRunSummaryView_AccuracyTiers_ApplyHighMidLowSemanticBrushesInLightAndDark(string themeName)
    {
        using var harness = CreateHarness();
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            ThemeVariant tv = themeName == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
            harness.ViewModel.SelectedTheme = themeName;
            harness.ViewModel.IsPostRunSummaryOpen = true;
            Dispatcher.UIThread.RunJobs();

            var summaryOverlay = window.FindControl<UserControl>("PostRunSummaryOverlay")!;
            var badgeBorder = summaryOverlay.FindControl<Border>("SummaryTrophyBadgeBorder")!;
            var trophyIcon = summaryOverlay.FindControl<PathIcon>("SummaryTrophyIcon")!;
            var accBorder = summaryOverlay.FindControl<Border>("SummaryAccuracyCardBorder")!;
            var accText = summaryOverlay.FindControl<TextBlock>("SummaryAccuracyTextBlock")!;

            // High (>= 90%) -> Success
            harness.ViewModel.PostRunSummary.LoadResult(MakeRun(95.0));
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness.ViewModel.PostRunSummary.IsHighAccuracy);
            Assert.Contains("high", badgeBorder.Classes);
            Assert.Contains("high", accBorder.Classes);
            AssertBrushMatchesResource(badgeBorder.Background, "FluentSuccessFillBrush", tv);
            AssertBrushMatchesResource(badgeBorder.BorderBrush, "FluentSuccessBorderBrush", tv);
            AssertBrushMatchesResource(trophyIcon.Foreground, "FluentSuccessTextBrush", tv);
            AssertBrushMatchesResource(accBorder.Background, "FluentSuccessFillBrush", tv);
            AssertBrushMatchesResource(accBorder.BorderBrush, "FluentSuccessBorderBrush", tv);
            AssertBrushMatchesResource(accText.Foreground, "FluentSuccessTextBrush", tv);

            // Mid (75% <= acc < 90%) -> Warning
            harness.ViewModel.PostRunSummary.LoadResult(MakeRun(80.0));
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness.ViewModel.PostRunSummary.IsMidAccuracy);
            Assert.Contains("mid", badgeBorder.Classes);
            Assert.Contains("mid", accBorder.Classes);
            AssertBrushMatchesResource(badgeBorder.Background, "FluentWarningFillBrush", tv);
            AssertBrushMatchesResource(badgeBorder.BorderBrush, "FluentWarningBorderBrush", tv);
            AssertBrushMatchesResource(trophyIcon.Foreground, "FluentWarningTextBrush", tv);
            AssertBrushMatchesResource(accBorder.Background, "FluentWarningFillBrush", tv);
            AssertBrushMatchesResource(accBorder.BorderBrush, "FluentWarningBorderBrush", tv);
            AssertBrushMatchesResource(accText.Foreground, "FluentWarningTextBrush", tv);

            // Low (< 75%) -> Danger
            harness.ViewModel.PostRunSummary.LoadResult(MakeRun(40.0));
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness.ViewModel.PostRunSummary.IsLowAccuracy);
            Assert.Contains("low", badgeBorder.Classes);
            Assert.Contains("low", accBorder.Classes);
            AssertBrushMatchesResource(badgeBorder.Background, "FluentDangerFillBrush", tv);
            AssertBrushMatchesResource(badgeBorder.BorderBrush, "FluentDangerBorderBrush", tv);
            AssertBrushMatchesResource(trophyIcon.Foreground, "FluentDangerTextBrush", tv);
            AssertBrushMatchesResource(accBorder.Background, "FluentDangerFillBrush", tv);
            AssertBrushMatchesResource(accBorder.BorderBrush, "FluentDangerBorderBrush", tv);
            AssertBrushMatchesResource(accText.Foreground, "FluentDangerTextBrush", tv);
        }
        finally
        {
            window.Close();
        }
    }

    private static PracticeRunResult MakeRun(double accuracy)
        => new(
            "run-sum", "s-1", "Summary Tier Song", DateTime.UtcNow,
            PracticeMode.PlayAlong, PracticeHand.Both, false, 1, 4, 100,
            accuracy, 10, 8, 1, 0, 1, 0, 8, new Dictionary<int, int>());

    private static Geometry GetGeometry(string resourceKey)
    {
        App.App app = Assert.IsType<App.App>(Application.Current);
        Assert.True(app.TryGetResource(resourceKey, ThemeVariant.Light, out object? resource));
        return Assert.IsAssignableFrom<Geometry>(resource);
    }

    private static void AssertBrushMatchesResource(IBrush? actualBrush, string resourceKey, ThemeVariant tv)
    {
        App.App app = Assert.IsType<App.App>(Application.Current);
        Assert.True(app.TryGetResource(resourceKey, tv, out object? resource), $"Missing resource {resourceKey} in {tv}.");
        ISolidColorBrush expected = Assert.IsAssignableFrom<ISolidColorBrush>(resource);
        ISolidColorBrush actual = Assert.IsAssignableFrom<ISolidColorBrush>(actualBrush);
        Assert.Equal(expected.Color, actual.Color);
    }

    private static Rect GetControlRectInWindow(Control control, Window window)
    {
        Point? topLeft = control.TranslatePoint(new Point(0, 0), window);
        Assert.NotNull(topLeft);
        return new Rect(topLeft!.Value, control.Bounds.Size);
    }

    private static void AssertRectEqual(Rect expected, Rect actual, string label)
    {
        Assert.True(Math.Abs(expected.X - actual.X) <= 0.5, $"{label} X shifted: {expected.X:F2} -> {actual.X:F2}");
        Assert.True(Math.Abs(expected.Y - actual.Y) <= 0.5, $"{label} Y shifted: {expected.Y:F2} -> {actual.Y:F2}");
        Assert.True(Math.Abs(expected.Width - actual.Width) <= 0.5, $"{label} Width shifted: {expected.Width:F2} -> {actual.Width:F2}");
        Assert.True(Math.Abs(expected.Height - actual.Height) <= 0.5, $"{label} Height shifted: {expected.Height:F2} -> {actual.Height:F2}");
    }

    private TestHarness CreateHarness(bool withOutputDevices = false)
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

        return new TestHarness(clock, settingsStore, libraryService, runHistoryStore, fakeInput, fakeOutput, deviceManager, engine, clickPlayer, vm);
    }

    private sealed class RecordingMetronomeClickPlayer : IMetronomeClickPlayer
    {
        public void PlayClick(bool isDownbeat)
        {
        }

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
            RunHistoryStore runHistoryStore,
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
            RunHistoryStore = runHistoryStore;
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
        public RunHistoryStore RunHistoryStore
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
            FakeInput.Dispose();
            FakeOutput.Dispose();
        }
    }
}
