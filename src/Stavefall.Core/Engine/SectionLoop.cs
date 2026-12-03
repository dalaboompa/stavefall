using Stavefall.Core.Models;

namespace Stavefall.Core.Engine;

/// <summary>Immutable bar-range loop configuration mapped from <see cref="SongModel.Bars"/>.</summary>
public sealed record SectionLoop(bool IsEnabled, int StartBar, int EndBar, long StartTick, long EndTick, double StartTimeMs, double EndTimeMs)
{
    /// <summary>Gets a disabled <see cref="SectionLoop"/> instance.</summary>
    public static SectionLoop Disabled { get; } = new(false, 0, 0, 0L, 0L, 0.0, 0.0);

    /// <summary>Gets the musical duration of the loop in milliseconds.</summary>
    public double DurationMs => IsEnabled ? Math.Max(0.0, EndTimeMs - StartTimeMs) : 0.0;

    /// <summary>Creates an enabled <see cref="SectionLoop"/> from one-based bar numbers, clamping and normalizing inverted ranges.</summary>
    public static SectionLoop Create(SongModel song, int startBar, int endBar)
    {
        ArgumentNullException.ThrowIfNull(song);
        if (song.Bars.Count == 0)
        {
            return Disabled;
        }

        int totalBars = song.Bars.Count;
        int clampedStart = Math.Clamp(startBar, 1, totalBars);
        int clampedEnd = Math.Clamp(endBar, 1, totalBars);
        if (clampedStart > clampedEnd)
        {
            (clampedStart, clampedEnd) = (clampedEnd, clampedStart);
        }

        BarMarker s = song.Bars[clampedStart - 1];
        BarMarker e = song.Bars[clampedEnd - 1];
        return new SectionLoop(true, clampedStart, clampedEnd, s.StartTick, e.StartTick + e.LengthTicks, s.StartTimeMs, e.EndTimeMs);
    }

    /// <summary>Determines whether <paramref name="note"/> starts within the active loop tick boundaries.</summary>
    public bool ContainsNote(SongNote note)
    {
        ArgumentNullException.ThrowIfNull(note);
        return !IsEnabled || (note.StartTick >= StartTick && note.StartTick < EndTick);
    }

    /// <summary>Determines whether a song timestamp falls within <c>[StartTimeMs, EndTimeMs)</c>.</summary>
    public bool ContainsTimeMs(double songTimeMs) => !IsEnabled || (songTimeMs >= StartTimeMs && songTimeMs < EndTimeMs);
}
