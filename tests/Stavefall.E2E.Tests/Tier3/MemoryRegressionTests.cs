using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier3;

[Collection("MemoryAndPackagingSerial")]
public sealed class MemoryRegressionTests
{
    [Fact]
    [Trait("Category", "PerformanceTarget")]
    [Trait("Category", "PublishedArtifacts")]
    public void T3_R3_01b_PublishedWinUiApp_ActiveSplitViewPlayback_UnderBudget()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var sandbox = new IsolatedTempDir("t3_r3_01b");
        string exePath = LiveProcessProbe.ResolveAppExecutable(sandbox, preferPublishedZip: true);
        string dataDir = sandbox.GetPath("data");
        string seededMidiPath = sandbox.WriteBytes(
            "seeded_repertoire.mid",
            MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 60, notesPerBar: 16, tracks: 2));

        LiveProcessProbe.SeedDataDirectory(
            dataDir,
            new AppSettings
            {
                ViewMode = PracticeViewMode.SplitView,
                OutputMode = MidiOutputMode.None,
                // New users start in Wait mode, which holds at the first chord; these tests measure a song that plays on.
                PracticeMode = PracticeMode.PlayAlong,
                PlayModeStartReadiness = PlayModeStartReadiness.Countdown,
                PlayModeCountdownSeconds = 0
            },
            seededMidiPath);

        using (LiveProcessSession warmupSession = LiveProcessProbe.Launch(exePath, dataDir))
        {
            Thread.Sleep(3000);
            (bool warmClean, int warmExit) = warmupSession.CloseCleanly();
            Assert.True(warmClean, "Warmup published Stavefall.App.exe did not close cleanly.");
            Assert.Equal(0, warmExit);
        }

        double[] warmStartupMs = new double[5];
        for (int i = 0; i < 4; i++)
        {
            using LiveProcessSession probeSession = LiveProcessProbe.Launch(exePath, dataDir);
            warmStartupMs[i] = probeSession.StartupMs;
            Thread.Sleep(2500);
            (bool probeClean, int probeExit) = probeSession.CloseCleanly();
            Assert.True(probeClean, $"Published Stavefall.App.exe warmup-probe {i + 1} did not close cleanly.");
            Assert.Equal(0, probeExit);
        }

        LiveProcessSession? session = null;
        try
        {
            session = LiveProcessProbe.Launch(exePath, dataDir);
            warmStartupMs[4] = session.StartupMs;
            Array.Sort(warmStartupMs);
            double medianStartupMs = warmStartupMs[2];
            Assert.True(
                medianStartupMs < 2000.0,
                $"Published Stavefall.App.exe warm startup median took {medianStartupMs:F1} ms (budget < 2000 ms; samples=[{string.Join(", ", warmStartupMs.Select(v => $"{v:F1}"))}]).");

            Thread.Sleep(3000);
            LiveProcessSample idleSample = session.SampleMetrics(cpuWindowMs: 5000);
            Assert.True(
                idleSample.CpuPercentOfOneCore < 5.0,
                $"Idle CPU too high: {idleSample.CpuPercentOfOneCore:F2}% of 1 core (budget < 5%).");

            const long maxMemoryBytes = 350L * 1024 * 1024;
            Assert.True(
                idleSample.WorkingSetBytes < maxMemoryBytes,
                $"Published idle WorkingSet64 {idleSample.WorkingSetBytes / (1024.0 * 1024.0):F2} MB >= 350 MB.");

            Assert.True(session.NavigateToPracticeAndStartPlayback(), "Failed to navigate to Practice and start playback via UIA.");
            Assert.True(session.WaitForActivePlayback(), "Playback time readout did not advance past 00:00.");

            LiveProcessSample activeSample = session.SampleMetrics(cpuWindowMs: 2000);
            LiveProcessSample sustainedSample = session.SampleMetrics(cpuWindowMs: 4000);
            (bool cleanClose, int exitCode) = session.CloseCleanly();

            Assert.True(cleanClose, "Published Stavefall.App.exe failed to exit cleanly on WM_CLOSE.");
            Assert.Equal(0, exitCode);
            Assert.True(
                activeSample.WorkingSetBytes < maxMemoryBytes,
                $"Published active SplitView WorkingSet64 {activeSample.WorkingSetBytes / (1024.0 * 1024.0):F2} MB >= 350 MB.");
            Assert.True(
                activeSample.PrivateMemoryBytes < maxMemoryBytes,
                $"Published active SplitView PrivateMemorySize64 {activeSample.PrivateMemoryBytes / (1024.0 * 1024.0):F2} MB >= 350 MB.");
            Assert.True(
                sustainedSample.WorkingSetBytes < maxMemoryBytes,
                $"Published sustained SplitView WorkingSet64 {sustainedSample.WorkingSetBytes / (1024.0 * 1024.0):F2} MB >= 350 MB.");
            Assert.True(
                sustainedSample.PrivateMemoryBytes < maxMemoryBytes,
                $"Published sustained SplitView PrivateMemorySize64 {sustainedSample.PrivateMemoryBytes / (1024.0 * 1024.0):F2} MB >= 350 MB.");
        }
        finally
        {
            session?.Dispose();
        }
    }
}
