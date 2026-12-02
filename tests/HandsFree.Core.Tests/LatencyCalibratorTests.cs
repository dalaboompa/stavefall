using HandsFree.Core.Midi;
using Xunit;

namespace HandsFree.Core.Tests;

public class LatencyCalibratorTests
{
    [Theory]
    [InlineData(45.0)]
    [InlineData(-30.0)]
    [InlineData(0.0)]
    public void Complete_WithConsistentTaps_MeasuresExpectedOffset(double expectedOffsetMs)
    {
        var clock = new FakePracticeClock();
        var calibrator = new LatencyCalibrator(clock);
        const double bpm = 120.0; // 500 ms per beat
        const int leadIn = 4;
        const int target = 8;

        calibrator.Start(bpm: bpm, leadInBeats: leadIn, targetBeats: target, minRequiredTaps: 4);

        for (int k = 0; k < target; k++)
        {
            double targetMs = (leadIn + k) * 500.0 + expectedOffsetMs;
            long tapTicks = clock.MillisecondsToTicks(targetMs);
            Assert.True(calibrator.RecordTap(tapTicks));
        }

        LatencyCalibrationResult result = calibrator.Complete();

        Assert.True(result.IsSuccess);
        Assert.Equal(expectedOffsetMs, result.OffsetMs, precision: 1);
        Assert.Equal(target, result.MatchedTapCount);
        Assert.Equal(target, result.KeptTapCount);
        Assert.Equal(0, result.RejectedOutlierCount);
        Assert.Equal(CalibrationState.Completed, calibrator.State);
    }

    [Fact]
    public void RecordTap_IgnoresEarlyLeadInTapsButAcceptsEarlyAnticipationOnFirstTargetBeat()
    {
        var clock = new FakePracticeClock();
        var calibrator = new LatencyCalibrator(clock);
        // 120 BPM => 500 ms beat, match window = min(500 * 0.45, 300) = 225 ms.
        calibrator.Start(bpm: 120.0, leadInBeats: 4, targetBeats: 6, minRequiredTaps: 4);

        // Beat 1 of lead-in (500 ms) is far outside target beat 0 (2000 ms).
        Assert.False(calibrator.RecordTap(clock.MillisecondsToTicks(500.0)));
        Assert.Equal(1, calibrator.UnmatchedTapCount);

        // Early tap 40 ms before target beat 0 (at 1960 ms) matches target beat 0 as -40 ms.
        Assert.True(calibrator.RecordTap(clock.MillisecondsToTicks(1960.0)));
        Assert.Equal(1, calibrator.MatchedTapCount);
        Assert.Equal(-40.0, calibrator.RecordedOffsetsMs[0], precision: 1);
    }

    [Fact]
    public void RecordTap_DoubleTapAndBounce_AreIgnoredWithoutCorruptingBeat()
    {
        var clock = new FakePracticeClock();
        var calibrator = new LatencyCalibrator(clock);
        calibrator.Start(bpm: 100.0, leadInBeats: 4, targetBeats: 8, minRequiredTaps: 4); // 600 ms/beat

        double beat0Ms = 4 * 600.0;
        Assert.True(calibrator.RecordTap(clock.MillisecondsToTicks(beat0Ms + 20.0)));

        // Contact bounce 30 ms later and duplicate tap 120 ms later on same beat must both be rejected.
        Assert.False(calibrator.RecordTap(clock.MillisecondsToTicks(beat0Ms + 50.0)));
        Assert.False(calibrator.RecordTap(clock.MillisecondsToTicks(beat0Ms + 140.0)));
        Assert.Equal(1, calibrator.MatchedTapCount);
        Assert.Equal(2, calibrator.UnmatchedTapCount);
    }

    [Fact]
    public void Complete_RejectsStatisticalOutlierViaMadWhileKeepingConsistentVariation()
    {
        var clock = new FakePracticeClock();
        var calibrator = new LatencyCalibrator(clock);
        calibrator.Start(bpm: 100.0, leadInBeats: 4, targetBeats: 8, minRequiredTaps: 4); // 600 ms/beat, window 270 ms

        double[] offsets = [20.0, 22.0, 18.0, 250.0, 20.0, 19.0, 21.0, 20.0];
        for (int k = 0; k < offsets.Length; k++)
        {
            double tapMs = (4 + k) * 600.0 + offsets[k];
            Assert.True(calibrator.RecordTap(clock.MillisecondsToTicks(tapMs)));
        }

        LatencyCalibrationResult result = calibrator.Complete();

        Assert.True(result.IsSuccess);
        Assert.Equal(8, result.MatchedTapCount);
        Assert.Equal(7, result.KeptTapCount);
        Assert.Equal(1, result.RejectedOutlierCount);
        Assert.Equal(20.0, result.OffsetMs, precision: 1);
    }

