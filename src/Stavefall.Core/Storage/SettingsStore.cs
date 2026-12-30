using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;

namespace Stavefall.Core.Storage;

/// <summary>Persisted user preferences for MIDI devices, timing calibration, grading windows, and visual appearance.</summary>
public sealed record AppSettings
{
    /// <summary>Default UI theme setting (<c>"System"</c>).</summary>
    public const string DefaultTheme = "System";
    /// <summary>Default right-hand note color in hex (<c>"#2563EB"</c>).</summary>
    public const string DefaultRightHandColor = "#2563EB";
    /// <summary>Default left-hand note color in hex (<c>"#16A34A"</c>).</summary>
    public const string DefaultLeftHandColor = "#16A34A";
    /// <summary>Default sheet-music quantization grid.</summary>
    public const QuantizationGrid DefaultQuantizationGrid = QuantizationGrid.Sixteenth;
    /// <summary>Default practice workspace view mode.</summary>
    public const PracticeViewMode DefaultViewMode = PracticeViewMode.FallingNotes;
    /// <summary>Default practice mode for new users: Wait pauses until the right keys are pressed.</summary>
    public const PracticeMode DefaultPracticeMode = PracticeMode.Wait;
    /// <summary>Default Play Along start-readiness behavior.</summary>
    public const PlayModeStartReadiness DefaultPlayModeStartReadiness = PlayModeStartReadiness.WaitForFirstKey;
    /// <summary>Default Play Along start-readiness countdown duration in seconds.</summary>
    public const int DefaultPlayModeCountdownSeconds = 3;
    /// <summary>Minimum allowed Play Along start-readiness countdown duration in seconds (<c>0</c> starts immediately).</summary>
    public const int MinPlayModeCountdownSeconds = 0;
    /// <summary>Maximum allowed Play Along start-readiness countdown duration in seconds.</summary>
    public const int MaxPlayModeCountdownSeconds = 10;
    /// <summary>Default sort order for the Song Library.</summary>
    public const LibrarySortOrder DefaultLibrarySortOrder = LibrarySortOrder.Default;
    /// <summary>Default pianist hand size used by Auto Fingering (<see cref="HandSize.M"/>).</summary>
    public const HandSize DefaultAutoFingeringHandSize = HandSize.M;
    /// <summary>Default lookahead search depth used by Auto Fingering (<c>0</c> = automatic).</summary>
    public const int DefaultAutoFingeringDepthSetting = AutoFingeringOptions.DefaultDepth;
    /// <summary>Default hand scope used by Auto Fingering (<see cref="AutoFingeringHandScope.BothHands"/>).</summary>
    public const AutoFingeringHandScope DefaultAutoFingeringHandScopeSetting = AutoFingeringHandScope.BothHands;

    private readonly string _theme = DefaultTheme, _rightHandColor = DefaultRightHandColor, _leftHandColor = DefaultLeftHandColor;

    /// <summary>Initializes a new <see cref="AppSettings"/> instance with default values.</summary>
    public AppSettings()
    {
    }

