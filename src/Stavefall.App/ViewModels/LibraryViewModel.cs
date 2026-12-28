using System.Buffers;
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stavefall.App.Localization;
using Stavefall.Core.Engine;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;

namespace Stavefall.App.ViewModels;

/// <summary>Presentation item representing a song stored in the local Stavefall library.</summary>
public sealed partial class LibrarySongItemViewModel : ObservableObject
{
    /// <summary>Initializes a new instance of <see cref="LibrarySongItemViewModel"/> from a persisted <see cref="LibraryEntry"/>.</summary>
    public LibrarySongItemViewModel(LibraryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        UpdateFrom(entry);
    }

    /// <summary>Gets the underlying persisted <see cref="LibraryEntry"/>.</summary>
    public LibraryEntry Entry { get; private set; } = null!;
    internal int OriginalIndex
    {
        get; set;
    }
    /// <summary>Gets the unique library entry identifier.</summary>
    public string Id => Entry.Id;
    /// <summary>Gets the display title of the song.</summary>
    public string Title => Entry.Title;
    /// <summary>Gets the accessible label for the inline practice button including the song title.</summary>
    public string PracticeSongTitleLabel => LocalizationService.Format("Library_PracticeSongFormat", Title);
    /// <summary>Gets the formatted duration (<c>mm:ss</c>).</summary>
    public string DurationText => FormatDuration(Entry.DurationMs);
    /// <summary>Gets the formatted playable track count text.</summary>
    public string TrackCountText => Entry.TrackCount == 1
        ? LocalizationService.GetString("Library_TrackSingle")
        : LocalizationService.Format("Library_TracksFormat", Entry.TrackCount.ToString(CultureInfo.CurrentCulture));
    /// <summary>Gets the formatted note count text.</summary>
    public string NoteCountText => LocalizationService.Format("Library_NotesFormat", Entry.NoteCount.ToString(CultureInfo.CurrentCulture));
    /// <summary>Gets the formatted last practiced timestamp or <c>"Not practiced yet"</c>.</summary>
    public string LastPracticedText => Entry.LastPracticedUtc.HasValue
        ? Entry.LastPracticedUtc.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
        : LocalizationService.GetString("Library_NotPracticedYet");
    /// <summary>Gets the formatted best accuracy percentage or <c>"—"</c> when unpracticed.</summary>
    public string BestScoreText => Entry.BestScore.HasValue ? $"{Entry.BestScore.Value.ToString("F1", CultureInfo.CurrentCulture)}%" : "—";

    /// <summary>Refreshes culture-sensitive and localized display properties for this row.</summary>
    public void RefreshLocalizedLabels()
    {
        OnPropertyChanged(nameof(PracticeSongTitleLabel));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(TrackCountText));
        OnPropertyChanged(nameof(NoteCountText));
        OnPropertyChanged(nameof(LastPracticedText));
        OnPropertyChanged(nameof(BestScoreText));
    }

    /// <summary>Updates this view item from a refreshed <see cref="LibraryEntry"/>.</summary>
    public void UpdateFrom(LibraryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Entry = entry;
        OnPropertyChanged(nameof(Entry));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(PracticeSongTitleLabel));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(TrackCountText));
        OnPropertyChanged(nameof(NoteCountText));
        OnPropertyChanged(nameof(LastPracticedText));
        OnPropertyChanged(nameof(BestScoreText));
    }

    private static string FormatDuration(double durationMs)
    {
        if (!double.IsFinite(durationMs) || durationMs <= 0)
        {
            return "00:00";
        }
        TimeSpan ts = TimeSpan.FromMilliseconds(durationMs);
        return $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}";
    }
}

/// <summary>Editable track-to-hand assignment row shown for multi-track songs in <see cref="LibraryViewModel"/>.</summary>
public sealed partial class TrackHandItemViewModel : ObservableObject
{
    private readonly Action _onChanged;
    private bool _suppressNotify;

    /// <summary>Initializes a new instance of <see cref="TrackHandItemViewModel"/>.</summary>
    public TrackHandItemViewModel(SongTrack track, HandAssignment initialHand, Action onChanged)
    {
        ArgumentNullException.ThrowIfNull(track);
        _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));
        TrackIndex = track.TrackIndex;
        TrackName = string.IsNullOrWhiteSpace(track.Name) ? $"Track {track.TrackIndex + 1}" : track.Name;
        NoteCount = track.NoteCount;
        PitchRangeText = track.NoteCount > 0 ? $"{ViewModelHelpers.FormatNoteName(track.MinPitch)}–{ViewModelHelpers.FormatNoteName(track.MaxPitch)}" : "—";
        _selectedHand = initialHand;
    }

    /// <summary>Gets the zero-based MIDI track index.</summary>
    public int TrackIndex
    {
        get;
    }
    /// <summary>Gets the display name of the track.</summary>
    public string TrackName
    {
        get;
    }
    /// <summary>Gets the number of playable notes in this track.</summary>
    public int NoteCount
    {
        get;
    }
    /// <summary>Gets the localized formatted note count text for this track.</summary>
    public string NoteCountText => LocalizationService.Format("Library_NotesFormat", NoteCount.ToString(CultureInfo.CurrentCulture));
    /// <summary>Gets the formatted pitch span of the track.</summary>
    public string PitchRangeText
    {
        get;
    }
    /// <summary>Gets the list of selectable hand assignments.</summary>
    public IReadOnlyList<HandAssignment> AvailableHands { get; private set; } = [HandAssignment.Right, HandAssignment.Left, HandAssignment.Ignored];

    /// <summary>Gets or sets the user-selected hand assignment for this track.</summary>
    [ObservableProperty] private HandAssignment _selectedHand;

    /// <summary>Refreshes localized display labels for this track row.</summary>
    public void RefreshLocalizedLabels()
    {
        HandAssignment currentHand = SelectedHand;
        _suppressNotify = true;
        try
        {
            AvailableHands = [HandAssignment.Right, HandAssignment.Left, HandAssignment.Ignored];
            OnPropertyChanged(nameof(AvailableHands));
            SelectedHand = currentHand;
            OnPropertyChanged(nameof(SelectedHand));
        }
        finally { _suppressNotify = false; }
        OnPropertyChanged(nameof(NoteCountText));
    }

    partial void OnSelectedHandChanged(HandAssignment value)
    {
        if (!_suppressNotify)
        {
            _onChanged();
        }
    }
}

