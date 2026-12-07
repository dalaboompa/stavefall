using Stavefall.Core.Models;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

/// <summary>Split view shows one "Waiting for chord" pill (on the falling notes), not one per canvas.</summary>
public sealed class WaitingPillTests
{
    [Fact]
    public void SheetShowsTheWaitingPill_OnlyWhenTheFallingNotesAreHidden()
    {
        using var harness = new E2EAppHarness("waiting_pill");
        harness.ImportSample("c_major_scale.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        using E2ERendererHost renderers = harness.CreateRenderers();

        foreach ((PracticeViewMode mode, bool expected) in new[] { (PracticeViewMode.SplitView, false), (PracticeViewMode.SheetMusic, true), (PracticeViewMode.SplitView, false) })
        {
            harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == mode);
            renderers.SyncFromViewModel();
            Assert.Equal(expected, renderers.SheetMusic.ShowsWaitingPill);
        }

        string practiceCs = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "Views", "PracticeView.xaml.cs"));
        Assert.Contains("SheetControl.ShowsWaitingPill = true;", practiceCs, StringComparison.Ordinal);
        Assert.Contains("SheetControl.ShowsWaitingPill = false;", practiceCs, StringComparison.Ordinal);
    }
}