    [JsonConstructor]
    internal AppSettings(
        string? lastInputDeviceName = null, string? lastOutputDeviceName = null, MidiOutputMode outputMode = MidiOutputMode.BuiltInPiano,
        double latencyOffsetMs = 0.0, int perfectMs = 50, int goodMs = 100, int okMs = 150, int splitPoint = 60,
        string? theme = DefaultTheme, double fallSpeed = 1.0, bool showNoteNames = true,
        string? rightHandColor = DefaultRightHandColor, string? leftHandColor = DefaultLeftHandColor,
        QuantizationGrid quantizationGrid = DefaultQuantizationGrid, PracticeViewMode viewMode = DefaultViewMode,
        PracticeMode practiceMode = DefaultPracticeMode, bool showAllPracticeControls = false, int textScalePercent = 0,
        bool starterSongsOffered = false, bool midiThruEnabled = true, string? languageTag = null,
        PlayModeStartReadiness playModeStartReadiness = DefaultPlayModeStartReadiness,
        int playModeCountdownSeconds = DefaultPlayModeCountdownSeconds, LibrarySortOrder librarySortOrder = DefaultLibrarySortOrder,
        bool showFingerings = true, HandSize defaultHandSize = DefaultAutoFingeringHandSize,
        int defaultAutoFingeringDepth = DefaultAutoFingeringDepthSetting, bool hasSeenAutoFingeringTip = false,
        AutoFingeringHandScope defaultAutoFingeringHandScope = DefaultAutoFingeringHandScopeSetting)
    {
        (LastInputDeviceName, LastOutputDeviceName, OutputMode, LatencyOffsetMs) = (lastInputDeviceName, lastOutputDeviceName, outputMode, latencyOffsetMs);
        (PerfectMs, GoodMs, OkMs, SplitPoint, Theme, FallSpeed, ShowNoteNames) = (perfectMs, goodMs, okMs, splitPoint, theme ?? DefaultTheme, fallSpeed, showNoteNames);
        (RightHandColor, LeftHandColor, QuantizationGrid, ViewMode, PracticeMode) = (rightHandColor ?? DefaultRightHandColor, leftHandColor ?? DefaultLeftHandColor, quantizationGrid, viewMode, practiceMode);
        (ShowAllPracticeControls, TextScalePercent, StarterSongsOffered, MidiThruEnabled, LanguageTag) = (showAllPracticeControls, textScalePercent, starterSongsOffered, midiThruEnabled, languageTag);
        (PlayModeStartReadiness, PlayModeCountdownSeconds, LibrarySortOrder, ShowFingerings) = (playModeStartReadiness, playModeCountdownSeconds, librarySortOrder, showFingerings);
        (DefaultHandSize, DefaultAutoFingeringDepth, HasSeenAutoFingeringTip, DefaultAutoFingeringHandScope) = (defaultHandSize, defaultAutoFingeringDepth, hasSeenAutoFingeringTip, defaultAutoFingeringHandScope);
    }

