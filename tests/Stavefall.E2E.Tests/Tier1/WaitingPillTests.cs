using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Stavefall.App;
using Stavefall.App.Controls;
using Stavefall.Core.Models;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

/// <summary>Split view shows one "Waiting for chord" pill (on the falling notes), not one per canvas.</summary>
public sealed class WaitingPillTests
{
    [AvaloniaFact]
    public void SheetShowsTheWaitingPill_OnlyWhenTheFallingNotesAreHidden()
    {
        using var harness = new E2EAppHarness("waiting_pill");
        harness.ImportSample("c_major_scale.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        MainWindow window = harness.CreateWindow();
        try
        {
            var sheet = window.FindControl<UserControl>("PracticeWorkspace")!.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            foreach ((PracticeViewMode mode, bool expected) in new[] { (PracticeViewMode.SplitView, false), (PracticeViewMode.SheetMusic, true), (PracticeViewMode.SplitView, false) })
            {
                harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == mode);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.Equal(expected, sheet.ShowsWaitingPill);
            }
        }
        finally
        {
            window.Close();
        }
    }
}
