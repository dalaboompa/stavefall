using System.Diagnostics;

namespace HandsFree.Core.Timing;

/// <summary>Thread-safe, lock-free <see cref="IPracticeClock"/> backed by <see cref="Stopwatch.GetTimestamp"/>.</summary>
public sealed class StopwatchClock : IPracticeClock
{
    private const double TwoPow63 = 9223372036854775808.0;

    /// <summary>Gets a shared singleton <see cref="StopwatchClock"/> instance.</summary>
    public static StopwatchClock Shared { get; } = new();

    /// <summary>Gets the frequency of the underlying <see cref="Stopwatch"/> timer in ticks per second.</summary>
    public static long Frequency => Stopwatch.Frequency;

    /// <inheritdoc />
    public long NowTicks => Stopwatch.GetTimestamp();

    /// <inheritdoc />
    public double TicksToMilliseconds(long deltaTicks) => (double)deltaTicks * 1000.0 / Stopwatch.Frequency;

    /// <inheritdoc />
    public long MillisecondsToTicks(double milliseconds)
    {
        if (!double.IsFinite(milliseconds))
        {
            throw new ArgumentOutOfRangeException(nameof(milliseconds), "Duration in milliseconds must be a finite number.");
        }

        double rawTicks = milliseconds * Stopwatch.Frequency / 1000.0;
        if (rawTicks >= TwoPow63)
        {
            return long.MaxValue;
        }

        if (rawTicks <= (double)long.MinValue)
        {
            return long.MinValue;
        }

        return (long)Math.Round(rawTicks, MidpointRounding.AwayFromZero);
    }
}
