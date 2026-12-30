using System.Buffers;
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stavefall.App.Localization;
using Stavefall.Core.Diagnostics;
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
        get;
        set;
    }
    internal CompareInfo SortCompareInfo { get; private set; } = CultureInfo.CurrentCulture.CompareInfo;
    internal byte[] TitleSortKey { get; private set; } = [];
    internal ulong TitleSortPrefix0;
    internal ulong TitleSortPrefix1;
    internal double SortDuration;
    internal double SortBestScore;
    internal bool HasBestScore;
    internal long SortLastPracticedTicks;
    internal bool HasLastPracticed;
    internal long SortImportedTicks;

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
        RefreshSortKey();
        NotifyLabelProperties();
    }

    /// <summary>Updates this view item from a refreshed <see cref="LibraryEntry"/>.</summary>
    public void UpdateFrom(LibraryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        bool titleChanged = Entry is null || !string.Equals(Entry.Title, entry.Title, StringComparison.Ordinal);
        Entry = entry;
        SortDuration = double.IsFinite(entry.DurationMs) ? entry.DurationMs : 0.0;
        HasBestScore = entry.BestScore.HasValue;
        SortBestScore = entry.BestScore is double s && double.IsFinite(s) ? s : double.NegativeInfinity;
        HasLastPracticed = entry.LastPracticedUtc.HasValue;
        SortLastPracticedTicks = entry.LastPracticedUtc?.Ticks ?? long.MinValue;
        SortImportedTicks = entry.ImportedUtc.Ticks;
        CompareInfo ci = CultureInfo.CurrentCulture.CompareInfo;
        if (titleChanged || !ReferenceEquals(SortCompareInfo, ci))
        {
            RefreshSortKey(ci);
        }
        OnPropertyChanged(nameof(Entry));
        OnPropertyChanged(nameof(Title));
        NotifyLabelProperties();
    }

    private void NotifyLabelProperties()
    {
        OnPropertyChanged(nameof(PracticeSongTitleLabel));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(TrackCountText));
        OnPropertyChanged(nameof(NoteCountText));
        OnPropertyChanged(nameof(LastPracticedText));
        OnPropertyChanged(nameof(BestScoreText));
    }

    internal void RefreshSortKey(CompareInfo? compareInfo = null)
    {
        CompareInfo ci = compareInfo ?? CultureInfo.CurrentCulture.CompareInfo;
        SortCompareInfo = ci;
        byte[] keyData = ci.GetSortKey(Entry.Title, CompareOptions.IgnoreCase).KeyData;
        TitleSortKey = keyData;
        TitleSortPrefix0 = PackSortPrefix(keyData, 0);
        TitleSortPrefix1 = PackSortPrefix(keyData, 8);
    }

    private static ulong PackSortPrefix(byte[] data, int offset)
    {
        int rem = data.Length - offset;
        if (rem <= 0)
        {
            return 0;
        }
        ulong prefix = 0;
        int n = Math.Min(8, rem);
        for (int i = 0; i < n; i++)
        {
            prefix = (prefix << 8) | data[offset + i];
        }
        return prefix << ((8 - n) * 8);
    }

    private static string FormatDuration(double durationMs) =>
        !double.IsFinite(durationMs) || durationMs <= 0
            ? "00:00"
            : TimeSpan.FromMilliseconds(durationMs) is var ts ? $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}" : "00:00";
}

/// <summary>Editable track-to-hand assignment row shown for multi-track songs in <see cref="LibraryViewModel"/>.</summary>
public sealed partial class TrackHandItemViewModel : ObservableObject
{
    private readonly Action _onChanged;
    private readonly bool _usesDefaultTrackName;
    private bool _suppressNotify;

