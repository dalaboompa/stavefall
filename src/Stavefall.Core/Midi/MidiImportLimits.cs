namespace Stavefall.Core.Midi;

/// <summary>Defensive resource limits enforced by <see cref="MidiFileImporter"/> before unbounded memory allocation.</summary>
public sealed record MidiImportLimits
{
    /// <summary>Default maximum accepted MIDI file size in bytes (2 MiB).</summary>
    public const long DefaultMaxFileSizeBytes = 2L * 1024 * 1024;

    /// <summary>Default maximum total number of MTrk events across all track chunks (250,000).</summary>
    public const int DefaultMaxTrackEventCount = 250_000;

    /// <summary>Default maximum number of playable notes in an imported song (100,000).</summary>
    public const int DefaultMaxNoteCount = 100_000;

    /// <summary>Default maximum number of track chunks (256).</summary>
    public const int DefaultMaxTrackCount = 256;

    /// <summary>Gets the shared default limits instance.</summary>
    public static MidiImportLimits Default { get; } = new();

    /// <summary>Gets the maximum accepted file/stream size in bytes.</summary>
    public long MaxFileSizeBytes { get; init; } = DefaultMaxFileSizeBytes;

    /// <summary>Gets the maximum total number of track events across all MTrk chunks.</summary>
    public int MaxTrackEventCount { get; init; } = DefaultMaxTrackEventCount;

    /// <summary>Gets the maximum number of playable (non-excluded) notes.</summary>
    public int MaxNoteCount { get; init; } = DefaultMaxNoteCount;

    /// <summary>Gets the maximum number of MTrk track chunks.</summary>
    public int MaxTrackCount { get; init; } = DefaultMaxTrackCount;

    /// <summary>Validates that all configured limits are positive.</summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxFileSizeBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxTrackEventCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxNoteCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxTrackCount);
    }
}

/// <summary>Thrown when a MIDI file exceeds a configured <see cref="MidiImportLimits"/> resource bound.</summary>
public sealed class MidiImportLimitExceededException : Exception
{
    /// <summary>Initializes a new instance of <see cref="MidiImportLimitExceededException"/>.</summary>
    public MidiImportLimitExceededException()
    {
    }

    /// <summary>Initializes a new instance of <see cref="MidiImportLimitExceededException"/> with a message.</summary>
    public MidiImportLimitExceededException(string message) : base(message) { }

    /// <summary>Initializes a new instance of <see cref="MidiImportLimitExceededException"/> with a message and inner exception.</summary>
    public MidiImportLimitExceededException(string message, Exception innerException) : base(message, innerException) { }
}
