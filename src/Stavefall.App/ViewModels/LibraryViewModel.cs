using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stavefall.App.Localization;
using Stavefall.Core.Engine;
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
    private readonly LibraryService _libraryService;
    private readonly MidiFileImporter _importer;
    private readonly MusicXmlImporter _musicXmlImporter = new();
    private readonly BatchObservableCollection<LibrarySongItemViewModel> _songs = [];
    private readonly BatchObservableCollection<TrackHandItemViewModel> _trackConfigs = [];
    private int _defaultSplitPoint = HandSplitter.DefaultSplitPoint;
    private bool _suppressPreferencePersistence, _deferNextSelectionHydration, _isSelectedSongHydrated;
    private SongModel? _selectedSongModel;
    private CtsSlot _hydrationCts, _practiceCts, _splitPersistCts;
    private int _hydrationVersion, _practiceVersion, _splitPersistVersion;
    private string? _pendingSplitSongId;
    private int? _pendingSplitPoint;
    private Task? _backgroundIoTask;
    private volatile bool _disposed;

    /// <summary>Initializes a new instance of <see cref="LibraryViewModel"/>.</summary>
    public LibraryViewModel(LibraryService libraryService, MidiFileImporter? importer = null, bool deferInitialSelectionHydration = false)
    {
        _libraryService = libraryService ?? throw new ArgumentNullException(nameof(libraryService));
        _importer = importer ?? new MidiFileImporter();
        RefreshSongsInternal(selectEntryId: null, hydrateSelection: !deferInitialSelectionHydration);
    }

    /// <summary>Raised when the user requests to practice a song.</summary>
    public event Action<SongModel, LibraryEntry>? PracticeRequested;
    /// <summary>Raised when hand preferences or pitch split point are modified for a song.</summary>
    public event Action<string, IReadOnlyDictionary<int, HandAssignment>?, int?>? PreferencesUpdated;

    internal bool UseAsyncBackgroundWork
    {
        get; set;
    }
    internal bool IsSelectedSongHydrated => _isSelectedSongHydrated;

    /// <summary>Gets the observable list of imported library songs.</summary>
    public ObservableCollection<LibrarySongItemViewModel> Songs => _songs;
    /// <summary>Gets the observable list of track hand configurations for the selected multi-track song.</summary>
    public ObservableCollection<TrackHandItemViewModel> TrackConfigs => _trackConfigs;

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

    /// <summary>Refreshes culture-sensitive and localized labels across library items.</summary>
    public void RefreshLocalizedStrings()
    {
        for (int i = 0; i < _songs.Count; i++)
        {
            _songs[i].RefreshLocalizedLabels();
        }
        for (int i = 0; i < _trackConfigs.Count; i++)
        {
            _trackConfigs[i].RefreshLocalizedLabels();
        }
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
        var nextItems = new LibrarySongItemViewModel[entries.Count];
        LibrarySongItemViewModel? toSelect = null;
        for (int i = 0; i < entries.Count; i++)
        {
            var item = new LibrarySongItemViewModel(entries[i]);
            nextItems[i] = item;
            if (targetId is not null && string.Equals(item.Id, targetId, StringComparison.Ordinal))
            {
                toSelect = item;
            }
        }

        _songs.ReplaceAll(nextItems);
        HasSongs = _songs.Count > 0;
        _deferNextSelectionHydration = !hydrateSelection;
        try
        {
            SelectedSong = toSelect ?? (_songs.Count > 0 ? _songs[0] : null);
        }
        finally { _deferNextSelectionHydration = false; }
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
        for (int i = 0; i < _songs.Count; i++)
        {
            if (string.Equals(_songs[i].Id, updated.Id, StringComparison.Ordinal))
            {
                _songs[i].UpdateFrom(updated);
                break;
            }
        }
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

    private void SetBanner(string msg, bool isError, bool isWarning)
    {
        IsBannerError = isError;
        IsBannerWarning = isWarning;
        BannerMessage = msg;
        HasBanner = true;
    }

    [RelayCommand]
    private void DismissBanner()
    {
        HasBanner = false;
        BannerMessage = string.Empty;
        IsBannerError = false;
        IsBannerWarning = false;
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
            return;
        }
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
}
