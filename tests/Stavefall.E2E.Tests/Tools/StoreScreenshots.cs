using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Stavefall.App;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tools;

/// <summary>
/// Generates the Microsoft Store screenshots (1920 x 1080: a 1280 x 720 window at 150 % scaling) from the real UI.
/// Does nothing unless STAVEFALL_STORE_SCREENSHOTS_DIR names an output folder. Run it on Windows so the
/// screenshots use Segoe UI Variable:
/// <code>
/// $env:STAVEFALL_STORE_SCREENSHOTS_DIR = "$PWD\artifacts\store-screenshots"
/// dotnet test tests\Stavefall.E2E.Tests -c Release --filter Category=StoreScreenshots
/// </code>
/// </summary>
public sealed class StoreScreenshots
{
    private const string OutputDirVariable = "STAVEFALL_STORE_SCREENSHOTS_DIR";
    private const double LogicalWidth = 1280, LogicalHeight = 720, Scale = 1.5;

    [AvaloniaFact]
    [Trait("Category", "StoreScreenshots")]
    public void GenerateStoreScreenshots()
    {
        string? outputDir = Environment.GetEnvironmentVariable(OutputDirVariable);
        if (string.IsNullOrWhiteSpace(outputDir))
        {
            return;
        }
        Directory.CreateDirectory(outputDir);

        // 1. Library: the eight starter songs, a few already practised.
        Shoot(outputDir, "01-library.png", "Light", PracticeMode.Wait, (h, w) =>
        {
            SeedHistory(h, h.LibraryService.GetAll().Take(3).ToList(), runsPerSong: 3);
            h.ViewModel.Library.RefreshSongs();
        });

        // 2. Falling notes mid-song in the dark theme, most notes hit.
        Shoot(outputDir, "02-falling-notes.png", "Dark", PracticeMode.PlayAlong, (h, w) =>
        {
            Open(h, "7. Prelude in C", PracticeViewMode.FallingNotes);
            h.ViewModel.Practice.FallSpeed = 0.7;
            PlayAlong(h, seconds: 8.0, skipEvery: 11);
        });

        // 3. Wait mode in split view: the left hand is held, the right-hand note is still to play.
        Shoot(outputDir, "03-wait-mode.png", "Light", PracticeMode.Wait, (h, w) =>
        {
            Open(h, "5. Minuet in G", PracticeViewMode.SplitView);
            h.ViewModel.Practice.TogglePlayPause();
            for (int i = 0; i < 400 && !h.Engine.Snapshot.IsWaitingForChord; i++)
            {
                h.StepAndPump(16.0);
            }
            int low = Enumerable.Range(0, 128).FirstOrDefault(p => h.Engine.Snapshot.WaitTargetKeys[p]);
            Press(h, low, true);
            h.StepAndPump(16.0);
        });

        // 4. Sheet music with hits, a miss and a wrong note marked.
        Shoot(outputDir, "04-sheet-music.png", "Light", PracticeMode.PlayAlong, (h, w) =>
        {
            Open(h, "6. Greensleeves", PracticeViewMode.SheetMusic);
            PlayAlong(h, seconds: 9.0, skipEvery: 6, wrongAtSecond: 5.0);
        });

        // 5. Progress: accuracy rising over two weeks of practice.
        Shoot(outputDir, "05-progress.png", "Light", PracticeMode.Wait, (h, w) =>
        {
            SeedHistory(h, h.LibraryService.GetAll().Take(4).ToList(), runsPerSong: 4);
            h.ViewModel.NavigateToProgress();
            h.ViewModel.Progress.Refresh();
        });
    }

    private static void Shoot(string outputDir, string fileName, string theme, PracticeMode mode, Action<E2EAppHarness, MainWindow> arrange)
    {
        using var harness = new E2EAppHarness("store_shot", initialSettings: new AppSettings { PracticeMode = mode, Theme = theme });
        string songs = Path.Combine(E2ERepoPaths.GetRepoRootFilePath("src"), "Stavefall.App", "Assets", "StarterSongs");
        harness.ViewModel.Library.ImportFiles(Directory.GetFiles(songs, "*.mid").Order(StringComparer.Ordinal).ToArray());
        harness.ViewModel.Library.SelectedSong = harness.ViewModel.Library.Songs[0];
        harness.ViewModel.Library.DismissBannerCommand.Execute(null);
        MainWindow window = harness.CreateWindow(LogicalWidth, LogicalHeight);
        try
        {
            harness.ViewModel.SelectedTheme = theme;
            Dispatcher.UIThread.RunJobs();
            arrange(harness, window);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var size = new PixelSize((int)(LogicalWidth * Scale), (int)(LogicalHeight * Scale));
            using var bitmap = new RenderTargetBitmap(size, new Vector(96 * Scale, 96 * Scale));
            bitmap.Render(window);
            bitmap.Save(Path.Combine(outputDir, fileName));
        }
        finally
        {
            window.Close();
        }
    }