    /// <summary>Gets the name of the last selected MIDI input device.</summary>
    public string? LastInputDeviceName
    {
        get; init;
    }
    /// <summary>Gets the name of the last selected MIDI output device.</summary>
    public string? LastOutputDeviceName
    {
        get; init;
    }
    /// <summary>Gets the active MIDI playback output mode.</summary>
    [JsonConverter(typeof(StrictEnumJsonConverter<MidiOutputMode>))]
    public MidiOutputMode OutputMode { get; init; } = MidiOutputMode.BuiltInPiano;
    /// <summary>Gets the calibrated MIDI input latency offset in milliseconds.</summary>
    public double LatencyOffsetMs
    {
        get; init;
    }
    /// <summary>Gets the timing window half-width in milliseconds for a Perfect grade.</summary>
    public int PerfectMs { get; init; } = 50;
    /// <summary>Gets the timing window half-width in milliseconds for a Good grade.</summary>
    public int GoodMs { get; init; } = 100;
    /// <summary>Gets the timing window half-width in milliseconds for an OK grade.</summary>
    public int OkMs { get; init; } = 150;
    /// <summary>Gets the default MIDI pitch split point (0–127) for single-track hand splitting.</summary>
    public int SplitPoint { get; init; } = 60;
    /// <summary>Gets the UI theme preference (<c>"System"</c>, <c>"Light"</c>, or <c>"Dark"</c>).</summary>
    public string Theme
    {
        get => _theme; init => _theme = value ?? DefaultTheme;
    }
    /// <summary>Gets the falling-notes zoom/speed multiplier (0.25–4.0).</summary>
    public double FallSpeed { get; init; } = 1.0;
    /// <summary>Gets a value indicating whether note pitch names are displayed on keys and falling blocks.</summary>
    public bool ShowNoteNames { get; init; } = true;
    /// <summary>Gets the hex color string used for right-hand notes.</summary>
    public string RightHandColor
    {
        get => _rightHandColor; init => _rightHandColor = value ?? DefaultRightHandColor;
    }
    /// <summary>Gets the hex color string used for left-hand notes.</summary>
    public string LeftHandColor
    {
        get => _leftHandColor; init => _leftHandColor = value ?? DefaultLeftHandColor;
    }
    /// <summary>Gets the sheet-music quantization grid subdivision.</summary>
    [JsonConverter(typeof(StrictEnumJsonConverter<QuantizationGrid>))]
    public QuantizationGrid QuantizationGrid { get; init; } = DefaultQuantizationGrid;
    /// <summary>Gets the active practice workspace view mode.</summary>
    [JsonConverter(typeof(StrictEnumJsonConverter<PracticeViewMode>))]
    public PracticeViewMode ViewMode { get; init; } = DefaultViewMode;
    /// <summary>Gets the practice mode restored on launch; new users start in <see cref="PracticeMode.Wait"/>.</summary>
    [JsonConverter(typeof(StrictEnumJsonConverter<PracticeMode>))]
    public PracticeMode PracticeMode { get; init; } = DefaultPracticeMode;
    /// <summary>Gets a value indicating whether the Practice toolbar shows its secondary options row.</summary>
    public bool ShowAllPracticeControls
    {
        get; init;
    }
    /// <summary>Gets the interface text size in percent: <c>0</c> follows Windows; otherwise one of <see cref="TextScalePercentOptions"/>.</summary>
    public int TextScalePercent
    {
        get; init;
    }
    /// <summary>Gets a value indicating whether the starter songs were offered (added to an empty library) on a previous launch.</summary>
    public bool StarterSongsOffered
    {
        get; init;
    }
    /// <summary>Gets a value indicating whether live input notes are routed through to the active synthesizer.</summary>
    public bool MidiThruEnabled { get; init; } = true;
    /// <summary>Gets the preferred BCP-47 UI language tag, or <see langword="null"/> to follow the system language.</summary>
    public string? LanguageTag
    {
        get; init;
    }
    /// <summary>Gets the Play Along start-readiness behavior applied when starting or resuming playback.</summary>
    [JsonConverter(typeof(StrictEnumJsonConverter<PlayModeStartReadiness>))]
    public PlayModeStartReadiness PlayModeStartReadiness { get; init; } = DefaultPlayModeStartReadiness;
    /// <summary>Gets the Play Along start-readiness countdown duration in seconds (0–10).</summary>
    public int PlayModeCountdownSeconds { get; init; } = DefaultPlayModeCountdownSeconds;
    /// <summary>Gets the persisted sort order for the Song Library.</summary>
    [JsonConverter(typeof(StrictEnumJsonConverter<LibrarySortOrder>))]
    public LibrarySortOrder LibrarySortOrder { get; init; } = DefaultLibrarySortOrder;
    /// <summary>Gets a value indicating whether piano fingerings (<c>1..5</c>) are displayed on sheet music and falling notes.</summary>
    public bool ShowFingerings { get; init; } = true;
    /// <summary>Gets the default pianist hand-size preset used by Auto Fingering.</summary>
    [JsonConverter(typeof(StrictEnumJsonConverter<HandSize>))]
    public HandSize DefaultHandSize { get; init; } = DefaultAutoFingeringHandSize;
    /// <summary>Gets the default Auto Fingering search depth (<c>0</c> = automatic, or <c>5..9</c>).</summary>
    public int DefaultAutoFingeringDepth { get; init; } = DefaultAutoFingeringDepthSetting;
    /// <summary>Gets the default Auto Fingering hand scope.</summary>
    [JsonConverter(typeof(StrictEnumJsonConverter<AutoFingeringHandScope>))]
    public AutoFingeringHandScope DefaultAutoFingeringHandScope { get; init; } = DefaultAutoFingeringHandScopeSetting;
    /// <summary>Gets a value indicating whether the one-time Auto Fingering discovery tip has already been shown.</summary>
    public bool HasSeenAutoFingeringTip
    {
        get; init;
    }

    /// <summary>The text sizes a user can pick besides following Windows (<c>0</c>).</summary>
    public static IReadOnlyList<int> TextScalePercentOptions { get; } = [100, 125, 150];

