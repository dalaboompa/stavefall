using Stavefall.Core.Timing;
using Xunit;

namespace Stavefall.Core.Tests;

public class StopwatchClockTests
{
    [Fact]
    public void NowTicks_IsMonotonic()
    {
        var clock = StopwatchClock.Shared;
        long first = clock.NowTicks;
        Thread.SpinWait(100);
        long second = clock.NowTicks;

        Assert.True(second >= first);
        Assert.True(StopwatchClock.Frequency > 0);
    }

    [Fact]
    public void TicksToMilliseconds_SupportsPositiveNegativeAndZeroDeltas()
    {
        var clock = new StopwatchClock();

        Assert.Equal(0.0, clock.TicksToMilliseconds(0));
        Assert.Equal(1000.0, clock.TicksToMilliseconds(StopwatchClock.Frequency), precision: 6);
        Assert.Equal(-1000.0, clock.TicksToMilliseconds(-StopwatchClock.Frequency), precision: 6);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(12.345)]
    [InlineData(-45.67)]
    [InlineData(500.0)]
    [InlineData(-1250.5)]
    public void MillisecondsToTicks_RoundTripsWithinSubMillisecondAccuracy(double ms)
    {
        var clock = StopwatchClock.Shared;
        long ticks = clock.MillisecondsToTicks(ms);
        double roundTripMs = clock.TicksToMilliseconds(ticks);

        Assert.InRange(Math.Abs(roundTripMs - ms), 0.0, 0.01);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void MillisecondsToTicks_NonFiniteInput_ThrowsArgumentOutOfRangeException(double invalidMs)
    {
        var clock = StopwatchClock.Shared;

        Assert.Throws<ArgumentOutOfRangeException>(() => clock.MillisecondsToTicks(invalidMs));
    }

    [Fact]
    public void MillisecondsToTicks_ExtremeValues_SaturateWithoutOverflow()
    {
        var clock = StopwatchClock.Shared;

        Assert.Equal(long.MaxValue, clock.MillisecondsToTicks(1e30));
        Assert.Equal(long.MinValue, clock.MillisecondsToTicks(-1e30));
    }
}
