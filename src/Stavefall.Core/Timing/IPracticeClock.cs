namespace Stavefall.Core.Timing;

/// <summary>Provides a high-resolution monotonic clock abstraction for timestamping MIDI events and playback timing.</summary>
public interface IPracticeClock
{
    /// <summary>Gets the current timestamp in high-resolution clock ticks.</summary>
    long NowTicks
    {
        get;
    }

    /// <summary>Converts a tick delta to elapsed milliseconds.</summary>
    double TicksToMilliseconds(long deltaTicks);

    /// <summary>Converts a finite duration in milliseconds to clock ticks, saturated to <see cref="long"/> bounds.</summary>
    long MillisecondsToTicks(double milliseconds);
}
