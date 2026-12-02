using Stavefall.Core.Timing;

namespace Stavefall.E2E.Tests.Support;

internal sealed class FakePracticeClock : IPracticeClock
{
    public const long TicksPerMillisecond = TimeSpan.TicksPerMillisecond; // 10,000 ticks/ms
    public const long TicksPerSecond = TicksPerMillisecond * 1000;

    private long _nowTicks;

    public FakePracticeClock(long initialTicks = 0)
    {
        _nowTicks = initialTicks;
    }

    public long NowTicks => Interlocked.Read(ref _nowTicks);

    public void AdvanceTicks(long deltaTicks)
    {
        Interlocked.Add(ref _nowTicks, deltaTicks);
    }

    public void AdvanceMs(double milliseconds)
    {
        long deltaTicks = MillisecondsToTicks(milliseconds);
        Interlocked.Add(ref _nowTicks, deltaTicks);
    }

    public void SetMs(double milliseconds)
    {
        long ticks = MillisecondsToTicks(milliseconds);
        Interlocked.Exchange(ref _nowTicks, ticks);
    }

    public double TicksToMilliseconds(long deltaTicks)
        => deltaTicks / (double)TicksPerMillisecond;

    public long MillisecondsToTicks(double milliseconds)
    {
        if (!double.IsFinite(milliseconds))
        {
            throw new ArgumentOutOfRangeException(nameof(milliseconds), "Duration in milliseconds must be finite.");
        }

        double rawTicks = milliseconds * TicksPerMillisecond;
        if (rawTicks >= 9223372036854775808.0)
        {
            return long.MaxValue;
        }

        if (rawTicks <= long.MinValue)
        {
            return long.MinValue;
        }

        return (long)Math.Round(rawTicks, MidpointRounding.AwayFromZero);
    }
}