/// <summary>View model managing song import, library listing, error banners, and per-song hand preferences.</summary>
public sealed partial class LibraryViewModel : ObservableObject, IDisposable
{
    private static readonly SearchValues<char> SearchWhitespace = SearchValues.Create(" \t\r\n");
    private static readonly Comparison<LibrarySongItemViewModel> DefaultComparison = CompareDefault;
    private static readonly Comparison<LibrarySongItemViewModel> TitleAscComparison = CompareTitleAscending;
    private static readonly Comparison<LibrarySongItemViewModel> TitleDescComparison = CompareTitleDescending;
    private static readonly Comparison<LibrarySongItemViewModel> RecentlyPracticedComparison = CompareRecentlyPracticed;
    private static readonly Comparison<LibrarySongItemViewModel> BestScoreDescComparison = CompareBestScoreDescending;
    private static readonly Comparison<LibrarySongItemViewModel> DurationAscComparison = CompareDurationAscending;
    private static readonly Comparison<LibrarySongItemViewModel> DurationDescComparison = CompareDurationDescending;
    private static readonly Comparison<LibrarySongItemViewModel> RecentlyAddedComparison = CompareRecentlyAdded;
    private static readonly IComparer<LibrarySongItemViewModel> DefaultComparer = Comparer<LibrarySongItemViewModel>.Create(DefaultComparison);
    private static readonly IComparer<LibrarySongItemViewModel> TitleAscComparer = Comparer<LibrarySongItemViewModel>.Create(TitleAscComparison);
    private static readonly IComparer<LibrarySongItemViewModel> TitleDescComparer = Comparer<LibrarySongItemViewModel>.Create(TitleDescComparison);
    private static readonly IComparer<LibrarySongItemViewModel> RecentlyPracticedComparer = Comparer<LibrarySongItemViewModel>.Create(RecentlyPracticedComparison);
    private static readonly IComparer<LibrarySongItemViewModel> BestScoreDescComparer = Comparer<LibrarySongItemViewModel>.Create(BestScoreDescComparison);
    private static readonly IComparer<LibrarySongItemViewModel> DurationAscComparer = Comparer<LibrarySongItemViewModel>.Create(DurationAscComparison);
    private static readonly IComparer<LibrarySongItemViewModel> DurationDescComparer = Comparer<LibrarySongItemViewModel>.Create(DurationDescComparison);
    private static readonly IComparer<LibrarySongItemViewModel> RecentlyAddedComparer = Comparer<LibrarySongItemViewModel>.Create(RecentlyAddedComparison);

    private readonly LibraryService _libraryService;
    private readonly MidiFileImporter _importer;
    private readonly MusicXmlImporter _musicXmlImporter = new();
    private readonly List<LibrarySongItemViewModel> _allSongs = [];
    private readonly Dictionary<string, LibrarySongItemViewModel> _songById = new(StringComparer.Ordinal);
    private readonly List<LibrarySongItemViewModel> _filteredBuffer = [];
    private readonly BatchObservableCollection<LibrarySongItemViewModel> _songs = [];
    private readonly BatchObservableCollection<TrackHandItemViewModel> _trackConfigs = [];
    private readonly Action<LibrarySortOrder>? _onSortOrderChanged;
    private int _defaultSplitPoint = HandSplitter.DefaultSplitPoint;
    private HandSize _defaultAutoFingeringHandSize = AppSettings.DefaultAutoFingeringHandSize;
    private int _defaultAutoFingeringDepth = AppSettings.DefaultAutoFingeringDepthSetting;
    private bool _suppressPreferencePersistence, _suppressSortPersistence, _preservingSelectionDuringSync, _deferNextSelectionHydration, _isSelectedSongHydrated;
    private SongModel? _selectedSongModel;
    private LibraryFingeringUndoState? _fingeringUndoState;
    private CtsSlot _hydrationCts, _practiceCts, _splitPersistCts;
    private int _hydrationVersion, _practiceVersion, _splitPersistVersion;
    private string? _pendingSplitSongId;
    private int? _pendingSplitPoint;
    private Task? _backgroundIoTask;
    private volatile bool _disposed;

    private sealed record LibraryFingeringUndoState(
        string SongId,
        bool HadAutoFingerings,
        IReadOnlyDictionary<int, byte>? SavedFingerings,
        HandSize? HandSize,
        int? Depth);

    /// <summary>Initializes a new instance of <see cref="LibraryViewModel"/>.</summary>
    public LibraryViewModel(LibraryService libraryService, MidiFileImporter? importer = null, bool deferInitialSelectionHydration = false)
        : this(libraryService, importer, deferInitialSelectionHydration, LibrarySortOrder.Default, null)
    {
    }

    /// <summary>Initializes a new instance of <see cref="LibraryViewModel"/> with an initial sort order and persistence callback.</summary>
    public LibraryViewModel(
        LibraryService libraryService,
        MidiFileImporter? importer,
        bool deferInitialSelectionHydration,
        LibrarySortOrder initialSortOrder,
        Action<LibrarySortOrder>? onSortOrderChanged = null)
    {
        _libraryService = libraryService ?? throw new ArgumentNullException(nameof(libraryService));
        _importer = importer ?? new MidiFileImporter();
        _selectedSortOrder = Enum.IsDefined(initialSortOrder) ? initialSortOrder : LibrarySortOrder.Default;
        _onSortOrderChanged = onSortOrderChanged;
        RefreshSongsInternal(selectEntryId: null, hydrateSelection: !deferInitialSelectionHydration);
    }

    /// <summary>Raised when the user requests to practice a song.</summary>
    public event Action<SongModel, LibraryEntry>? PracticeRequested;
    /// <summary>Raised when hand preferences or pitch split point are modified for a song.</summary>
    public event Action<string, IReadOnlyDictionary<int, HandAssignment>?, int?>? PreferencesUpdated;
    /// <summary>Raised when saved auto fingerings are generated, cleared, or undone for a song.</summary>
    public event Action<string>? SongFingeringsChanged;

    internal bool UseAsyncBackgroundWork
    {
        get; set;
    }
    internal bool IsSelectedSongHydrated => _isSelectedSongHydrated;

    /// <summary>Gets the observable list of visible library songs after search filtering and sorting.</summary>
    public ObservableCollection<LibrarySongItemViewModel> Songs => _songs;
    /// <summary>Gets the observable list of track hand configurations for the selected multi-track song.</summary>
    public ObservableCollection<TrackHandItemViewModel> TrackConfigs => _trackConfigs;
    /// <summary>Gets the available sort orders shown in the library sort selector.</summary>
    public IReadOnlyList<LibrarySortOrder> SortOptions { get; private set; } = CreateSortOptions();

    /// <summary>Gets or sets the search query filtering the song library by title or file name.</summary>
    [ObservableProperty] private string _searchQuery = string.Empty;
    /// <summary>Gets or sets the active sort order applied to the song library.</summary>
    [ObservableProperty] private LibrarySortOrder _selectedSortOrder;
    /// <summary>Gets a value indicating whether <see cref="SearchQuery"/> is non-empty.</summary>
    [ObservableProperty] private bool _hasSearchQuery;
    /// <summary>Gets a value indicating whether any songs match the active search query.</summary>
    [ObservableProperty] private bool _hasMatchingSongs;
    /// <summary>Gets a value indicating whether the library has songs but none match the active search query.</summary>
    [ObservableProperty] private bool _isSearchEmpty;
    /// <summary>Gets the total number of songs in the library regardless of active search filtering.</summary>
    [ObservableProperty] private int _totalSongCount;
    /// <summary>Gets or sets the currently selected song in the library list.</summary>
    [ObservableProperty] private LibrarySongItemViewModel? _selectedSong;
    /// <summary>Gets a value indicating whether at least one song exists in the library.</summary>
    [ObservableProperty] private bool _hasSongs;
    /// <summary>Gets a value indicating whether a song is currently selected.</summary>
    [ObservableProperty] private bool _hasSelectedSong;
    /// <summary>Gets a value indicating whether the selected song uses single-track pitch splitting.</summary>
    [ObservableProperty] private bool _usesPitchSplit;
    /// <summary>Gets a value indicating whether the selected song exposes multi-track hand selection.</summary>
    [ObservableProperty] private bool _isMultiTrackConfig;
    /// <summary>Gets or sets the active pitch split point (0–127) for single-track songs.</summary>
    [ObservableProperty] private int _splitPoint = HandSplitter.DefaultSplitPoint;
    /// <summary>Gets the formatted pitch split point label.</summary>
    [ObservableProperty] private string _splitPointLabel = "C4 (MIDI 60)";
    /// <summary>Gets or sets a value indicating whether an import status or error banner is visible.</summary>
    [ObservableProperty] private bool _hasBanner;
    /// <summary>Gets or sets the text displayed inside the library banner.</summary>
    [ObservableProperty] private string _bannerMessage = string.Empty;
    /// <summary>Gets or sets a value indicating whether the current banner represents an error.</summary>
    [ObservableProperty] private bool _isBannerError;
    /// <summary>Gets or sets a value indicating whether the current banner represents a non-fatal warning.</summary>
    [ObservableProperty] private bool _isBannerWarning;
    /// <summary>Gets a value indicating whether the active library banner exposes an Undo action button.</summary>
    [ObservableProperty] private bool _canUndoBannerAction;
    /// <summary>Gets the localized fingering status tag text for the currently selected song.</summary>
    [ObservableProperty] private string _selectedSongFingeringStatusText = LocalizationService.GetString("Library_FingeringsStatusNone");
    /// <summary>Gets a value indicating whether the currently selected song has saved auto-generated fingerings.</summary>
    [ObservableProperty] private bool _selectedSongHasAutoFingerings;