    private static void Open(E2EAppHarness h, string titlePrefix, PracticeViewMode view)
    {
        h.ViewModel.Library.SelectedSong = h.ViewModel.Library.Songs.First(s => s.Title.StartsWith(titlePrefix, StringComparison.Ordinal));
        h.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        h.ViewModel.Practice.CountInEnabled = false;
        h.ViewModel.Practice.SelectedViewMode = h.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == view);
        Dispatcher.UIThread.RunJobs();
    }

    private static void PlayAlong(E2EAppHarness h, double seconds, int skipEvery, double wrongAtSecond = -1)
    {
        h.ViewModel.Practice.TogglePlayPause();
        SongNote[] notes = h.Engine.CurrentSong!.Notes.ToArray();
        var held = new List<(int Pitch, double ReleaseMs)>();
        int next = 0;
        bool playedWrong = false;
        for (double t = 0; t < seconds * 1000.0; t += 16.0)
        {
            h.StepAndPump(16.0);
            double now = h.Engine.Snapshot.CurrentSongMs;
            for (int i = held.Count - 1; i >= 0; i--)
            {
                if (held[i].ReleaseMs <= now)
                {
                    Press(h, held[i].Pitch, false);
                    held.RemoveAt(i);
                }
            }
            while (next < notes.Length && notes[next].StartTimeMs <= now)
            {
                if (next % skipEvery != skipEvery - 1)
                {
                    Press(h, notes[next].NoteNumber, true);
                    held.Add((notes[next].NoteNumber, now + notes[next].DurationMs * 0.9));
                }
                next++;
            }

            if (!playedWrong && wrongAtSecond >= 0 && now >= wrongAtSecond * 1000.0)
            {
                Press(h, 61, true);
                Press(h, 61, false);
                playedWrong = true;
            }
        }
    }

    private static void SeedHistory(E2EAppHarness h, IReadOnlyList<LibraryEntry> songs, int runsPerSong)
    {
        DateTime start = DateTime.UtcNow.Date.AddDays(-(songs.Count * runsPerSong) - 1);
        int run = 0;
        foreach (LibraryEntry song in songs)
        {
            for (int i = 0; i < runsPerSong; i++, run++)
            {
                double accuracy = Math.Min(98.0, 62.0 + (run * 3.1) + (i * 4.0));
                int notes = song.NoteCount, perfect = (int)(notes * accuracy / 100 * 0.6), good = (int)(notes * accuracy / 100 * 0.3);
                int ok = Math.Max(0, (int)(notes * accuracy / 100) - perfect - good), miss = Math.Max(0, notes - perfect - good - ok);
                h.RunHistoryStore.RecordRun(new PracticeRunResult(
                    Guid.NewGuid().ToString("N"), song.Id, song.Title, start.AddDays(run).AddHours(17 + (i % 3)), i < 2 ? PracticeMode.Wait : PracticeMode.PlayAlong,
                    i == 0 ? PracticeHand.Right : PracticeHand.Both, false, null, null, 70 + (i * 10), accuracy, notes, perfect, good, ok, miss,
                    Math.Max(0, 3 - i), Math.Max(4, notes / (4 - Math.Min(i, 2))), new Dictionary<int, int> { [2] = Math.Max(0, 3 - i), [5] = 1 }));
            }
        }

        h.RunHistoryStore.Flush();
    }

    private static void Press(E2EAppHarness h, int pitch, bool down)
        => h.DeviceManager.InputQueue.Enqueue(new MidiInputEvent(h.Clock.NowTicks, down ? (byte)0x90 : (byte)0x80, (byte)pitch, down ? (byte)90 : (byte)0, down ? MidiEventKind.NoteOn : MidiEventKind.NoteOff));
}