    [Fact]
    public void Complete_ZeroMadWithNormalSmallJitter_DoesNotFalselyRejectTaps()
    {
        var clock = new FakePracticeClock();
        var calibrator = new LatencyCalibrator(clock);
        calibrator.Start(bpm: 100.0, leadInBeats: 2, targetBeats: 6, minRequiredTaps: 4);

        // Majority identical (0 ms) -> MAD == 0, but 15 ms variation must remain within the 40 ms floor.
        double[] offsets = [0.0, 0.0, 0.0, 0.0, 15.0, 15.0];
        for (int k = 0; k < offsets.Length; k++)
        {
            Assert.True(calibrator.RecordTap(clock.MillisecondsToTicks((2 + k) * 600.0 + offsets[k])));
        }

        LatencyCalibrationResult result = calibrator.Complete();

        Assert.True(result.IsSuccess);
        Assert.Equal(0, result.RejectedOutlierCount);
        Assert.Equal(5.0, result.OffsetMs, precision: 1);
    }

    [Fact]
    public void Complete_TooFewTaps_ReturnsFailureWithZeroOffset()
    {
        var clock = new FakePracticeClock();
        var calibrator = new LatencyCalibrator(clock);
        calibrator.Start(bpm: 120.0, leadInBeats: 4, targetBeats: 8, minRequiredTaps: 4);

        calibrator.RecordTap(clock.MillisecondsToTicks(2000.0));
        calibrator.RecordTap(clock.MillisecondsToTicks(2500.0));

        LatencyCalibrationResult result = calibrator.Complete();

        Assert.False(result.IsSuccess);
        Assert.Equal(0.0, result.OffsetMs);
        Assert.False(string.IsNullOrWhiteSpace(result.FailureReason));
    }

    [Fact]
    public void UpdateAndReset_TrackLifecycleAndResetReturnsZero()
    {
        var clock = new FakePracticeClock();
        var calibrator = new LatencyCalibrator(clock);
        calibrator.Start(bpm: 120.0, leadInBeats: 2, targetBeats: 4, minRequiredTaps: 4);

        CalibrationProgress leadIn = calibrator.Update();
        Assert.Equal(CalibrationState.LeadIn, leadIn.State);
        Assert.True(leadIn.IsLeadIn);

        clock.AdvanceMs(1100.0);
        CalibrationProgress listening = calibrator.Update();
        Assert.Equal(CalibrationState.Listening, listening.State);
        Assert.False(listening.IsLeadIn);
        Assert.Equal(2, listening.CurrentBeatIndex);

        clock.AdvanceMs(2000.0);
        CalibrationProgress completed = calibrator.Update();
        Assert.Equal(CalibrationState.Completed, completed.State);

        double resetOffset = calibrator.Reset();
        Assert.Equal(0.0, resetOffset);
        Assert.Equal(CalibrationState.Idle, calibrator.State);
        Assert.Equal(0, calibrator.MatchedTapCount);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(20.0)]
    [InlineData(300.0)]
    public void Start_InvalidBpm_ThrowsArgumentOutOfRangeException(double invalidBpm)
    {
        var calibrator = new LatencyCalibrator(new FakePracticeClock());
        Assert.Throws<ArgumentOutOfRangeException>(() => calibrator.Start(bpm: invalidBpm));
    }

    [Fact]
    public void Complete_WhenIdle_ReturnsFailureWithZeroOffset()
    {
        var calibrator = new LatencyCalibrator(new FakePracticeClock());

        LatencyCalibrationResult result = calibrator.Complete();

        Assert.False(result.IsSuccess);
        Assert.Equal(0.0, result.OffsetMs);
        Assert.False(string.IsNullOrWhiteSpace(result.FailureReason));
    }

    [Fact]
    public void Complete_WithNegative35MsOffset_MeasuresAccurately()
    {
        var clock = new FakePracticeClock();
        var calibrator = new LatencyCalibrator(clock);
        calibrator.Start(bpm: 120.0, leadInBeats: 4, targetBeats: 6, minRequiredTaps: 4);

        for (int k = 0; k < 6; k++)
        {
            double tapMs = (4 + k) * 500.0 - 35.0;
            Assert.True(calibrator.RecordTap(clock.MillisecondsToTicks(tapMs)));
        }

        LatencyCalibrationResult result = calibrator.Complete();

        Assert.True(result.IsSuccess);
        Assert.Equal(-35.0, result.OffsetMs, precision: 1);
        Assert.Equal(6, result.KeptTapCount);
        Assert.Equal(0, result.RejectedOutlierCount);
    }
}