    /// <summary>Returns a copy of these settings with all fields validated, clamped, and normalized.</summary>
    public AppSettings Normalize()
    {
        int perfectMs = Math.Clamp(PerfectMs, 1, 500), goodMs = Math.Clamp(GoodMs, perfectMs, 1000);
        return this with
        {
            LastInputDeviceName = string.IsNullOrWhiteSpace(LastInputDeviceName) ? null : LastInputDeviceName.Trim(),
            LastOutputDeviceName = string.IsNullOrWhiteSpace(LastOutputDeviceName) ? null : LastOutputDeviceName.Trim(),
            OutputMode = Enum.IsDefined(OutputMode) ? OutputMode : MidiOutputMode.BuiltInPiano,
            LatencyOffsetMs = double.IsFinite(LatencyOffsetMs) ? Math.Clamp(LatencyOffsetMs, -500.0, 500.0) : 0.0,
            PerfectMs = perfectMs,
            GoodMs = goodMs,
            OkMs = Math.Clamp(OkMs, goodMs, 2000),
            SplitPoint = Math.Clamp(SplitPoint, 0, 127),
            Theme = string.Equals(Theme?.Trim(), "Light", StringComparison.OrdinalIgnoreCase) ? "Light" : string.Equals(Theme?.Trim(), "Dark", StringComparison.OrdinalIgnoreCase) ? "Dark" : DefaultTheme,
            FallSpeed = double.IsFinite(FallSpeed) ? Math.Clamp(FallSpeed, 0.25, 4.0) : 1.0,
            RightHandColor = NormalizeHexColor(RightHandColor, DefaultRightHandColor),
            LeftHandColor = NormalizeHexColor(LeftHandColor, DefaultLeftHandColor),
            QuantizationGrid = Enum.IsDefined(QuantizationGrid) ? QuantizationGrid : DefaultQuantizationGrid,
            ViewMode = Enum.IsDefined(ViewMode) ? ViewMode : DefaultViewMode,
            PracticeMode = Enum.IsDefined(PracticeMode) ? PracticeMode : DefaultPracticeMode,
            TextScalePercent = TextScalePercentOptions.Contains(TextScalePercent) ? TextScalePercent : 0,
            LanguageTag = NormalizeLanguageTag(LanguageTag),
            PlayModeStartReadiness = Enum.IsDefined(PlayModeStartReadiness) ? PlayModeStartReadiness : DefaultPlayModeStartReadiness,
            PlayModeCountdownSeconds = Math.Clamp(PlayModeCountdownSeconds, MinPlayModeCountdownSeconds, MaxPlayModeCountdownSeconds),
            LibrarySortOrder = Enum.IsDefined(LibrarySortOrder) ? LibrarySortOrder : DefaultLibrarySortOrder,
            DefaultHandSize = Enum.IsDefined(DefaultHandSize) ? DefaultHandSize : DefaultAutoFingeringHandSize,
            DefaultAutoFingeringDepth = AutoFingeringOptions.NormalizeDepth(DefaultAutoFingeringDepth),
            DefaultAutoFingeringHandScope = Enum.IsDefined(DefaultAutoFingeringHandScope) ? DefaultAutoFingeringHandScope : DefaultAutoFingeringHandScopeSetting
        };
    }