    /// <summary>Initializes a new instance of <see cref="TrackHandItemViewModel"/>.</summary>
    public TrackHandItemViewModel(SongTrack track, HandAssignment initialHand, Action onChanged)
    {
        ArgumentNullException.ThrowIfNull(track);
        _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));
        TrackIndex = track.TrackIndex;
        _usesDefaultTrackName = string.IsNullOrWhiteSpace(track.Name);
        TrackName = _usesDefaultTrackName
            ? LocalizationService.Format("Library_TrackDefaultNameFormat", (track.TrackIndex + 1).ToString(CultureInfo.CurrentCulture))
            : track.Name;
        NoteCount = track.NoteCount;
        PitchRangeText = track.NoteCount > 0 ? $"{ViewModelHelpers.FormatNoteName(track.MinPitch)}–{ViewModelHelpers.FormatNoteName(track.MaxPitch)}" : "—";
        _suppressNotify = true;
        SelectedHand = initialHand;
        _suppressNotify = false;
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
        private set;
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
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedHandItem))]
    public partial HandAssignment SelectedHand
    {
        get; set;
    }

    /// <summary>Gets or sets the boxed hand assignment for null-safe WinUI <c>ComboBox.SelectedItem</c> two-way <c>x:Bind</c>.</summary>
    public object? SelectedHandItem
    {
        get => SelectedHand;
        set
        {
            if (value is HandAssignment hand)
            {
                SelectedHand = hand;
            }
        }
    }

    /// <summary>Refreshes localized display labels for this track row.</summary>
    public void RefreshLocalizedLabels()
    {
        if (_usesDefaultTrackName)
        {
            TrackName = LocalizationService.Format("Library_TrackDefaultNameFormat", (TrackIndex + 1).ToString(CultureInfo.CurrentCulture));
            OnPropertyChanged(nameof(TrackName));
        }
        HandAssignment currentHand = SelectedHand;
        _suppressNotify = true;
        try
        {
            AvailableHands = [HandAssignment.Right, HandAssignment.Left, HandAssignment.Ignored];
            OnPropertyChanged(nameof(AvailableHands));
            SelectedHand = currentHand;
            OnPropertyChanged(nameof(SelectedHand));
            OnPropertyChanged(nameof(SelectedHandItem));
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SelectedHandItem)));
        }
        finally
        {
            _suppressNotify = false;
        }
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
    private const string LogCategory = "LibraryViewModel";
    private static readonly SearchValues<char> SearchWhitespace = SearchValues.Create(" \t\r\n");
    private static readonly Comparison<LibrarySongItemViewModel>[] SortComparisons =
    [
        CompareDefault, CompareTitleAscending, CompareTitleDescending, CompareRecentlyPracticed,
        CompareBestScoreDescending, CompareDurationAscending, CompareDurationDescending, CompareRecentlyAdded
    ];
    private static readonly IComparer<LibrarySongItemViewModel>[] SortComparers =
        Array.ConvertAll(SortComparisons, static c => (IComparer<LibrarySongItemViewModel>)Comparer<LibrarySongItemViewModel>.Create(c));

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
    private int _defaultAutoFingeringDepth = AppSettings.DefaultAutoFingeringDepthSetting;
    private HandSize _defaultAutoFingeringHandSize = AppSettings.DefaultAutoFingeringHandSize;
    private AutoFingeringHandScope _defaultAutoFingeringHandScope = AppSettings.DefaultAutoFingeringHandScopeSetting;
    private bool _suppressPreferencePersistence;
    private bool _suppressSortPersistence;
    private bool _preservingSelectionDuringSync;
    private bool _deferNextSelectionHydration;
    private bool _isSelectedSongHydrated;
    private bool _initializing;
    private SongModel? _selectedSongModel;
    private LibraryFingeringUndoState? _fingeringUndoState;
    private CtsSlot _hydrationCts;
    private CtsSlot _practiceCts;
    private CtsSlot _splitPersistCts;
    private int _hydrationVersion;
    private int _practiceVersion;
    private int _splitPersistVersion;
    private string? _pendingSplitSongId;
    private int? _pendingSplitPoint;
    private Dictionary<int, HandAssignment>? _pendingSplitOverrides;
    private volatile bool _disposed;

    private sealed record LibraryFingeringUndoState(
        string SongId,
        bool HadAutoFingerings,
        IReadOnlyDictionary<int, byte>? SavedFingerings,
        HandSize? HandSize,
        int? Depth,
        AutoFingeringHandScope? HandScope);

    /// <summary>Initializes a new instance of <see cref="LibraryViewModel"/>.</summary>
    public LibraryViewModel(LibraryService libraryService, MidiFileImporter? importer = null, bool deferInitialSelectionHydration = false)
        : this(libraryService, importer, deferInitialSelectionHydration, LibrarySortOrder.Default, null)
    {
    }

    /// <summary>Initializes a new instance of <see cref="LibraryViewModel"/> with an initial sort order and persistence callback.</summary>
    public LibraryViewModel(LibraryService libraryService, MidiFileImporter? importer, bool deferInitialSelectionHydration, LibrarySortOrder initialSortOrder, Action<LibrarySortOrder>? onSortOrderChanged = null)
    {
        _libraryService = libraryService ?? throw new ArgumentNullException(nameof(libraryService));
        _importer = importer ?? new MidiFileImporter();
        _onSortOrderChanged = onSortOrderChanged;
        _initializing = true;
        _suppressSortPersistence = true;
        try
        {
            SelectedSortOrder = Enum.IsDefined(initialSortOrder) ? initialSortOrder : LibrarySortOrder.Default;
        }
        finally
        {
            _suppressSortPersistence = false;
            _initializing = false;
        }
        ApplyLoadedEntries(_libraryService.GetAll(), SelectedSong?.Id, hydrateSelection: !deferInitialSelectionHydration);
    }

    /// <summary>Raised when the user requests to practice a song.</summary>
    public event Action<SongModel, LibraryEntry>? PracticeRequested;
    /// <summary>Raised when hand preferences or pitch split point are modified for a song.</summary>
    public event Action<string, IReadOnlyDictionary<int, HandAssignment>?, int?>? PreferencesUpdated;
    /// <summary>Raised when saved auto fingerings are generated, cleared, or undone for a song.</summary>
    public event Action<string>? SongFingeringsChanged;
    /// <summary>Raised when a song is permanently removed from the library so active workspaces can unload it.</summary>
    public event Action<string>? SongRemoved;
    /// <summary>Raised when Auto Fingering is applied from the Library so the applied settings persist into <see cref="AppSettings"/>.</summary>
    public event Action<HandSize, int, AutoFingeringHandScope>? AutoFingeringSettingsApplied;

    internal bool UseAsyncBackgroundWork
    {
        get;
        set;
    }
    internal bool IsSelectedSongHydrated => _isSelectedSongHydrated;

    /// <summary>Gets the observable list of visible library songs after search filtering and sorting.</summary>
    public ObservableCollection<LibrarySongItemViewModel> Songs => _songs;
    /// <summary>Gets the observable list of track hand configurations for the selected multi-track song.</summary>
    public ObservableCollection<TrackHandItemViewModel> TrackConfigs => _trackConfigs;
    /// <summary>Gets the available sort orders shown in the library sort selector.</summary>
    public IReadOnlyList<LibrarySortOrder> SortOptions { get; private set; } = CreateSortOptions();

    /// <summary>Gets or sets the search query filtering the song library by title or file name.</summary>
    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;
    /// <summary>Gets or sets the active sort order applied to the song library.</summary>
    [ObservableProperty]
    public partial LibrarySortOrder SelectedSortOrder
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether <see cref="SearchQuery"/> is non-empty.</summary>
    [ObservableProperty]
    public partial bool HasSearchQuery
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether any songs match the active search query.</summary>
    [ObservableProperty]
    public partial bool HasMatchingSongs
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the library has songs but none match the active search query.</summary>
    [ObservableProperty]
    public partial bool IsSearchEmpty
    {
        get; set;
    }
    /// <summary>Gets the total number of songs in the library regardless of active search filtering.</summary>
    [ObservableProperty]
    public partial int TotalSongCount
    {
        get; set;
    }
    /// <summary>Gets or sets the currently selected song in the library list.</summary>
    [ObservableProperty]
    public partial LibrarySongItemViewModel? SelectedSong
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether at least one song exists in the library.</summary>
    [ObservableProperty]
    public partial bool HasSongs
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether a song is currently selected.</summary>
    [ObservableProperty]
    public partial bool HasSelectedSong
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the selected song uses single-track pitch splitting.</summary>
    [ObservableProperty]
    public partial bool UsesPitchSplit
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the selected song exposes multi-track hand selection.</summary>
    [ObservableProperty]
    public partial bool IsMultiTrackConfig
    {
        get; set;
    }
    /// <summary>Gets or sets the active pitch split point (0–127) for single-track songs.</summary>
    [ObservableProperty]
    public partial int SplitPoint { get; set; } = HandSplitter.DefaultSplitPoint;
    /// <summary>Gets the formatted pitch split point label.</summary>
    [ObservableProperty]
    public partial string SplitPointLabel { get; set; } = "C4 (MIDI 60)";
    /// <summary>Gets or sets a value indicating whether an import status or error banner is visible.</summary>
    [ObservableProperty]
    public partial bool HasBanner
    {
        get; set;
    }
    /// <summary>Gets or sets the optional title displayed inside the library banner.</summary>
    [ObservableProperty]
    public partial string BannerTitle { get; set; } = string.Empty;
    /// <summary>Gets or sets the text displayed inside the library banner.</summary>
    [ObservableProperty]
    public partial string BannerMessage { get; set; } = string.Empty;
    /// <summary>Gets a monotonically increasing notification counter bumped on each banner update.</summary>
    [ObservableProperty]
    public partial int BannerNotificationVersion
    {
        get; set;
    }
    /// <summary>Gets or sets a value indicating whether the current banner represents an error.</summary>
    [ObservableProperty]
    public partial bool IsBannerError
    {
        get; set;
    }
    /// <summary>Gets or sets a value indicating whether the current banner represents a non-fatal warning.</summary>
    [ObservableProperty]
    public partial bool IsBannerWarning
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the active library banner exposes an Undo action button.</summary>
    [ObservableProperty]
    public partial bool CanUndoBannerAction
    {
        get; set;
    }
    /// <summary>Gets the localized fingering status tag text for the currently selected song.</summary>
    [ObservableProperty]
    public partial string SelectedSongFingeringStatusText { get; set; } = LocalizationService.GetString("Library_FingeringsStatusNone");
    /// <summary>Gets a value indicating whether the currently selected song has saved auto-generated fingerings.</summary>
    [ObservableProperty]
    public partial bool SelectedSongHasAutoFingerings
    {
        get; set;
    }

    /// <summary>Updates the default Auto Fingering hand size, search depth, and hand scope sourced from <see cref="AppSettings"/>.</summary>
    public void SetAutoFingeringDefaults(HandSize handSize, int depth, AutoFingeringHandScope handScope = AppSettings.DefaultAutoFingeringHandScopeSetting)
    {
        _defaultAutoFingeringHandSize = Enum.IsDefined(handSize) ? handSize : AppSettings.DefaultAutoFingeringHandSize;
        _defaultAutoFingeringDepth = AutoFingeringOptions.NormalizeDepth(depth);
        _defaultAutoFingeringHandScope = Enum.IsDefined(handScope) ? handScope : AppSettings.DefaultAutoFingeringHandScopeSetting;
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

    /// <summary>Synchronously persists any pending debounced split-point change before backup or shutdown.</summary>
    public void FlushPendingSplitPoint()
    {
        string? songId = _pendingSplitSongId;
        int? splitPoint = _pendingSplitPoint;
        Dictionary<int, HandAssignment>? overrides = _pendingSplitOverrides;
        if (string.IsNullOrWhiteSpace(songId) || !splitPoint.HasValue)
        {
            return;
        }
        _pendingSplitSongId = null;
        _pendingSplitPoint = null;
        _pendingSplitOverrides = null;
        _splitPersistVersion++;
        try
        {
            if (_libraryService.UpdateHandPreferences(songId, overrides, splitPoint.Value))
            {
                if (_libraryService.GetById(songId) is { } refreshed)
                {
                    ApplyUpdatedEntry(refreshed);
                }
                PreferencesUpdated?.Invoke(songId, overrides, splitPoint.Value);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn(LogCategory, $"Flushing pending split point for song '{songId}' failed.", ex);
        }
    }

    /// <summary>Reloads all entries from <see cref="LibraryService"/> while preserving selection when possible.</summary>
    public void RefreshSongs(string? selectEntryId = null) =>
        ApplyLoadedEntries(_libraryService.GetAll(), selectEntryId ?? SelectedSong?.Id, hydrateSelection: true);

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
                _allSongs.Add(new LibrarySongItemViewModel(entry) { OriginalIndex = i });
            }
        }
        _songById.Clear();
        for (int i = 0; i < _allSongs.Count; i++)
        {
            _songById[_allSongs[i].Id] = _allSongs[i];
        }
        HasSongs = _allSongs.Count > 0;
        TotalSongCount = _allSongs.Count;
        PopulateFilteredBuffer();

        LibrarySongItemViewModel? toSelect = targetId is not null
            ? _filteredBuffer.FirstOrDefault(s => string.Equals(s.Id, targetId, StringComparison.Ordinal))
            : null;
        toSelect ??= _filteredBuffer.Count > 0 ? _filteredBuffer[0] : null;
        SyncVisibleSongs(toSelect, preserveExistingSelection: toSelect is not null && ReferenceEquals(SelectedSong, toSelect), hydrateSelection);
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
        bool canPreserve = preserved is not null && _filteredBuffer.Contains(preserved);
        SyncVisibleSongs(canPreserve ? preserved : null, preserveExistingSelection: canPreserve, hydrateSelection: false);
    }

    private void SyncVisibleSongs(LibrarySongItemViewModel? targetSelection, bool preserveExistingSelection, bool hydrateSelection)
    {
        if (preserveExistingSelection && targetSelection is not null)
        {
            _preservingSelectionDuringSync = true;
            try
            {
                _songs.SyncTo(_filteredBuffer);
                HasMatchingSongs = _songs.Count > 0;
                IsSearchEmpty = HasSongs && _songs.Count == 0;
                if (!ReferenceEquals(SelectedSong, targetSelection))
                {
                    SelectedSong = targetSelection;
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
                    HydrateSongItem(targetSelection);
                }
            }
            return;
        }

        _songs.SyncTo(_filteredBuffer);
        HasMatchingSongs = _songs.Count > 0;
        IsSearchEmpty = HasSongs && _songs.Count == 0;
        if (!ReferenceEquals(SelectedSong, targetSelection))
        {
            _deferNextSelectionHydration = !hydrateSelection;
            try
            {
                SelectedSong = targetSelection;
            }
            finally
            {
                _deferNextSelectionHydration = false;
            }
        }
    }

    private void PopulateFilteredBuffer()
    {
        _filteredBuffer.Clear();
        string query = SearchQuery;
        for (int i = 0; i < _allSongs.Count; i++)
        {
            if (MatchesQuery(_allSongs[i].Entry, query))
            {
                _filteredBuffer.Add(_allSongs[i]);
            }
        }
        if (SelectedSortOrder != LibrarySortOrder.Default && _filteredBuffer.Count > 1)
        {
            SortItems(_filteredBuffer, SelectedSortOrder);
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
            ReadOnlySpan<char> token = sep < 0 ? remaining : remaining[..sep];
            remaining = sep < 0 ? ReadOnlySpan<char>.Empty : remaining[(sep + 1)..].TrimStart();
            if (!token.IsEmpty && !title.Contains(token, StringComparison.OrdinalIgnoreCase) && !fileName.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private static int SortOrderIndex(LibrarySortOrder sortOrder) => sortOrder switch
    {
        LibrarySortOrder.TitleAscending => 1,
        LibrarySortOrder.TitleDescending => 2,
        LibrarySortOrder.RecentlyPracticed => 3,
        LibrarySortOrder.BestScoreDescending => 4,
        LibrarySortOrder.DurationAscending => 5,
        LibrarySortOrder.DurationDescending => 6,
        LibrarySortOrder.RecentlyAdded => 7,
        _ => 0
    };

    internal static Comparison<LibrarySongItemViewModel> GetComparison(LibrarySortOrder sortOrder) => SortComparisons[SortOrderIndex(sortOrder)];
    internal static IComparer<LibrarySongItemViewModel> GetComparer(LibrarySortOrder sortOrder) => SortComparers[SortOrderIndex(sortOrder)];

    private static LibrarySortOrder[] CreateSortOptions() =>
    [
        LibrarySortOrder.Default, LibrarySortOrder.TitleAscending, LibrarySortOrder.TitleDescending, LibrarySortOrder.RecentlyPracticed,
        LibrarySortOrder.BestScoreDescending, LibrarySortOrder.DurationAscending, LibrarySortOrder.DurationDescending, LibrarySortOrder.RecentlyAdded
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
        if (_initializing)
        {
            return;
        }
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

    /// <summary>Validates and imports one or more MIDI or MusicXML files into the library.</summary>
    public int ImportFiles(IEnumerable<string> filePaths)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        List<string> paths = CollectNonBlankPaths(filePaths);
        if (paths.Count == 0)
        {
            return 0;
        }
        int imported = FinishImport(paths, _libraryService.ImportFiles(paths), out string? lastId);
        if (imported > 0)
        {
            RefreshSongs(lastId);
        }
        return imported;
    }

    /// <summary>Asynchronously validates and imports one or more MIDI or MusicXML files.</summary>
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
        int imported = FinishImport(paths, results, out string? lastId);
        if (imported > 0)
        {
            IReadOnlyList<LibraryEntry> entries = await _libraryService.GetAllAsync(cancellationToken).ConfigureAwait(true);
            if (!_disposed)
            {
                ApplyLoadedEntries(entries, lastId, hydrateSelection: true);
            }
        }
        return imported;
    }

    /// <summary>Displays an error banner when file picker or drag-and-drop import fails unexpectedly.</summary>
    public void ReportImportError(string message) =>
        SetBanner(string.IsNullOrWhiteSpace(message) ? LocalizationService.GetString("Library_ImportErrorSelected") : message, isError: true, isWarning: false);

    private static List<string> CollectNonBlankPaths(IEnumerable<string> filePaths) =>
        filePaths.Where(static p => !string.IsNullOrWhiteSpace(p)).ToList();

    private int FinishImport(List<string> paths, IReadOnlyList<SongImportResult> results, out string? lastImportedId)
    {
        int importedCount = 0;
        lastImportedId = null;
        var warnings = new List<string>();
        var errors = new List<string>();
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
                errors.Add($"{Path.GetFileName(paths[i])}: {(string.IsNullOrWhiteSpace(r.ErrorMessage) ? LocalizationService.GetString("Library_ImportErrorSelected") : r.ErrorMessage)}");
            }
        }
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
            string msg = importedCount == 1
                ? LocalizationService.Instance.LibraryImportSuccessOne
                : LocalizationService.Format("Library_ImportSuccessManyFormat", importedCount);
            SetBanner(msg, isError: false, isWarning: false);
        }
        return importedCount;
    }

    /// <summary>Shows a dismissible warning banner at the top of the Library page.</summary>
    public void ShowWarningBanner(string message) => SetBanner(message, isError: false, isWarning: true);

    private void SetBanner(string msg, bool isError, bool isWarning, bool canUndo = false, string? title = null)
    {
        if (!canUndo)
        {
            _fingeringUndoState = null;
        }
        CanUndoBannerAction = canUndo;
        IsBannerError = isError;
        IsBannerWarning = isWarning;
        BannerTitle = title ?? string.Empty;
        BannerMessage = msg;
        HasBanner = true;
        BannerNotificationVersion++;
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
        CanUndoBannerAction = HasBanner = IsBannerError = IsBannerWarning = false;
        BannerTitle = string.Empty;
        BannerMessage = string.Empty;
    }

    partial void OnHasBannerChanged(bool value)
    {
        if (!value)
        {
            _fingeringUndoState = null;
            CanUndoBannerAction = IsBannerError = IsBannerWarning = false;
            BannerTitle = string.Empty;
            BannerMessage = string.Empty;
        }
    }

    private Task<LibraryEntry?> GetEntryMaybeAsync(string songId, CancellationToken ct) =>
        UseAsyncBackgroundWork ? _libraryService.GetByIdAsync(songId, ct) : Task.FromResult(_libraryService.GetById(songId));

    private Task<IReadOnlyDictionary<int, byte>?> LoadSidecarMaybeAsync(string songId, CancellationToken ct) =>
        UseAsyncBackgroundWork ? _libraryService.LoadSongFingeringsAsync(songId, ct) : Task.FromResult(_libraryService.LoadSongFingerings(songId));

    private Task<bool> PersistSidecarMaybeAsync(string songId, IReadOnlyDictionary<int, byte>? fingerings, HandSize? size, int? depth, AutoFingeringHandScope? handScope, CancellationToken ct) =>
        fingerings is not null
            ? (UseAsyncBackgroundWork
                ? _libraryService.SaveSongFingeringsAsync(songId, fingerings, size ?? _defaultAutoFingeringHandSize, depth ?? _defaultAutoFingeringDepth, handScope ?? _defaultAutoFingeringHandScope, ct)
                : Task.FromResult(_libraryService.SaveSongFingerings(songId, fingerings, size ?? _defaultAutoFingeringHandSize, depth ?? _defaultAutoFingeringDepth, handScope ?? _defaultAutoFingeringHandScope)))
            : (UseAsyncBackgroundWork
                ? _libraryService.ClearSongFingeringsAsync(songId, ct)
                : Task.FromResult(_libraryService.ClearSongFingerings(songId)));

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
        IReadOnlyDictionary<int, byte>? savedSidecar = await LoadSidecarMaybeAsync(item.Id, cancellationToken).ConfigureAwait(true);
        if (_disposed || !ReferenceEquals(SelectedSong, item))
        {
            return null;
        }
        string currentSummary = item.Entry.HasAutoFingerings
            ? LocalizationService.Format(
                "AutoFingering_CurrentStatusAutoFormat",
                AutoFingeringOptionLists.FormatAppliedSummary(
                    item.Entry.AutoFingeringHandSize ?? HandSize.M,
                    item.Entry.AutoFingeringDepth ?? AutoFingeringOptions.DefaultDepth,
                    item.Entry.AutoFingeringHandScope ?? AutoFingeringHandScope.BothHands))
            : model.NoteFingerings is { Count: > 0 }
                ? LocalizationService.GetString("AutoFingering_CurrentStatusOriginal")
                : LocalizationService.GetString("AutoFingering_CurrentStatusNone");
        IReadOnlyDictionary<int, byte>? activeFingerings = savedSidecar ?? model.NoteFingerings;
        return new AutoFingeringDialogViewModel(
            model,
            [.. split.NoteHands],
            activeFingerings,
            _defaultAutoFingeringHandSize,
            _defaultAutoFingeringDepth,
            initialLoopStartBar: null,
            initialLoopEndBar: null,
            defaultHandScope: _defaultAutoFingeringHandScope,
            existingAreAutoGenerated: item.Entry.HasAutoFingerings,
            currentAppliedSummary: currentSummary,
            originalMusicXmlFingerings: activeFingerings is { Count: > 0 } ? model.NoteFingerings : null);
    }

    /// <summary>Persists generated Auto Fingering output for <paramref name="songId"/>, remembers applied settings, and shows a Library InfoBar with Undo.</summary>
    public async Task ApplyAutoFingeringResultAsync(string songId, AutoFingeringResult result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (_disposed || string.IsNullOrWhiteSpace(songId))
        {
            return;
        }
        LibraryEntry? existingEntry = await GetEntryMaybeAsync(songId, cancellationToken).ConfigureAwait(true);
        IReadOnlyDictionary<int, byte>? previousSidecar = existingEntry is { HasAutoFingerings: true }
            ? await LoadSidecarMaybeAsync(songId, cancellationToken).ConfigureAwait(true)
            : null;
        if (_disposed)
        {
            return;
        }
        IReadOnlyDictionary<int, byte>? previousFingerings = previousSidecar
            ?? (_selectedSongModel is not null && string.Equals(_selectedSongModel.Id, songId, StringComparison.Ordinal)
                ? _selectedSongModel.NoteFingerings
                : null);
        bool hadPriorFingerings = previousFingerings is { Count: > 0 };
        int changedCount = AutoFingeringResult.CountChangedNotes(previousFingerings, result.Fingerings);
        string msg = AutoFingeringOptionLists.FormatAppliedInfoMessage(result, changedCount, hadPriorFingerings, out string title);

        bool applied = await MutateSongFingeringsAsync(
            songId,
            result.Fingerings,
            result.HandSize,
            result.Depth,
            result.HandScope,
            captureUndo: true,
            title,
            msg,
            cancellationToken).ConfigureAwait(true);
        if (applied && !_disposed)
        {
            SetAutoFingeringDefaults(result.HandSize, result.Depth, result.HandScope);
            AutoFingeringSettingsApplied?.Invoke(result.HandSize, result.Depth, result.HandScope);
        }
    }

    /// <summary>Clears saved auto fingerings for <see cref="SelectedSong"/> and enables Undo via the Library InfoBar.</summary>
    [RelayCommand]
    public Task ClearSelectedSongFingeringsAsync() =>
        _disposed || SelectedSong is not { Entry.HasAutoFingerings: true } item
            ? Task.CompletedTask
            : MutateSongFingeringsAsync(
                item.Id,
                null,
                null,
                null,
                null,
                captureUndo: true,
                LocalizationService.GetString("Practice_FingeringInfoTitleCleared"),
                LocalizationService.GetString("Library_FingeringsCleared"),
                CancellationToken.None);

    /// <summary>Undoes the most recent Auto Fingering generation or clear performed from the Library inspector.</summary>
    [RelayCommand]
    public async Task UndoLastFingeringChangeAsync()
    {
        if (_disposed || _fingeringUndoState is not { } undo)
        {
            return;
        }
        _fingeringUndoState = null;
        bool restored = await PersistSidecarMaybeAsync(
            undo.SongId,
            undo.HadAutoFingerings ? undo.SavedFingerings : null,
            undo.HandSize,
            undo.Depth,
            undo.HandScope,
            CancellationToken.None).ConfigureAwait(true);
        if (_disposed)
        {
            return;
        }
        if (!restored)
        {
            SetBanner(LocalizationService.GetString("Storage_SaveErrorNotice"), isError: true, isWarning: false, canUndo: false, title: LocalizationService.GetString("Practice_FingeringInfoTitleError"));
            return;
        }
        await RefreshAndNotifyFingeringChangeAsync(
            undo.SongId,
            LocalizationService.GetString("Practice_FingeringInfoTitleUndone"),
            LocalizationService.GetString("Library_FingeringsUndone"),
            canUndo: false,
            CancellationToken.None).ConfigureAwait(true);
    }

    private async Task<bool> MutateSongFingeringsAsync(
        string songId,
        IReadOnlyDictionary<int, byte>? newFingerings,
        HandSize? size,
        int? depth,
        AutoFingeringHandScope? handScope,
        bool captureUndo,
        string bannerTitle,
        string banner,
        CancellationToken ct)
    {
        if (captureUndo)
        {
            LibraryEntry? prev = await GetEntryMaybeAsync(songId, ct).ConfigureAwait(true);
            IReadOnlyDictionary<int, byte>? prevSidecar = prev is { HasAutoFingerings: true } ? await LoadSidecarMaybeAsync(songId, ct).ConfigureAwait(true) : null;
            if (_disposed)
            {
                return false;
            }
            _fingeringUndoState = new LibraryFingeringUndoState(
                songId,
                prev?.HasAutoFingerings ?? false,
                prevSidecar is not null ? new Dictionary<int, byte>(prevSidecar) : null,
                prev?.AutoFingeringHandSize,
                prev?.AutoFingeringDepth,
                prev?.AutoFingeringHandScope);
        }
        if (!await PersistSidecarMaybeAsync(songId, newFingerings, size, depth, handScope, ct).ConfigureAwait(true) || _disposed)
        {
            if (!_disposed)
            {
                SetBanner(LocalizationService.GetString("Storage_SaveErrorNotice"), isError: true, isWarning: false, canUndo: false, title: LocalizationService.GetString("Practice_FingeringInfoTitleError"));
            }
            return false;
        }
        await RefreshAndNotifyFingeringChangeAsync(songId, bannerTitle, banner, canUndo: captureUndo, ct).ConfigureAwait(true);
        return true;
    }

    private async Task RefreshAndNotifyFingeringChangeAsync(string songId, string bannerTitle, string banner, bool canUndo, CancellationToken ct)
    {
        LibraryEntry? refreshed = await GetEntryMaybeAsync(songId, ct).ConfigureAwait(true);
        if (_disposed)
        {
            return;
        }
        if (refreshed is not null)
        {
            ApplyUpdatedEntry(refreshed);
        }
        SongFingeringsChanged?.Invoke(songId);
        SetBanner(banner, isError: false, isWarning: false, canUndo: canUndo, title: bannerTitle);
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
            string summary = AutoFingeringOptionLists.FormatAppliedSummary(
                item.Entry.AutoFingeringHandSize ?? HandSize.M,
                item.Entry.AutoFingeringDepth ?? AutoFingeringOptions.DefaultDepth,
                item.Entry.AutoFingeringHandScope ?? AutoFingeringHandScope.BothHands);
            SelectedSongFingeringStatusText = LocalizationService.Format("Library_FingeringsStatusAutoDetailedFormat", summary);
            return;
        }
        SelectedSongHasAutoFingerings = false;
        bool hasOriginal = _selectedSongModel is not null && string.Equals(_selectedSongModel.Id, item.Id, StringComparison.Ordinal) && _selectedSongModel.NoteFingerings is { Count: > 0 };
        SelectedSongFingeringStatusText = LocalizationService.GetString(hasOriginal ? "Library_FingeringsStatusOriginal" : "Library_FingeringsStatusNone");
    }

    [RelayCommand]
    private void RemoveSelectedSong()
    {
        if (SelectedSong is not { } target)
        {
            return;
        }
        string removedId = target.Id;
        _practiceCts.Cancel();
        _splitPersistCts.Cancel();
        if (string.Equals(_pendingSplitSongId, removedId, StringComparison.Ordinal))
        {
            _pendingSplitSongId = null;
            _pendingSplitPoint = null;
            _pendingSplitOverrides = null;
        }
        if (_fingeringUndoState is { } undo && string.Equals(undo.SongId, removedId, StringComparison.Ordinal))
        {
            _fingeringUndoState = null;
            DismissBanner();
        }
        if (_libraryService.Remove(removedId, deleteFile: true))
        {
            SongRemoved?.Invoke(removedId);
            RefreshSongs();
        }
    }

    [RelayCommand] private Task PracticeSelectedSong() => SelectedSong is null ? Task.CompletedTask : PracticeSongAsync(SelectedSong);
    [RelayCommand] private Task PracticeSong(LibrarySongItemViewModel? item) => PracticeSongAsync(item);

    /// <summary>Asynchronously loads <paramref name="item"/> and raises <see cref="PracticeRequested"/>.</summary>
    public async Task PracticeSongAsync(LibrarySongItemViewModel? item, CancellationToken cancellationToken = default)
    {
        if (item is null || _disposed)
        {
            return;
        }
        int version = ++_practiceVersion;
        if (!UseAsyncBackgroundWork)
        {
            _practiceCts.Cancel();
            SelectedSong = item;
            EnsureSelectedSongHydrated();
            SongModel? syncSong = _selectedSongModel;
            if (syncSong is null && !TryParseEntrySong(item.Entry, out syncSong, out string? syncErr))
            {
                ReportImportError(syncErr ?? LocalizationService.GetString("Library_LoadErrorSelected"));
                return;
            }
            EmitPracticeRequested(syncSong!, item.Entry);
            return;
        }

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
                finally
                {
                    _deferNextSelectionHydration = false;
                }
            }
            SongModel? song = _selectedSongModel;
            if (song is null || !string.Equals(song.Id, item.Entry.Id, StringComparison.Ordinal))
            {
                // MS-12: cancel overlapping selection hydration to avoid parsing the same song file twice concurrently.
                _hydrationCts.Cancel();
                string path = _libraryService.GetSongFilePath(item.Entry);
                SongImportResult parsed = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    return ParseSongForHydration(path);
                }, ct).ConfigureAwait(true);
                if (_disposed || ct.IsCancellationRequested || version != _practiceVersion || !ReferenceEquals(SelectedSong, item))
                {
                    return;
                }
                if (!parsed.IsSuccess || parsed.Song is null)
                {
                    ReportImportError(parsed.ErrorMessage ?? LocalizationService.GetString("Library_LoadErrorSelected"));
                    return;
                }
                song = parsed.Song with
                {
                    Id = item.Entry.Id,
                    FilePath = path
                };
            }
            if (!_disposed && !ct.IsCancellationRequested && version == _practiceVersion && ReferenceEquals(SelectedSong, item))
            {
                LibraryEntry entry = string.Equals(_pendingSplitSongId, item.Entry.Id, StringComparison.Ordinal) && _pendingSplitPoint.HasValue
                    ? item.Entry with
                    {
                        SplitPoint = _pendingSplitPoint
                    }
                    : item.Entry;
                EmitPracticeRequested(song, entry);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, $"Opening song '{item.Id}' for practice failed.", ex);
            if (!_disposed && version == _practiceVersion)
            {
                ReportImportError(LocalizationService.GetString("Library_LoadErrorSelected"));
            }
        }
        finally
        {
            _practiceCts.Complete(cts);
        }
    }

    private void EmitPracticeRequested(SongModel song, LibraryEntry entry)
    {
        _selectedSongModel = null;
        _isSelectedSongHydrated = false;
        PracticeRequested?.Invoke(song, entry);
    }

    private bool TryParseEntrySong(LibraryEntry entry, out SongModel? song, out string? error)
    {
        string path = _libraryService.GetSongFilePath(entry);
        SongImportResult parsed = ParseSongForHydration(path);
        if (!parsed.IsSuccess || parsed.Song is null)
        {
            song = null;
            error = parsed.ErrorMessage;
            return false;
        }
        song = parsed.Song with
        {
            Id = entry.Id,
            FilePath = path
        };
        error = null;
        return true;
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
        try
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
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, "Resetting song split point failed.", ex);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        // MS-11: flush any pending debounced split-point edit BEFORE canceling _splitPersistCts.
        FlushPendingSplitPoint();
        _disposed = true;
        _hydrationCts.Dispose();
        _practiceCts.Dispose();
        _splitPersistCts.Dispose();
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
        int defaultSplit = _defaultSplitPoint;
        try
        {
            if (_disposed)
            {
                cts.Cancel();
                return;
            }
            (SongImportResult res, SongModel? model, HandSplitResult? split, TrackHandItemViewModel[]? rows) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return LoadAndSplitSong(item.Entry, defaultSplit);
            }, ct).ConfigureAwait(true);
            if (!_disposed && !ct.IsCancellationRequested && version == _hydrationVersion && ReferenceEquals(SelectedSong, item))
            {
                ApplyHydrationResult(res, model, split, rows);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed && version == _hydrationVersion && ReferenceEquals(SelectedSong, item))
            {
                ReportImportError($"{LocalizationService.GetString("Library_LoadErrorSelected")} ({ex.Message})");
            }
        }
        finally
        {
            _hydrationCts.Complete(cts);
        }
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
            UsesPitchSplit = IsMultiTrackConfig = false;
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
        (SongImportResult res, SongModel? model, HandSplitResult? split, TrackHandItemViewModel[]? rows) = LoadAndSplitSong(value.Entry, _defaultSplitPoint);
        ApplyHydrationResult(res, model, split, rows);
    }

    private (SongImportResult Result, SongModel? Model, HandSplitResult? Split, TrackHandItemViewModel[]? Rows) LoadAndSplitSong(LibraryEntry entry, int defaultSplit)
    {
        string path = _libraryService.GetSongFilePath(entry);
        SongImportResult importResult = ParseSongForHydration(path);
        if (!importResult.IsSuccess || importResult.Song is null)
        {
            return (importResult, null, null, null);
        }
        SongModel model = importResult.Song with
        {
            Id = entry.Id,
            FilePath = path
        };
        HandSplitResult split = HandSplitter.Split(model, entry.TrackHandOverrides, entry.SplitPoint ?? defaultSplit);
        return (importResult, model, split, BuildTrackHandRows(model, split));
    }

    private SongImportResult ParseSongForHydration(string path) => LibraryService.IsMusicXmlFile(path) ? _musicXmlImporter.ImportFile(path) : _importer.Import(path);

    private TrackHandItemViewModel[] BuildTrackHandRows(SongModel song, HandSplitResult splitResult) =>
        song.Tracks
            .Where(static t => t.NoteCount > 0)
            .Select(t => new TrackHandItemViewModel(t, splitResult.TrackHands.TryGetValue(t.TrackIndex, out HandAssignment a) ? a : HandAssignment.Right, PersistCurrentHandPreferences))
            .ToArray();

    private void ApplyHydrationResult(SongImportResult importResult, SongModel? model, HandSplitResult? splitResult, TrackHandItemViewModel[]? rows)
    {
        _isSelectedSongHydrated = true;
        if (!importResult.IsSuccess || model is null || splitResult is null)
        {
            UsesPitchSplit = IsMultiTrackConfig = false;
            SetBanner(importResult.ErrorMessage ?? LocalizationService.GetString("Library_LoadErrorSelected"), isError: true, isWarning: false);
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
        finally
        {
            _suppressPreferencePersistence = false;
        }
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
        Dictionary<int, HandAssignment>? overrides = BuildOverridesSnapshot();
        _pendingSplitSongId = SelectedSong.Id;
        _pendingSplitPoint = clamped;
        _pendingSplitOverrides = overrides;
        _ = DebounceAndPersistSplitAsync(SelectedSong.Id, overrides, clamped, ++_splitPersistVersion);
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
            if (_disposed || ct.IsCancellationRequested || version != _splitPersistVersion
                || !await _libraryService.UpdateHandPreferencesAsync(songId, overrides, split, ct).ConfigureAwait(true)
                || _disposed || ct.IsCancellationRequested)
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
                _pendingSplitOverrides = null;
            }
            PreferencesUpdated?.Invoke(songId, overrides, split);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, $"Saving split point for song '{songId}' failed.", ex);
            if (!_disposed && version == _splitPersistVersion)
            {
                ShowWarningBanner(LocalizationService.GetString("Storage_SaveErrorNotice"));
            }
        }
        finally
        {
            _splitPersistCts.Complete(cts);
        }
    }

    private Dictionary<int, HandAssignment>? BuildOverridesSnapshot() =>
        !IsMultiTrackConfig || TrackConfigs.Count == 0
            ? null
            : TrackConfigs.ToDictionary(static t => t.TrackIndex, static t => t.SelectedHand);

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

    private static readonly Comparison<LibrarySongItemViewModel> FastTitleAscComparison = CompareTitleAscendingPrecomputed;
    private static readonly Comparison<LibrarySongItemViewModel> FastTitleDescComparison = CompareTitleDescendingPrecomputed;

    internal static void SortItems(List<LibrarySongItemViewModel> items, LibrarySortOrder sortOrder)
    {
        if (items.Count <= 1 || sortOrder == LibrarySortOrder.Default)
        {
            return;
        }
        if (sortOrder is LibrarySortOrder.TitleAscending or LibrarySortOrder.TitleDescending)
        {
            CompareInfo ci = CultureInfo.CurrentCulture.CompareInfo;
            for (int i = 0; i < items.Count; i++)
            {
                if (!ReferenceEquals(items[i].SortCompareInfo, ci))
                {
                    items[i].RefreshSortKey(ci);
                }
            }
            items.Sort(sortOrder == LibrarySortOrder.TitleDescending ? FastTitleDescComparison : FastTitleAscComparison);
            return;
        }
        items.Sort(GetComparison(sortOrder));
    }

    private static int CompareTitleAscendingPrecomputed(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y) =>
        TryCompareNulls(x, y, out int r) ? r : CompareTitlePrecomputedCore(x!, y!, descending: false);

    private static int CompareTitleDescendingPrecomputed(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y) =>
        TryCompareNulls(x, y, out int r) ? r : CompareTitlePrecomputedCore(x!, y!, descending: true);

    private static int CompareTitlePrecomputedCore(LibrarySongItemViewModel x, LibrarySongItemViewModel y, bool descending)
    {
        (LibrarySongItemViewModel a, LibrarySongItemViewModel b) = descending ? (y, x) : (x, y);
        int cmp = ComparePrecomputedTitleKeys(a, b);
        if (cmp == 0)
        {
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Title, b.Title);
        }
        return cmp != 0 ? cmp : CompareTieBreakers(x, y);
    }

    private static int ComparePrecomputedTitleKeys(LibrarySongItemViewModel a, LibrarySongItemViewModel b) =>
        a.TitleSortPrefix0 != b.TitleSortPrefix0 ? (a.TitleSortPrefix0 < b.TitleSortPrefix0 ? -1 : 1)
        : a.TitleSortPrefix1 != b.TitleSortPrefix1 ? (a.TitleSortPrefix1 < b.TitleSortPrefix1 ? -1 : 1)
        : a.TitleSortKey.AsSpan().SequenceCompareTo(b.TitleSortKey.AsSpan());

    private static bool TryCompareNulls(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y, out int result)
    {
        if (ReferenceEquals(x, y))
        {
            result = 0;
            return true;
        }
        if (x is null)
        {
            result = -1;
            return true;
        }
        if (y is null)
        {
            result = 1;
            return true;
        }
        result = 0;
        return false;
    }

    private static int CompareTieBreakers(LibrarySongItemViewModel x, LibrarySongItemViewModel y) =>
        x.OriginalIndex.CompareTo(y.OriginalIndex) is int cmp && cmp != 0 ? cmp : string.CompareOrdinal(x.Id, y.Id);

    private static int CompareDefault(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y) =>
        TryCompareNulls(x, y, out int r) ? r : CompareTieBreakers(x!, y!);

    private static int CompareTitleCore(LibrarySongItemViewModel x, LibrarySongItemViewModel y, bool descending)
    {
        (LibrarySongItemViewModel a, LibrarySongItemViewModel b) = descending ? (y, x) : (x, y);
        CompareInfo ci = CultureInfo.CurrentCulture.CompareInfo;
        int cmp = ReferenceEquals(a.SortCompareInfo, ci) && ReferenceEquals(b.SortCompareInfo, ci)
            ? ComparePrecomputedTitleKeys(a, b)
            : ci.Compare(a.Title, b.Title, CompareOptions.IgnoreCase);
        if (cmp == 0)
        {
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Title, b.Title);
        }
        return cmp != 0 ? cmp : CompareTieBreakers(x, y);
    }

    private static int CompareTitleAscending(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y) =>
        TryCompareNulls(x, y, out int r) ? r : CompareTitleCore(x!, y!, descending: false);

    private static int CompareTitleDescending(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y) =>
        TryCompareNulls(x, y, out int r) ? r : CompareTitleCore(x!, y!, descending: true);

    private static int CompareRecentlyPracticed(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y)
    {
        if (TryCompareNulls(x, y, out int r))
        {
            return r;
        }
        int cmp = (y!.HasLastPracticed ? 1 : 0) - (x!.HasLastPracticed ? 1 : 0);
        if (cmp == 0 && x.HasLastPracticed)
        {
            cmp = y.SortLastPracticedTicks.CompareTo(x.SortLastPracticedTicks);
        }
        return cmp != 0 ? cmp : CompareTieBreakers(x, y);
    }

    private static int CompareBestScoreDescending(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y)
    {
        if (TryCompareNulls(x, y, out int r))
        {
            return r;
        }
        int cmp = (y!.HasBestScore ? 1 : 0) - (x!.HasBestScore ? 1 : 0);
        if (cmp == 0 && x.HasBestScore)
        {
            cmp = y.SortBestScore.CompareTo(x.SortBestScore);
        }
        return cmp != 0 ? cmp : CompareTieBreakers(x, y);
    }

    private static int CompareDurationAscending(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y) =>
        TryCompareNulls(x, y, out int r) ? r : x!.SortDuration.CompareTo(y!.SortDuration) is int c && c != 0 ? c : CompareTieBreakers(x, y);

    private static int CompareDurationDescending(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y) =>
        TryCompareNulls(x, y, out int r) ? r : y!.SortDuration.CompareTo(x!.SortDuration) is int c && c != 0 ? c : CompareTieBreakers(x, y);

    private static int CompareRecentlyAdded(LibrarySongItemViewModel? x, LibrarySongItemViewModel? y) =>
        TryCompareNulls(x, y, out int r)
            ? r
            : y!.SortImportedTicks.CompareTo(x!.SortImportedTicks) is int c && c != 0
                ? c
                : y.OriginalIndex.CompareTo(x.OriginalIndex) is int idx && idx != 0 ? idx : string.CompareOrdinal(x.Id, y.Id);
}