    /// <summary>Updates the default Auto Fingering hand size and search depth sourced from <see cref="AppSettings"/>.</summary>
    public void SetAutoFingeringDefaults(HandSize handSize, int depth)
    {
        _defaultAutoFingeringHandSize = Enum.IsDefined(handSize) ? handSize : AppSettings.DefaultAutoFingeringHandSize;
        _defaultAutoFingeringDepth = AutoFingeringOptions.NormalizeDepth(depth);
    }

    /// <summary>Updates the default split point sourced from <see cref="AppSettings.SplitPoint"/>.</summary>
    public void SetDefaultSplitPoint(int splitPoint)
    {
        _defaultSplitPoint = Math.Clamp(splitPoint, 0, 127);
        if (SelectedSong is not null && !SelectedSong.Entry.SplitPoint.HasValue && UsesPitchSplit)
        {
            _suppressPreferencePersistence = true;
            SplitPoint = _defaultSplitPoint;
            _suppressPreferencePersistence = false;
        }
    }

    /// <summary>Reloads all entries from <see cref="LibraryService"/> while preserving selection when possible.</summary>
    public void RefreshSongs(string? selectEntryId = null) => RefreshSongsInternal(selectEntryId, hydrateSelection: true);

    /// <summary>Asynchronously reloads all entries from <see cref="LibraryService"/> while preserving selection when possible.</summary>
    public async Task RefreshSongsAsync(string? selectEntryId = null, CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }
        IReadOnlyList<LibraryEntry> entries = await _libraryService.GetAllAsync(cancellationToken).ConfigureAwait(true);
        if (!_disposed)
        {
            ApplyLoadedEntries(entries, selectEntryId ?? SelectedSong?.Id, hydrateSelection: true);
        }
    }

    /// <summary>Updates <see cref="SelectedSortOrder"/> from externally persisted settings without re-saving.</summary>
    public void ApplyExternalSortOrder(LibrarySortOrder sortOrder)
    {
        LibrarySortOrder normalized = Enum.IsDefined(sortOrder) ? sortOrder : LibrarySortOrder.Default;
        if (SelectedSortOrder == normalized)
        {
            return;
        }
        _suppressSortPersistence = true;
        try
        {
            SelectedSortOrder = normalized;
        }
        finally
        {
            _suppressSortPersistence = false;
        }
    }

    /// <summary>Refreshes culture-sensitive and localized labels across library items.</summary>
    public void RefreshLocalizedStrings()
    {
        for (int i = 0; i < _allSongs.Count; i++)
        {
            _allSongs[i].RefreshLocalizedLabels();
        }
        for (int i = 0; i < _trackConfigs.Count; i++)
        {
            _trackConfigs[i].RefreshLocalizedLabels();
        }

        LibrarySortOrder currentSortOrder = SelectedSortOrder;
        _suppressSortPersistence = true;
        try
        {
            SortOptions = CreateSortOptions();
            OnPropertyChanged(nameof(SortOptions));
            SelectedSortOrder = currentSortOrder;
            OnPropertyChanged(nameof(SelectedSortOrder));
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SelectedSortOrder)));
        }
        finally
        {
            _suppressSortPersistence = false;
        }

        if (SelectedSortOrder is LibrarySortOrder.TitleAscending or LibrarySortOrder.TitleDescending)
        {
            ApplyFilterAndSort();
        }
        UpdateSelectedSongFingeringStatus();
    }

    /// <summary>Hydrates track metadata and hand split configuration for <see cref="SelectedSong"/> if deferred.</summary>
    public void EnsureSelectedSongHydrated()
    {
        if (SelectedSong is not null && !_isSelectedSongHydrated)
        {
            HydrateSongItem(SelectedSong);
        }
    }

    private void RefreshSongsInternal(string? selectEntryId, bool hydrateSelection) =>
        ApplyLoadedEntries(_libraryService.GetAll(), selectEntryId ?? SelectedSong?.Id, hydrateSelection);

    private void ApplyLoadedEntries(IReadOnlyList<LibraryEntry> entries, string? targetId, bool hydrateSelection)
    {
        _allSongs.Clear();
        for (int i = 0; i < entries.Count; i++)
        {
            LibraryEntry entry = entries[i];
            if (_songById.TryGetValue(entry.Id, out LibrarySongItemViewModel? existing))
            {
                existing.OriginalIndex = i;
                if (!Equals(existing.Entry, entry))
                {
                    existing.UpdateFrom(entry);
                }
                _allSongs.Add(existing);
            }
            else
            {
                var created = new LibrarySongItemViewModel(entry)
                {
                    OriginalIndex = i
                };
                _allSongs.Add(created);
            }
        }

        _songById.Clear();
        for (int i = 0; i < _allSongs.Count; i++)
        {
            LibrarySongItemViewModel item = _allSongs[i];
            _songById[item.Id] = item;
        }

        HasSongs = _allSongs.Count > 0;
        TotalSongCount = _allSongs.Count;
        PopulateFilteredBuffer();

        LibrarySongItemViewModel? toSelect = null;
        if (targetId is not null)
        {
            for (int i = 0; i < _filteredBuffer.Count; i++)
            {
                if (string.Equals(_filteredBuffer[i].Id, targetId, StringComparison.Ordinal))
                {
                    toSelect = _filteredBuffer[i];
                    break;
                }
            }
        }
        toSelect ??= _filteredBuffer.Count > 0 ? _filteredBuffer[0] : null;

        if (toSelect is not null && ReferenceEquals(SelectedSong, toSelect))
        {
            _preservingSelectionDuringSync = true;
            try
            {
                _songs.SyncTo(_filteredBuffer);
                HasMatchingSongs = _songs.Count > 0;
                IsSearchEmpty = HasSongs && _songs.Count == 0;
                if (!ReferenceEquals(SelectedSong, toSelect))
                {
                    SelectedSong = toSelect;
                    ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SelectedSong)));
                }
            }
            finally
            {
                _preservingSelectionDuringSync = false;
            }

            if (hydrateSelection && !_isSelectedSongHydrated)
            {
                if (UseAsyncBackgroundWork)
                {
                    _ = HydrateSelectedSongAsync();
                }
                else
                {
                    HydrateSongItem(toSelect);
                }
            }
        }
        else
        {
            _songs.SyncTo(_filteredBuffer);
            HasMatchingSongs = _songs.Count > 0;
            IsSearchEmpty = HasSongs && _songs.Count == 0;
            _deferNextSelectionHydration = !hydrateSelection;
            try
            {
                SelectedSong = toSelect;
            }
            finally { _deferNextSelectionHydration = false; }
        }
    }

    /// <summary>Refreshes a single song's stats from persisted storage.</summary>
    public void RefreshSongEntry(string entryId)
    {
        if (!string.IsNullOrWhiteSpace(entryId) && _libraryService.GetById(entryId) is { } updated)
        {
            ApplyUpdatedEntry(updated);
        }
    }

    internal void ApplyUpdatedEntry(LibraryEntry updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        if (!_songById.TryGetValue(updated.Id, out LibrarySongItemViewModel? item))
        {
            return;
        }
        item.UpdateFrom(updated);
        if (ReferenceEquals(SelectedSong, item))
        {
            UpdateSelectedSongFingeringStatus();
        }
        if (SelectedSortOrder is LibrarySortOrder.RecentlyPracticed or LibrarySortOrder.BestScoreDescending)
        {
            ApplyFilterAndSort();
        }
    }

    internal void ApplyFilterAndSort()
    {
        PopulateFilteredBuffer();
        LibrarySongItemViewModel? preserved = SelectedSong;
        if (preserved is not null && _filteredBuffer.Contains(preserved))
        {
            _preservingSelectionDuringSync = true;
            try
            {
                _songs.SyncTo(_filteredBuffer);
                HasMatchingSongs = _songs.Count > 0;
                IsSearchEmpty = HasSongs && _songs.Count == 0;
                if (!ReferenceEquals(SelectedSong, preserved))
                {
                    SelectedSong = preserved;
                    ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SelectedSong)));
                }
            }
            finally
            {
                _preservingSelectionDuringSync = false;
            }
        }
        else
        {
            _songs.SyncTo(_filteredBuffer);
            HasMatchingSongs = _songs.Count > 0;
            IsSearchEmpty = HasSongs && _songs.Count == 0;
            if (SelectedSong is not null)
            {
                SelectedSong = null;
            }
        }
    }

    private void PopulateFilteredBuffer()
    {
        _filteredBuffer.Clear();
        string query = SearchQuery;
        for (int i = 0; i < _allSongs.Count; i++)
        {
            LibrarySongItemViewModel item = _allSongs[i];
            if (MatchesQuery(item.Entry, query))
            {
                _filteredBuffer.Add(item);
            }
        }

        if (SelectedSortOrder != LibrarySortOrder.Default && _filteredBuffer.Count > 1)
        {
            _filteredBuffer.Sort(GetComparison(SelectedSortOrder));
        }
    }

    internal static bool MatchesQuery(LibraryEntry entry, string? query)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ReadOnlySpan<char> remaining = query.AsSpan().Trim();
        if (remaining.IsEmpty)
        {
            return true;
        }

        ReadOnlySpan<char> title = entry.Title.AsSpan();
        ReadOnlySpan<char> fileName = entry.FileName.AsSpan();
        while (!remaining.IsEmpty)
        {
            int sep = remaining.IndexOfAny(SearchWhitespace);
            ReadOnlySpan<char> token;
            if (sep < 0)
            {
                token = remaining;
                remaining = ReadOnlySpan<char>.Empty;
            }
            else
            {
                token = remaining[..sep];
                remaining = remaining[(sep + 1)..].TrimStart();
            }

            if (token.IsEmpty)
            {
                continue;
            }

            if (!title.Contains(token, StringComparison.OrdinalIgnoreCase)
                && !fileName.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    internal static Comparison<LibrarySongItemViewModel> GetComparison(LibrarySortOrder sortOrder) => sortOrder switch
    {
        LibrarySortOrder.TitleAscending => TitleAscComparison,
        LibrarySortOrder.TitleDescending => TitleDescComparison,
        LibrarySortOrder.RecentlyPracticed => RecentlyPracticedComparison,
        LibrarySortOrder.BestScoreDescending => BestScoreDescComparison,
        LibrarySortOrder.DurationAscending => DurationAscComparison,
        LibrarySortOrder.DurationDescending => DurationDescComparison,
        LibrarySortOrder.RecentlyAdded => RecentlyAddedComparison,
        _ => DefaultComparison
    };

    internal static IComparer<LibrarySongItemViewModel> GetComparer(LibrarySortOrder sortOrder) => sortOrder switch
    {
        LibrarySortOrder.TitleAscending => TitleAscComparer,
        LibrarySortOrder.TitleDescending => TitleDescComparer,
        LibrarySortOrder.RecentlyPracticed => RecentlyPracticedComparer,
        LibrarySortOrder.BestScoreDescending => BestScoreDescComparer,
        LibrarySortOrder.DurationAscending => DurationAscComparer,
        LibrarySortOrder.DurationDescending => DurationDescComparer,
        LibrarySortOrder.RecentlyAdded => RecentlyAddedComparer,
        _ => DefaultComparer
    };

    private static LibrarySortOrder[] CreateSortOptions() =>
    [
        LibrarySortOrder.Default,
        LibrarySortOrder.TitleAscending,
        LibrarySortOrder.TitleDescending,
        LibrarySortOrder.RecentlyPracticed,
        LibrarySortOrder.BestScoreDescending,
        LibrarySortOrder.DurationAscending,
        LibrarySortOrder.DurationDescending,
        LibrarySortOrder.RecentlyAdded
    ];

    partial void OnSearchQueryChanged(string value)
    {
        if (value is null)
        {
            SearchQuery = string.Empty;
            return;
        }
        HasSearchQuery = !string.IsNullOrEmpty(value);
        ApplyFilterAndSort();
    }

    partial void OnSelectedSortOrderChanged(LibrarySortOrder value)
    {
        if (!Enum.IsDefined(value))
        {
            _suppressSortPersistence = true;
            try
            {
                SelectedSortOrder = LibrarySortOrder.Default;
                OnPropertyChanged(nameof(SelectedSortOrder));
                ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SelectedSortOrder)));
            }
            finally
            {
                _suppressSortPersistence = false;
            }
            return;
        }

        if (!_suppressSortPersistence)
        {
            _onSortOrderChanged?.Invoke(value);
        }
        ApplyFilterAndSort();
    }

    /// <summary>Validates and imports one or more MIDI files into the library.</summary>
    public int ImportFiles(IEnumerable<string> filePaths)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        List<string> paths = CollectNonBlankPaths(filePaths);
        if (paths.Count == 0)
        {
            return 0;
        }
        int imported = SummarizeImportResults(paths, _libraryService.ImportFiles(paths), out string? lastId, out List<string> warnings, out List<string> errors);
        if (imported > 0)
        {
            RefreshSongs(lastId);
        }
        ApplyImportBanner(imported, warnings, errors);
        return imported;
    }

    /// <summary>Asynchronously validates and imports one or more MIDI files in parallel.</summary>
    public async Task<int> ImportFilesAsync(IEnumerable<string> filePaths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        List<string> paths = CollectNonBlankPaths(filePaths);
        if (paths.Count == 0)
        {
            return 0;
        }
        IReadOnlyList<SongImportResult> results = await _libraryService.ImportFilesAsync(paths, cancellationToken).ConfigureAwait(true);
        if (_disposed)
        {
            return 0;
        }
        int imported = SummarizeImportResults(paths, results, out string? lastId, out List<string> warnings, out List<string> errors);
        if (imported > 0)
        {
            IReadOnlyList<LibraryEntry> entries = await _libraryService.GetAllAsync(cancellationToken).ConfigureAwait(true);
            if (_disposed)
            {
                return imported;
            }
            ApplyLoadedEntries(entries, lastId, hydrateSelection: true);
        }
        ApplyImportBanner(imported, warnings, errors);
        return imported;
    }

    /// <summary>Displays an error banner when file picker or drag-and-drop import fails unexpectedly.</summary>
    public void ReportImportError(string message)
    {
        _fingeringUndoState = null;
        CanUndoBannerAction = false;
        IsBannerWarning = false;
        IsBannerError = true;
        BannerMessage = string.IsNullOrWhiteSpace(message) ? "Could not import the selected MIDI file(s)." : message;
        HasBanner = true;
    }

    private static List<string> CollectNonBlankPaths(IEnumerable<string> filePaths)
    {
        var paths = new List<string>();
        foreach (string p in filePaths)
        {
            if (!string.IsNullOrWhiteSpace(p))
            {
                paths.Add(p);
            }
        }
        return paths;
    }

    private static int SummarizeImportResults(
        List<string> paths, IReadOnlyList<SongImportResult> results,
        out string? lastImportedId, out List<string> warnings, out List<string> errors)
    {
        int importedCount = 0;
        lastImportedId = null;
        warnings = [];
        errors = [];
        for (int i = 0; i < results.Count; i++)
        {
            SongImportResult r = results[i];
            if (r.IsSuccess && r.Song is not null)
            {
                importedCount++;
                lastImportedId = r.Song.Id;
                if (!string.IsNullOrWhiteSpace(r.WarningMessage))
                {
                    warnings.Add($"{r.Song.Title}: {r.WarningMessage}");
                }
            }
            else
            {
                errors.Add($"{Path.GetFileName(paths[i])}: {(string.IsNullOrWhiteSpace(r.ErrorMessage) ? "Failed to import MIDI file." : r.ErrorMessage)}");
            }
        }
        return importedCount;
    }

    private void ApplyImportBanner(int importedCount, List<string> warnings, List<string> errors)
    {
        if (errors.Count > 0)
        {
            SetBanner(string.Join(" | ", errors), isError: true, isWarning: false);
        }
        else if (warnings.Count > 0)
        {
            SetBanner(string.Join(" | ", warnings), isError: false, isWarning: true);
        }
        else if (importedCount > 0)
        {
            SetBanner(importedCount == 1 ? "Imported 1 song into your library." : $"Imported {importedCount} songs into your library.", isError: false, isWarning: false);
        }
    }

    /// <summary>Shows a dismissible warning banner at the top of the Library page.</summary>
    public void ShowWarningBanner(string message) => SetBanner(message, isError: false, isWarning: true);

    private void SetBanner(string msg, bool isError, bool isWarning, bool canUndo = false)
    {
        if (!canUndo)
        {
            _fingeringUndoState = null;
        }
        CanUndoBannerAction = canUndo;
        IsBannerError = isError;
        IsBannerWarning = isWarning;
        BannerMessage = msg;
        HasBanner = true;
    }

    [RelayCommand]
    private void ClearSearch()
    {
        if (!string.IsNullOrEmpty(SearchQuery))
        {
            SearchQuery = string.Empty;
        }
    }

    [RelayCommand]
    private void DismissBanner()
    {
        _fingeringUndoState = null;
        CanUndoBannerAction = false;
        HasBanner = false;
        BannerMessage = string.Empty;
        IsBannerError = false;
        IsBannerWarning = false;
    }

    /// <summary>Creates an <see cref="AutoFingeringDialogViewModel"/> pre-populated for <see cref="SelectedSong"/>.</summary>
    public async Task<AutoFingeringDialogViewModel?> CreateAutoFingeringDialogViewModelAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || SelectedSong is not { } item)
        {
            return null;
        }

        if (!_isSelectedSongHydrated || _selectedSongModel is null || !string.Equals(_selectedSongModel.Id, item.Id, StringComparison.Ordinal))
        {
            if (UseAsyncBackgroundWork)
            {
                await HydrateSelectedSongAsync(cancellationToken).ConfigureAwait(true);
            }
            else
            {
                HydrateSongItem(item);
            }
        }

        if (_disposed || !ReferenceEquals(SelectedSong, item) || _selectedSongModel is not { } model)
        {
            return null;
        }

        int splitPoint = string.Equals(_pendingSplitSongId, item.Id, StringComparison.Ordinal) && _pendingSplitPoint.HasValue
            ? _pendingSplitPoint.Value
            : (item.Entry.SplitPoint ?? _defaultSplitPoint);
        HandSplitResult split = HandSplitter.Split(model, item.Entry.TrackHandOverrides, splitPoint);
        HandAssignment[] handsCopy = new HandAssignment[split.NoteHands.Count];
        for (int i = 0; i < handsCopy.Length; i++)
        {
            handsCopy[i] = split.NoteHands[i];
        }

        IReadOnlyDictionary<int, byte>? savedSidecar = UseAsyncBackgroundWork
            ? await _libraryService.LoadSongFingeringsAsync(item.Id, cancellationToken).ConfigureAwait(true)
            : _libraryService.LoadSongFingerings(item.Id);

        if (_disposed || !ReferenceEquals(SelectedSong, item))
        {
            return null;
        }

        IReadOnlyDictionary<int, byte>? activeFingerings = savedSidecar ?? model.NoteFingerings;
        return new AutoFingeringDialogViewModel(
            model,
            handsCopy,
            activeFingerings,
            _defaultAutoFingeringHandSize,
            _defaultAutoFingeringDepth);
    }

    /// <summary>Persists generated Auto Fingering output for <paramref name="songId"/> and shows a Library InfoBar with Undo.</summary>
    public async Task ApplyAutoFingeringResultAsync(string songId, AutoFingeringResult result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (_disposed || string.IsNullOrWhiteSpace(songId))
        {
            return;
        }

        LibraryEntry? previousEntry = UseAsyncBackgroundWork
            ? await _libraryService.GetByIdAsync(songId, cancellationToken).ConfigureAwait(true)
            : _libraryService.GetById(songId);
        IReadOnlyDictionary<int, byte>? previousSidecar = previousEntry is { HasAutoFingerings: true }
            ? (UseAsyncBackgroundWork
                ? await _libraryService.LoadSongFingeringsAsync(songId, cancellationToken).ConfigureAwait(true)
                : _libraryService.LoadSongFingerings(songId))
            : null;
        if (_disposed)
        {
            return;
        }

        _fingeringUndoState = new LibraryFingeringUndoState(
            songId,
            previousEntry?.HasAutoFingerings ?? false,
            previousSidecar is not null ? new Dictionary<int, byte>(previousSidecar) : null,
            previousEntry?.AutoFingeringHandSize,
            previousEntry?.AutoFingeringDepth);

        bool saved = UseAsyncBackgroundWork
            ? await _libraryService.SaveSongFingeringsAsync(songId, result.Fingerings, result.HandSize, result.Depth, cancellationToken).ConfigureAwait(true)
            : _libraryService.SaveSongFingerings(songId, result.Fingerings, result.HandSize, result.Depth);
        if (_disposed || !saved)
        {
            return;
        }

        LibraryEntry? refreshed = UseAsyncBackgroundWork
            ? await _libraryService.GetByIdAsync(songId, cancellationToken).ConfigureAwait(true)
            : _libraryService.GetById(songId);
        if (_disposed)
        {
            return;
        }
        if (refreshed is not null)
        {
            ApplyUpdatedEntry(refreshed);
        }

        SongFingeringsChanged?.Invoke(songId);
        SetBanner(
            LocalizationService.Format(
                "Library_FingeringsGeneratedFormat",
                result.AnnotatedNoteCount.ToString(CultureInfo.CurrentCulture),
                result.HandSize),
            isError: false,
            isWarning: false,
            canUndo: true);
    }

    /// <summary>Clears saved auto fingerings for <see cref="SelectedSong"/> and enables Undo via the Library InfoBar.</summary>
    [RelayCommand]
    public async Task ClearSelectedSongFingeringsAsync()
    {
        if (_disposed || SelectedSong is not { } item || !item.Entry.HasAutoFingerings)
        {
            return;
        }

        string songId = item.Id;
        LibraryEntry previousEntry = item.Entry;
        IReadOnlyDictionary<int, byte>? previousSidecar = UseAsyncBackgroundWork
            ? await _libraryService.LoadSongFingeringsAsync(songId).ConfigureAwait(true)
            : _libraryService.LoadSongFingerings(songId);
        if (_disposed)
        {
            return;
        }

        _fingeringUndoState = new LibraryFingeringUndoState(
            songId,
            HadAutoFingerings: true,
            previousSidecar is not null ? new Dictionary<int, byte>(previousSidecar) : null,
            previousEntry.AutoFingeringHandSize,
            previousEntry.AutoFingeringDepth);

        bool cleared = UseAsyncBackgroundWork
            ? await _libraryService.ClearSongFingeringsAsync(songId).ConfigureAwait(true)
            : _libraryService.ClearSongFingerings(songId);
        if (_disposed || !cleared)
        {
            return;
        }

        LibraryEntry? refreshed = UseAsyncBackgroundWork
            ? await _libraryService.GetByIdAsync(songId).ConfigureAwait(true)
            : _libraryService.GetById(songId);
        if (_disposed)
        {
            return;
        }
        if (refreshed is not null)
        {
            ApplyUpdatedEntry(refreshed);
        }

        SongFingeringsChanged?.Invoke(songId);
        SetBanner(LocalizationService.GetString("Library_FingeringsCleared"), isError: false, isWarning: false, canUndo: true);
    }

    /// <summary>Undoes the most recent Auto Fingering generation or clear performed from the Library inspector.</summary>
    [RelayCommand]
    public async Task UndoLastFingeringChangeAsync()
    {
        if (_disposed || _fingeringUndoState is not { } undo)
        {
            return;
        }

        _fingeringUndoState = null;
        if (undo.HadAutoFingerings && undo.SavedFingerings is not null)
        {
            HandSize size = undo.HandSize ?? _defaultAutoFingeringHandSize;
            int depth = undo.Depth ?? _defaultAutoFingeringDepth;
            _ = UseAsyncBackgroundWork
                ? await _libraryService.SaveSongFingeringsAsync(undo.SongId, undo.SavedFingerings, size, depth).ConfigureAwait(true)
                : _libraryService.SaveSongFingerings(undo.SongId, undo.SavedFingerings, size, depth);
        }
        else
        {
            _ = UseAsyncBackgroundWork
                ? await _libraryService.ClearSongFingeringsAsync(undo.SongId).ConfigureAwait(true)
                : _libraryService.ClearSongFingerings(undo.SongId);
        }

        if (_disposed)
        {
            return;
        }

        LibraryEntry? refreshed = UseAsyncBackgroundWork
            ? await _libraryService.GetByIdAsync(undo.SongId).ConfigureAwait(true)
            : _libraryService.GetById(undo.SongId);
        if (_disposed)
        {
            return;
        }
        if (refreshed is not null)
        {
            ApplyUpdatedEntry(refreshed);
        }

        SongFingeringsChanged?.Invoke(undo.SongId);
        SetBanner(LocalizationService.GetString("Library_FingeringsUndone"), isError: false, isWarning: false, canUndo: false);
    }

    private void UpdateSelectedSongFingeringStatus()
    {
        if (SelectedSong is not { } item)
        {
            SelectedSongHasAutoFingerings = false;
            SelectedSongFingeringStatusText = LocalizationService.GetString("Library_FingeringsStatusNone");
            return;
        }

        if (item.Entry.HasAutoFingerings)
        {
            SelectedSongHasAutoFingerings = true;
            HandSize size = item.Entry.AutoFingeringHandSize ?? HandSize.M;
            SelectedSongFingeringStatusText = LocalizationService.Format("Library_FingeringsStatusAutoFormat", size);
            return;
        }

        SelectedSongHasAutoFingerings = false;
        bool hasOriginal = _selectedSongModel is not null
            && string.Equals(_selectedSongModel.Id, item.Id, StringComparison.Ordinal)
            && _selectedSongModel.NoteFingerings is { Count: > 0 };
        SelectedSongFingeringStatusText = hasOriginal
            ? LocalizationService.GetString("Library_FingeringsStatusOriginal")
            : LocalizationService.GetString("Library_FingeringsStatusNone");
    }

    [RelayCommand]
    private void RemoveSelectedSong()
    {
        if (SelectedSong is not null && _libraryService.Remove(SelectedSong.Id, deleteFile: true))
        {
            RefreshSongs();
        }
    }

    [RelayCommand] private Task PracticeSelectedSong() => SelectedSong is null ? Task.CompletedTask : PracticeSong(SelectedSong);
    [RelayCommand] private Task PracticeSong(LibrarySongItemViewModel? item) => PracticeSongAsync(item);

    /// <summary>Asynchronously loads <paramref name="item"/> and raises <see cref="PracticeRequested"/>.</summary>
    public async Task PracticeSongAsync(LibrarySongItemViewModel? item, CancellationToken cancellationToken = default)
    {
        if (item is null || _disposed)
        {
            return;
        }
        if (!UseAsyncBackgroundWork)
        {
            _practiceCts.Cancel();
            _practiceVersion++;
            SelectedSong = item;
            EnsureSelectedSongHydrated();
            SongModel? syncSong = _selectedSongModel;
            if (syncSong is null)
            {
                string syncPath = _libraryService.GetSongFilePath(item.Entry);
                SongImportResult parsed = ParseSongForHydration(syncPath);
                if (!parsed.IsSuccess || parsed.Song is null)
                {
                    ReportImportError(parsed.ErrorMessage ?? "Could not load the selected MIDI file.");
                    return;
                }
                syncSong = parsed.Song with
                {
                    Id = item.Entry.Id,
                    FilePath = syncPath
                };
            }
            _selectedSongModel = null;
            _isSelectedSongHydrated = false;
            PracticeRequested?.Invoke(syncSong, item.Entry);
            return;
        }

        int version = ++_practiceVersion;
        CancellationTokenSource cts = _practiceCts.Begin(cancellationToken, out CancellationToken ct);
        try
        {
            if (_disposed)
            {
                cts.Cancel();
                return;
            }
            if (!ReferenceEquals(SelectedSong, item))
            {
                _deferNextSelectionHydration = true;
                try
                {
                    SelectedSong = item;
                }
                finally { _deferNextSelectionHydration = false; }
            }
            SongModel? song = _selectedSongModel;
            if (song is null || !string.Equals(song.Id, item.Entry.Id, StringComparison.Ordinal))
            {
                string path = _libraryService.GetSongFilePath(item.Entry);
                Task<SongImportResult> io = Task.Run(() => { ct.ThrowIfCancellationRequested(); return ParseSongForHydration(path); }, ct);
                _backgroundIoTask = io;
                SongImportResult parsed = await io.ConfigureAwait(true);
                if (_disposed || ct.IsCancellationRequested || version != _practiceVersion || !ReferenceEquals(SelectedSong, item))
                {
                    return;
                }
                if (!parsed.IsSuccess || parsed.Song is null)
                {
                    ReportImportError(parsed.ErrorMessage ?? "Could not load the selected MIDI file.");
                    return;
                }
                song = parsed.Song with
                {
                    Id = item.Entry.Id,
                    FilePath = path
                };
            }

            if (_disposed || ct.IsCancellationRequested || version != _practiceVersion || !ReferenceEquals(SelectedSong, item))
            {
                return;
            }
            LibraryEntry entry = string.Equals(_pendingSplitSongId, item.Entry.Id, StringComparison.Ordinal) && _pendingSplitPoint.HasValue
                ? item.Entry with
                {
                    SplitPoint = _pendingSplitPoint
                }
                : item.Entry;
            _selectedSongModel = null;
            _isSelectedSongHydrated = false;
            PracticeRequested?.Invoke(song, entry);
        }
        catch (OperationCanceledException) { }
        finally { _practiceCts.Complete(cts); }
    }

    [RelayCommand]
    private void ResetSplitPointToMiddleC()
    {
        if (UseAsyncBackgroundWork && SelectedSong is not null && !_isSelectedSongHydrated)
        {
            _ = ResetSplitPointAsync();
            return;
        }
        if (!UseAsyncBackgroundWork)
        {
            EnsureSelectedSongHydrated();
        }
        SplitPoint = HandSplitter.DefaultSplitPoint;
    }

    private async Task ResetSplitPointAsync()
    {
        if (SelectedSong is not { } target)
        {
            return;
        }
        await HydrateSelectedSongAsync().ConfigureAwait(true);
        if (!_disposed && ReferenceEquals(SelectedSong, target) && _isSelectedSongHydrated)
        {
            SplitPoint = HandSplitter.DefaultSplitPoint;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _hydrationCts.Cancel();
        _practiceCts.Cancel();
        _splitPersistCts.Cancel();
        if (_backgroundIoTask is { IsCompleted: false } io)
        {
            try
            {
                io.Wait(TimeSpan.FromMilliseconds(500));
            }
            catch { }
        }
        _selectedSongModel = null;
    }

    /// <summary>Asynchronously imports and hand-splits the currently selected song off the UI thread.</summary>
    public async Task HydrateSelectedSongAsync(CancellationToken cancellationToken = default)
    {
        LibrarySongItemViewModel? item = SelectedSong;
        if (item is null || _disposed)
        {
            return;
        }
        CancellationTokenSource cts = _hydrationCts.Begin(cancellationToken, out CancellationToken ct);
        int version = ++_hydrationVersion;
        string path = _libraryService.GetSongFilePath(item.Entry);
        int defaultSplit = _defaultSplitPoint;
        try
        {
            if (_disposed)
            {
                cts.Cancel();
                return;
            }
            Task<(SongImportResult, SongModel?, HandSplitResult?, TrackHandItemViewModel[]?)> io = Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                SongImportResult imp = ParseSongForHydration(path);
                if (!imp.IsSuccess || imp.Song is null)
                {
                    return (imp, (SongModel?)null, (HandSplitResult?)null, (TrackHandItemViewModel[]?)null);
                }
                SongModel m = imp.Song with
                {
                    Id = item.Entry.Id,
                    FilePath = path
                };
                HandSplitResult sp = HandSplitter.Split(m, item.Entry.TrackHandOverrides, item.Entry.SplitPoint ?? defaultSplit);
                return (imp, m, sp, BuildTrackHandRows(m, sp));
            }, ct);
            _backgroundIoTask = io;
            (SongImportResult res, SongModel? model, HandSplitResult? split, TrackHandItemViewModel[]? rows) = await io.ConfigureAwait(true);

            if (_disposed || ct.IsCancellationRequested || version != _hydrationVersion || !ReferenceEquals(SelectedSong, item))
            {
                return;
            }
            ApplyHydrationResult(item, res, model, split, rows);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_disposed && version == _hydrationVersion && ReferenceEquals(SelectedSong, item))
            {
                ReportImportError($"Could not load selected song: {ex.Message}");
            }
        }
        finally { _hydrationCts.Complete(cts); }
    }

    partial void OnSelectedSongChanged(LibrarySongItemViewModel? value)
    {
        if (_preservingSelectionDuringSync)
        {
            return;
        }
        _hydrationCts.Cancel();
        HasSelectedSong = value is not null;
        if (_trackConfigs.Count > 0)
        {
            _trackConfigs.ReplaceAll([]);
        }
        _selectedSongModel = null;
        _isSelectedSongHydrated = false;
        if (value is null || _deferNextSelectionHydration)
        {
            UsesPitchSplit = false;
            IsMultiTrackConfig = false;
            UpdateSelectedSongFingeringStatus();
            return;
        }
        UpdateSelectedSongFingeringStatus();
        if (UseAsyncBackgroundWork)
        {
            _ = HydrateSelectedSongAsync();
        }
        else
        {
            HydrateSongItem(value);
        }
    }

    private void HydrateSongItem(LibrarySongItemViewModel value)
    {
        _isSelectedSongHydrated = true;
        string path = _libraryService.GetSongFilePath(value.Entry);
        SongImportResult importResult = ParseSongForHydration(path);
        if (!importResult.IsSuccess || importResult.Song is null)
        {
            ApplyHydrationResult(value, importResult, null, null, null);
            return;
        }
        SongModel model = importResult.Song with
        {
            Id = value.Entry.Id,
            FilePath = path
        };
        HandSplitResult split = HandSplitter.Split(model, value.Entry.TrackHandOverrides, value.Entry.SplitPoint ?? _defaultSplitPoint);
        ApplyHydrationResult(value, importResult, model, split, BuildTrackHandRows(model, split));
    }

    private SongImportResult ParseSongForHydration(string path)
        => LibraryService.IsMusicXmlFile(path) ? _musicXmlImporter.ImportFile(path) : _importer.Import(path);

    private TrackHandItemViewModel[] BuildTrackHandRows(SongModel song, HandSplitResult splitResult)
    {
        var rows = new List<TrackHandItemViewModel>(song.Tracks.Count);
        for (int i = 0; i < song.Tracks.Count; i++)
        {
            SongTrack track = song.Tracks[i];
            if (track.NoteCount == 0)
            {
                continue;
            }
            HandAssignment hand = splitResult.TrackHands.TryGetValue(track.TrackIndex, out HandAssignment a) ? a : HandAssignment.Right;
            rows.Add(new TrackHandItemViewModel(track, hand, PersistCurrentHandPreferences));
        }
        return rows.ToArray();
    }

    private void ApplyHydrationResult(
        LibrarySongItemViewModel value, SongImportResult importResult, SongModel? model,
        HandSplitResult? splitResult, TrackHandItemViewModel[]? rows)
    {
        _isSelectedSongHydrated = true;
        if (!importResult.IsSuccess || model is null || splitResult is null)
        {
            UsesPitchSplit = false;
            IsMultiTrackConfig = false;
            SetBanner(importResult.ErrorMessage ?? "Selected song file could not be read from disk.", isError: true, isWarning: false);
            return;
        }

        _selectedSongModel = model;
        _suppressPreferencePersistence = true;
        try
        {
            SplitPoint = splitResult.EffectiveSplitPoint;
            UsesPitchSplit = splitResult.UsesPitchSplit;
            IsMultiTrackConfig = !splitResult.UsesPitchSplit;
            _trackConfigs.ReplaceAll(rows ?? []);
        }
        finally { _suppressPreferencePersistence = false; }
        UpdateSelectedSongFingeringStatus();
    }

    partial void OnSplitPointChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, 127);
        if (clamped != value)
        {
            SplitPoint = clamped;
            return;
        }
        SplitPointLabel = ViewModelHelpers.FormatSplitPointLabel(clamped);
        if (_suppressPreferencePersistence || SelectedSong is null)
        {
            return;
        }
        if (!UseAsyncBackgroundWork)
        {
            PersistCurrentHandPreferences();
            return;
        }
        _pendingSplitSongId = SelectedSong.Id;
        _pendingSplitPoint = clamped;
        int version = ++_splitPersistVersion;
        _ = DebounceAndPersistSplitAsync(SelectedSong.Id, BuildOverridesSnapshot(), clamped, version);
    }

    private async Task DebounceAndPersistSplitAsync(string songId, Dictionary<int, HandAssignment>? overrides, int split, int version)
    {
        CancellationTokenSource cts = _splitPersistCts.Begin(CancellationToken.None, out CancellationToken ct);
        try
        {
            if (_disposed)
            {
                cts.Cancel();
                return;
            }
            await Task.Delay(60, ct).ConfigureAwait(true);
            if (_disposed || ct.IsCancellationRequested || version != _splitPersistVersion)
            {
                return;
            }
            bool saved = await _libraryService.UpdateHandPreferencesAsync(songId, overrides, split, ct).ConfigureAwait(true);
            if (_disposed || ct.IsCancellationRequested || !saved)
            {
                return;
            }
            LibraryEntry? refreshed = await _libraryService.GetByIdAsync(songId, ct).ConfigureAwait(true);
            if (_disposed || ct.IsCancellationRequested)
            {
                return;
            }
            if (refreshed is not null)
            {
                ApplyUpdatedEntry(refreshed);
            }
            if (version == _splitPersistVersion && string.Equals(_pendingSplitSongId, songId, StringComparison.Ordinal))
            {
                _pendingSplitSongId = null;
                _pendingSplitPoint = null;
            }
            PreferencesUpdated?.Invoke(songId, overrides, split);
        }
        catch (OperationCanceledException) { }
        finally { _splitPersistCts.Complete(cts); }
    }

    private Dictionary<int, HandAssignment>? BuildOverridesSnapshot()
    {
        if (!IsMultiTrackConfig || TrackConfigs.Count == 0)
        {
            return null;
        }
        var overrides = new Dictionary<int, HandAssignment>(TrackConfigs.Count);
        for (int i = 0; i < TrackConfigs.Count; i++)
        {
            overrides[TrackConfigs[i].TrackIndex] = TrackConfigs[i].SelectedHand;
        }
        return overrides;
    }

    private void PersistCurrentHandPreferences()
    {
        if (_suppressPreferencePersistence || SelectedSong is null)
        {
            return;
        }
        Dictionary<int, HandAssignment>? overrides = BuildOverridesSnapshot();
        int? split = UsesPitchSplit ? SplitPoint : SelectedSong.Entry.SplitPoint;
        if (_libraryService.UpdateHandPreferences(SelectedSong.Id, overrides, split))
        {
            if (_libraryService.GetById(SelectedSong.Id) is { } refreshed)
            {
                SelectedSong.UpdateFrom(refreshed);
            }
            PreferencesUpdated?.Invoke(SelectedSong.Id, overrides, split);
        }
    }

    private static int CompareTieBreakers(LibrarySongItemViewModel x, LibrarySongItemViewModel y)
    {
        int cmp = x.OriginalIndex.CompareTo(y.OriginalIndex);
        return cmp != 0 ? cmp : string.CompareOrdinal(x.Id, y.Id);
    }

    private static double SafeDuration(double durationMs) => double.IsFinite(durationMs) ? durationMs : 0.0;

    private static double SafeScore(double score) => double.IsFinite(score) ? score : double.NegativeInfinity;

    private static int CompareDefault(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }
        if (x is null)
        {
            return -1;
        }
        if (y is null)
        {
            return 1;
        }
        return CompareTieBreakers(x, y);
    }

    private static int CompareTitleAscending(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }
        if (x is null)
        {
            return -1;
        }
        if (y is null)
        {
            return 1;
        }
        int cmp = CultureInfo.CurrentCulture.CompareInfo.Compare(x.Title, y.Title, CompareOptions.IgnoreCase);
        if (cmp != 0)
        {
            return cmp;
        }
        cmp = StringComparer.OrdinalIgnoreCase.Compare(x.Title, y.Title);
        return cmp != 0 ? cmp : CompareTieBreakers(x, y);
    }

    private static int CompareTitleDescending(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }
        if (x is null)
        {
            return -1;
        }
        if (y is null)
        {
            return 1;
        }
        int cmp = CultureInfo.CurrentCulture.CompareInfo.Compare(y.Title, x.Title, CompareOptions.IgnoreCase);
        if (cmp != 0)
        {
            return cmp;
        }
        cmp = StringComparer.OrdinalIgnoreCase.Compare(y.Title, x.Title);
        return cmp != 0 ? cmp : CompareTieBreakers(x, y);
    }

    private static int CompareRecentlyPracticed(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }
        if (x is null)
        {
            return -1;
        }
        if (y is null)
        {
            return 1;
        }
        DateTime? tx = x.Entry.LastPracticedUtc;
        DateTime? ty = y.Entry.LastPracticedUtc;
        int cmp = ty.HasValue.CompareTo(tx.HasValue);
        if (cmp != 0)
        {
            return cmp;
        }
        if (tx.HasValue && ty.HasValue)
        {
            cmp = ty.Value.CompareTo(tx.Value);
            if (cmp != 0)
            {
                return cmp;
            }
        }
        return CompareTieBreakers(x, y);
    }

    private static int CompareBestScoreDescending(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }
        if (x is null)
        {
            return -1;
        }
        if (y is null)
        {
            return 1;
        }
        double? sx = x.Entry.BestScore;
        double? sy = y.Entry.BestScore;
        int cmp = sy.HasValue.CompareTo(sx.HasValue);
        if (cmp != 0)
        {
            return cmp;
        }
        if (sx.HasValue && sy.HasValue)
        {
            cmp = SafeScore(sy.Value).CompareTo(SafeScore(sx.Value));
            if (cmp != 0)
            {
                return cmp;
            }
        }
        return CompareTieBreakers(x, y);
    }

    private static int CompareDurationAscending(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }
        if (x is null)
        {
            return -1;
        }
        if (y is null)
        {
            return 1;
        }
        int cmp = SafeDuration(x.Entry.DurationMs).CompareTo(SafeDuration(y.Entry.DurationMs));
        return cmp != 0 ? cmp : CompareTieBreakers(x, y);
    }

    private static int CompareDurationDescending(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }
        if (x is null)
        {
            return -1;
        }
        if (y is null)
        {
            return 1;
        }
        int cmp = SafeDuration(y.Entry.DurationMs).CompareTo(SafeDuration(x.Entry.DurationMs));
        return cmp != 0 ? cmp : CompareTieBreakers(x, y);
    }

    private static int CompareRecentlyAdded(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }
        if (x is null)
        {
            return -1;
        }
        if (y is null)
        {
            return 1;
        }
        int cmp = y.Entry.ImportedUtc.CompareTo(x.Entry.ImportedUtc);
        if (cmp != 0)
        {
            return cmp;
        }
        cmp = y.OriginalIndex.CompareTo(x.OriginalIndex);
        return cmp != 0 ? cmp : string.CompareOrdinal(x.Id, y.Id);
    }
}