    private static string? NormalizeLanguageTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Trim() is not { Length: <= 32 } trimmed || trimmed.Any(static c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
        {
            return null;
        }
        try
        {
            return CultureInfo.GetCultureInfo(trimmed).Name is { Length: > 0 } name ? name : null;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    private static string NormalizeHexColor(string? raw, string fallback)
        => !string.IsNullOrWhiteSpace(raw) && raw.Trim() is { Length: 7 or 9 } t && t[0] == '#' && t.AsSpan(1).IndexOfAnyExcept(HexDigits) < 0 ? t.ToUpperInvariant() : fallback;
}

/// <summary>Persists <see cref="AppSettings"/> as JSON using atomic writes, recovery, and coalesced single-writer scheduling.</summary>
public sealed class SettingsStore
{
    private const string SettingsFileName = "settings.json", LogCategory = "Settings";
    private readonly string _settingsDirectory, _settingsFilePath;
    private readonly StoragePathCoordinator _coordinator;
    private readonly Lock _coalesceLock = new();
    private bool _hasQueuedSave, _flushScheduled, _hasDeferredRetry;
    private AppSettings? _queuedBase;
    private List<Func<AppSettings, AppSettings>>? _queuedMutators;

    /// <summary>Initializes a new instance of <see cref="SettingsStore"/>.</summary>
    public SettingsStore(string? settingsDirectory = null)
    {
        _settingsDirectory = string.IsNullOrWhiteSpace(settingsDirectory) ? StoragePathResolver.ResolveDefaultAppDataDirectory() : Path.GetFullPath(settingsDirectory);
        _settingsFilePath = Path.Combine(_settingsDirectory, SettingsFileName);
        _coordinator = StoragePathCoordinator.ForPath(_settingsFilePath);
    }

    /// <summary>Gets the directory containing <c>settings.json</c>.</summary>
    public string SettingsDirectory => _settingsDirectory;
    /// <summary>Gets the full path to <c>settings.json</c>.</summary>
    public string SettingsFilePath => _settingsFilePath;
    /// <summary>Gets the most recent corrupt-file recovery notice recorded for <c>settings.json</c>, if any.</summary>
    public StorageRecoveryNotice? LastRecoveryNotice => _coordinator.LastRecoveryNotice;
    /// <summary>Clears <see cref="LastRecoveryNotice"/> after the UI has acknowledged it.</summary>
    public void ClearRecoveryNotice() => _coordinator.LastRecoveryNotice = null;
    /// <summary>Raised when a background coalesced settings write fails due to a transient I/O or access error.</summary>
    public event Action<Exception>? PersistenceFailed;
    /// <summary>Gets the number of coalesced settings updates currently queued or awaiting retry.</summary>
    public int PendingUpdateCount
    {
        get
        {
            lock (_coalesceLock)
            {
                return (_hasQueuedSave ? 1 : 0) + (_queuedMutators?.Count ?? 0);
            }
        }
    }

    /// <summary>Loads persisted settings from disk, recovering gracefully with defaults if missing or corrupt.</summary>
    public AppSettings Load() => _coordinator.ExecuteSync(this, static s => s.LoadCore());
    /// <summary>Asynchronously loads persisted settings from disk.</summary>
    public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => _coordinator.EnqueueAsync(LoadCore, cancellationToken);
    /// <summary>Normalizes and atomically persists <paramref name="settings"/> to <see cref="SettingsFilePath"/>.</summary>
    public AppSettings Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return _coordinator.ExecuteSync((this, settings.Normalize()), static x => x.Item1.SaveCore(x.Item2));
    }
    /// <summary>Asynchronously normalizes and atomically persists <paramref name="settings"/>.</summary>
    public Task<AppSettings> SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings n = settings.Normalize();
        return _coordinator.EnqueueAsync(() => SaveCore(n), cancellationToken);
    }
    /// <summary>Atomically loads, mutates, and persists the normalized settings under the path coordinator.</summary>
    public AppSettings Update(Func<AppSettings, AppSettings> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        return _coordinator.ExecuteSync((this, mutator), static x => x.Item1.UpdateCore(x.Item2));
    }
    /// <summary>Asynchronously loads, mutates, and persists the normalized settings.</summary>
    public Task<AppSettings> UpdateAsync(Func<AppSettings, AppSettings> mutator, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        return _coordinator.EnqueueAsync(() => UpdateCore(mutator), cancellationToken);
    }
    /// <summary>Resets user preferences to defaults while preserving one-time onboarding flags (<see cref="AppSettings.StarterSongsOffered"/> and <see cref="AppSettings.HasSeenAutoFingeringTip"/>).</summary>
    public AppSettings Reset() => Update(static current => new AppSettings
    {
        StarterSongsOffered = current.StarterSongsOffered,
        HasSeenAutoFingeringTip = current.HasSeenAutoFingeringTip
    });
    /// <summary>Blocks until all previously queued background settings writes complete.</summary>
    public void Flush()
    {
        TryScheduleDeferredRetry();
        _coordinator.Flush();
    }
    /// <summary>Asynchronously waits until all previously queued background settings writes complete.</summary>
    public Task FlushAsync(CancellationToken cancellationToken = default)
    {
        TryScheduleDeferredRetry();
        return _coordinator.FlushAsync(cancellationToken);
    }
    /// <summary>Blocks until all previously queued background settings writes complete or <paramref name="timeout"/> elapses.</summary>
    public bool Flush(TimeSpan timeout)
    {
        TryScheduleDeferredRetry();
        return _coordinator.Flush(timeout);
    }

    /// <summary>Normalizes <paramref name="settings"/> synchronously and queues a coalesced background write.</summary>
    public AppSettings EnqueueSave(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings normalized = settings.Normalize();
        lock (_coalesceLock)
        {
            _hasQueuedSave = true;
            _queuedBase = normalized;
            _queuedMutators?.Clear();
            _hasDeferredRetry = false;
            ScheduleCoalescedFlushLocked();
        }
        return normalized;
    }

