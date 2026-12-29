using System.Text.Json.Serialization;
using Stavefall.Core.Fingering;

namespace Stavefall.Core.Models;

/// <summary>Represents the grading outcome for a single expected note in a practice run.</summary>
public enum NoteGrade
{
    /// <summary>The note has not yet been graded.</summary>
    Pending = 0,
    /// <summary>The note was played within the Perfect timing window.</summary>
    Perfect = 1,
    /// <summary>The note was played within the Good timing window.</summary>
    Good = 2,
    /// <summary>The note was played within the OK timing window.</summary>
    OK = 3,
    /// <summary>The note was missed because its timing window elapsed without a matching hit.</summary>
    Miss = 4
}

/// <summary>Identifies which hand or hands are actively practiced by the user.</summary>
public enum PracticeHand
{
    /// <summary>Both right and left hands are practiced simultaneously.</summary>
    Both = 0,
    /// <summary>Only right-hand notes are practiced by the user.</summary>
    Right = 1,
    /// <summary>Only left-hand notes are practiced by the user.</summary>
    Left = 2
}

/// <summary>Identifies how playback and note grading behave during a practice session.</summary>
public enum PracticeMode
{
    /// <summary>Plays all unmuted notes automatically without grading user input.</summary>
    Listen = 0,
    /// <summary>Advances continuously at the configured tempo and grades active-hand notes on timing.</summary>
    PlayAlong = 1,
    /// <summary>Pauses the playhead at each active-hand note or chord until all required keys are pressed.</summary>
    Wait = 2
}

/// <summary>Selects how Play Along mode prepares before starting or resuming playback.</summary>
public enum PlayModeStartReadiness
{
    /// <summary>Runs a configurable real-time countdown in seconds before playback begins.</summary>
    Countdown = 0,
    /// <summary>Waits at the start or resume position until the user presses the first expected key.</summary>
    WaitForFirstKey = 1
}

/// <summary>Represents the current playback lifecycle state of the practice engine.</summary>
public enum PracticeState
{
    /// <summary>Playback is stopped and reset to the starting position.</summary>
    Stopped = 0,
    /// <summary>Playback is performing a one-bar count-in before entering active playback.</summary>
    CountingIn = 1,
    /// <summary>Playback is actively advancing through the song.</summary>
    Playing = 2,
    /// <summary>Playback is paused and holds its current song or count-in position.</summary>
    Paused = 3,
    /// <summary>Playhead is paused at a Wait-mode chord until all required keys are pressed.</summary>
    WaitingForChord = 4,
    /// <summary>Playback reached the end of a non-looped song.</summary>
    Completed = 5,
    /// <summary>Playback is performing a Play Along start-readiness countdown before entering active playback.</summary>
    ReadyCountdown = 6,
    /// <summary>Playhead is paused at the Play Along start or resume position until the first expected key is pressed.</summary>
    WaitingForStartKey = 7
}

/// <summary>Selects which practice visualization is displayed in the workspace.</summary>
public enum PracticeViewMode
{
    /// <summary>Displays the falling-notes piano roll and 88-key keyboard.</summary>
    FallingNotes = 0,
    /// <summary>Displays the grand-staff sheet music view with a compact 88-key keyboard strip.</summary>
    SheetMusic = 1,
    /// <summary>Displays sheet music above falling notes in a vertical split layout.</summary>
    SplitView = 2
}

/// <summary>Selects the ordering applied to songs in the Song Library.</summary>
public enum LibrarySortOrder
{
    /// <summary>Preserves the library insertion and starter curriculum order.</summary>
    Default = 0,
    /// <summary>Orders songs alphabetically by title from A to Z.</summary>
    TitleAscending = 1,
    /// <summary>Orders songs alphabetically by title from Z to A.</summary>
    TitleDescending = 2,
    /// <summary>Orders practiced songs first from most recently practiced to oldest.</summary>
    RecentlyPracticed = 3,
    /// <summary>Orders scored songs first from highest best score to lowest.</summary>
    BestScoreDescending = 4,
    /// <summary>Orders songs from shortest duration to longest.</summary>
    DurationAscending = 5,
    /// <summary>Orders songs from longest duration to shortest.</summary>
    DurationDescending = 6,
    /// <summary>Orders songs from most recently imported to oldest.</summary>
    RecentlyAdded = 7
}

/// <summary>Persistent index record for a song stored in the local Stavefall library.</summary>
public sealed record LibraryEntry(
    string Id, string Title, string FileName, double DurationMs, int TrackCount, int NoteCount, DateTime ImportedUtc,
    DateTime? LastPracticedUtc = null, double? BestScore = null,
    IReadOnlyDictionary<int, HandAssignment>? TrackHandOverrides = null, int? SplitPoint = null,
    bool HasAutoFingerings = false, HandSize? AutoFingeringHandSize = null, int? AutoFingeringDepth = null, int? AutoFingeringNoteCount = null,
    AutoFingeringHandScope? AutoFingeringHandScope = null);

/// <summary>Represents the number of mistakes recorded in a single musical bar.</summary>
public sealed record BarMistake(int BarNumber, int MistakeCount);

/// <summary>Immutable post-run summary of a completed practice run or section loop pass.</summary>
public sealed record PracticeRunResult(
    string Id, string SongId, string SongTitle, DateTime CompletedUtc, PracticeMode Mode, PracticeHand Hand,
    bool IsLoop, int? LoopStartBar, int? LoopEndBar, int TempoPercent, double AccuracyPercent,
    int TotalExpectedNotes, int PerfectCount, int GoodCount, int OkCount, int MissCount,
    int WrongNoteCount, int MaxCombo, IReadOnlyDictionary<int, int> BarMistakeCounts)
{
    /// <summary>Gets the unique identifier for this practice run.</summary>
    [JsonIgnore]
    public string RunId => Id;

    /// <summary>Returns bars with mistakes ordered descending by mistake count and ascending by bar number.</summary>
    public IReadOnlyList<BarMistake> GetTopMistakeBars(int maxBars = int.MaxValue)
        => maxBars <= 0 || BarMistakeCounts is null || BarMistakeCounts.Count == 0
            ? []
            : BarMistakeCounts.Where(static kvp => kvp.Key > 0 && kvp.Value > 0).OrderByDescending(static kvp => kvp.Value).ThenBy(static kvp => kvp.Key).Take(maxBars).Select(static kvp => new BarMistake(kvp.Key, kvp.Value)).ToArray();
}