    /// <summary>Queues a coalesced load-mutate-save operation onto the single-writer channel.</summary>
    public void EnqueueUpdate(Func<AppSettings, AppSettings> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        lock (_coalesceLock)
        {
            (_queuedMutators ??= []).Add(mutator);
            _hasDeferredRetry = false;
            ScheduleCoalescedFlushLocked();
        }
    }

    private void TryScheduleDeferredRetry()
    {
        lock (_coalesceLock)
        {
            if (_hasDeferredRetry && !_flushScheduled && (_hasQueuedSave || _queuedMutators is { Count: > 0 }))
            {
                _hasDeferredRetry = false;
                ScheduleCoalescedFlushLocked();
            }
        }
    }

    private void ScheduleCoalescedFlushLocked()
    {
        if (!_flushScheduled)
        {
            _flushScheduled = true;
            _coordinator.EnqueueFireAndForget(FlushCoalescedCore);
        }
    }

    private void FlushCoalescedCore()
    {
        bool hasSave;
        AppSettings? baseSettings;
        List<Func<AppSettings, AppSettings>>? mutators = null;
        lock (_coalesceLock)
        {
            (hasSave, baseSettings) = (_hasQueuedSave, _queuedBase);
            if (_queuedMutators is { Count: > 0 })
            {
                mutators = new List<Func<AppSettings, AppSettings>>(_queuedMutators);
                _queuedMutators.Clear();
            }
            _hasQueuedSave = _flushScheduled = _hasDeferredRetry = false;
            _queuedBase = null;
        }
        if (!hasSave && mutators is null)
        {
            return;
        }
        try
        {
            AppSettings target = hasSave ? baseSettings! : LoadForUpdateCore();
            if (mutators is not null)
            {
                for (int i = 0; i < mutators.Count; i++)
                {
                    target = (mutators[i](target) ?? throw new InvalidOperationException("Settings mutator must not return null.")).Normalize();
                }
            }
            _ = SaveCore(target, clearPendingQueue: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_coalesceLock)
            {
                if (!_hasQueuedSave)
                {
                    if (hasSave)
                    {
                        _hasQueuedSave = true;
                        _queuedBase = baseSettings;
                    }
                    if (mutators is { Count: > 0 })
                    {
                        _queuedMutators ??= [];
                        _queuedMutators.InsertRange(0, mutators);
                    }
                    _hasDeferredRetry = !_flushScheduled;
                }
            }
            AppLog.Error(LogCategory, "Background settings persistence failed; update was re-queued and saved settings were preserved.", ex);
            NotifyPersistenceFailed(ex);
        }
    }

    private void NotifyPersistenceFailed(Exception ex)
    {
        Action<Exception>? handler = PersistenceFailed;
        if (handler is null)
        {
            return;
        }
        try
        {
            handler(ex);
        }
        catch (Exception callbackEx) when (callbackEx is not OutOfMemoryException)
        {
            AppLog.Warn(LogCategory, "Settings persistence failure callback threw an exception.", callbackEx);
        }
    }

    private AppSettings UpdateCore(Func<AppSettings, AppSettings> mutator)
    {
        bool hasSave;
        AppSettings? baseSettings;
        List<Func<AppSettings, AppSettings>>? deferred = null;
        lock (_coalesceLock)
        {
            (hasSave, baseSettings) = (_hasQueuedSave, _queuedBase);
            if (_queuedMutators is { Count: > 0 })
            {
                deferred = new List<Func<AppSettings, AppSettings>>(_queuedMutators);
                _queuedMutators.Clear();
            }
            _hasQueuedSave = _hasDeferredRetry = false;
            _queuedBase = null;
        }
        try
        {
            AppSettings target = hasSave ? baseSettings! : LoadForUpdateCore();
            if (deferred is not null)
            {
                for (int i = 0; i < deferred.Count; i++)
                {
                    target = (deferred[i](target) ?? throw new InvalidOperationException("Settings mutator must not return null.")).Normalize();
                }
            }
            return SaveCore((mutator(target) ?? throw new InvalidOperationException("Settings mutator must not return null.")).Normalize(), clearPendingQueue: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (hasSave || deferred is { Count: > 0 })
            {
                lock (_coalesceLock)
                {
                    if (!_hasQueuedSave)
                    {
                        if (hasSave)
                        {
                            _hasQueuedSave = true;
                            _queuedBase = baseSettings;
                        }
                        if (deferred is { Count: > 0 })
                        {
                            _queuedMutators ??= [];
                            _queuedMutators.InsertRange(0, deferred);
                        }
                        _hasDeferredRetry = !_flushScheduled;
                    }
                }
            }
            throw;
        }
    }

    private AppSettings LoadCore()
    {
        if (TryReadFromDisk(requireReadHandleProbe: false, out AppSettings settings, out Exception? failure))
        {
            return settings;
        }
        if (_coordinator.LastKnownGood is AppSettings lkg)
        {
            AppLog.Warn(LogCategory, "settings.json is temporarily unreadable; returning last-known-good settings (disk file untouched).", failure);
            return lkg;
        }
        AppLog.Error(LogCategory, "settings.json is unreadable and no last-known-good snapshot exists; using in-memory defaults (disk file untouched).", failure);
        return new AppSettings().Normalize();
    }

    private AppSettings LoadForUpdateCore()
    {
        if (TryReadFromDisk(requireReadHandleProbe: true, out AppSettings settings, out Exception? failure))
        {
            return settings;
        }
        AppLog.Warn(LogCategory, "settings.json exists but remained locked or unreadable after retries; aborting update to preserve saved settings.", failure);
        throw new IOException("settings.json exists but could not be read (locked or access denied); the update was aborted to avoid overwriting saved settings.", failure);
    }

    private bool TryReadFromDisk(bool requireReadHandleProbe, out AppSettings settings, out Exception? failure)
    {
        failure = null;
        if (!(requireReadHandleProbe ? JsonIndexStore.TryProbeStamp(_settingsFilePath, out FileStamp stamp) : JsonIndexStore.TryProbeFastStat(_settingsFilePath, out stamp)))
        {
            settings = null!;
            failure = new IOException("settings.json could not be accessed.");
            return false;
        }
        if (!stamp.Exists)
        {
            settings = new AppSettings().Normalize();
            return true;
        }
        if (_coordinator.IndexCache is SettingsCacheState cached && cached.Stamp == stamp)
        {
            settings = cached.Settings;
            return true;
        }

        string json;
        try
        {
            json = AtomicFileHelper.ReadAllTextSharedWithRetry(_settingsFilePath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            settings = new AppSettings().Normalize();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            settings = null!;
            failure = ex;
            return false;
        }
        if (string.IsNullOrWhiteSpace(json))
        {
            AppLog.Warn(LogCategory, "settings.json is empty; using defaults.");
            settings = new AppSettings().Normalize();
            return true;
        }
        try
        {
            if (JsonSerializer.Deserialize(json, StavefallJsonContext.Default.AppSettings) is { } parsed)
            {
                settings = Remember(parsed.Normalize(), stamp);
                return true;
            }
            string? bakNull = AtomicFileHelper.TryQuarantineCorruptFile(_settingsFilePath);
            _coordinator.LastRecoveryNotice = new StorageRecoveryNotice(SettingsFileName, bakNull, "Null settings.json quarantined and reset to defaults.", DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            string? bakPath = AtomicFileHelper.TryQuarantineCorruptFile(_settingsFilePath, ex);
            _coordinator.LastRecoveryNotice = new StorageRecoveryNotice(SettingsFileName, bakPath, "Corrupt settings.json quarantined and reset to defaults.", DateTime.UtcNow);
        }
        settings = Remember(new AppSettings().Normalize(), default);
        return true;
    }

    private AppSettings SaveCore(AppSettings normalized, bool clearPendingQueue = true)
    {
        if (clearPendingQueue)
        {
            lock (_coalesceLock)
            {
                _hasQueuedSave = _hasDeferredRetry = false;
                _queuedBase = null;
                _queuedMutators?.Clear();
            }
        }
        AtomicFileHelper.WriteAllTextAtomic(_settingsFilePath, JsonSerializer.Serialize(normalized, StavefallJsonContext.Default.AppSettings));
        _ = JsonIndexStore.TryProbeFastStat(_settingsFilePath, out FileStamp stamp);
        return Remember(normalized, stamp);
    }

    private AppSettings Remember(AppSettings settings, FileStamp stamp)
    {
        _coordinator.LastKnownGood = settings;
        _coordinator.IndexCache = stamp.Exists ? new SettingsCacheState(settings, stamp) : null;
        return settings;
    }

    private sealed record SettingsCacheState(AppSettings Settings, FileStamp Stamp);
}
