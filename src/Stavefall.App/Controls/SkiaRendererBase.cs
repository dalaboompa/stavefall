using System.Globalization;
using SkiaSharp;
using Stavefall.App.Localization;
using Stavefall.App.Theming;
using Stavefall.Core.Engine;

namespace Stavefall.App.Controls;

/// <summary>
/// Shared thread-safe base for zero-per-frame-allocation SkiaSharp renderers managing theme polarity,
/// Windows contrast palettes, invalidation, and disposal.
/// </summary>
public abstract class SkiaRendererBase : IDisposable
{
    private protected readonly Action? _onInvalidate;
    private protected readonly Lock _drawSync = new();
    private protected bool _isDarkTheme;
    private protected bool _resourcesReady;
    private protected CanvasTheme _theme = CanvasTheme.Light;
    private protected ContrastColors? _contrast;
    private protected CultureInfo? _cachedUiCulture;
    private protected int _cachedUiScaleVersion = -1;

    private protected SkiaRendererBase(Action? onInvalidate) => _onInvalidate = onInvalidate;

    /// <summary>Gets or sets a value indicating whether the control renders using dark theme colors.</summary>
    public bool IsDarkTheme
    {
        get => GetLocked(ref _isDarkTheme);
        set => SetLocked(ref _isDarkTheme, value, OnThemePropertyUpdatedLocked);
    }

    /// <summary>Gets or sets the Windows contrast theme colours, or <see langword="null"/> to use the designed themes.</summary>
    public ContrastColors? Contrast
    {
        get => GetLocked(ref _contrast);
        set => SetLocked(ref _contrast, value, OnContrastPropertyUpdatedLocked);
    }

    private void OnThemePropertyUpdatedLocked()
    {
        _theme = CanvasTheme.For(_isDarkTheme, _contrast);
        OnThemeChangedLocked();
    }

    private void OnContrastPropertyUpdatedLocked()
    {
        _theme = CanvasTheme.For(_isDarkTheme, _contrast);
        OnContrastChangedLocked();
    }

    private protected T GetLocked<T>(ref T field)
    {
        lock (_drawSync)
        {
            return field;
        }
    }

    private protected bool SetLocked<T>(ref T field, T value, Action? onChangedLocked = null)
    {
        bool changed;
        lock (_drawSync)
        {
            changed = !EqualityComparer<T>.Default.Equals(field, value);
            if (changed)
            {
                field = value;
                onChangedLocked?.Invoke();
            }
        }
        if (changed)
        {
            InvalidateVisual();
        }
        return changed;
    }

    private protected bool NeedsTypographyOrLanguageRefreshLocked(out bool uiScaleChanged, out bool cultureChanged)
    {
        uiScaleChanged = _cachedUiScaleVersion != FluentSkiaTypography.UiScaleVersion;
        cultureChanged = !ReferenceEquals(_cachedUiCulture, LocalizationService.Instance.CurrentUiCulture);
        return uiScaleChanged || cultureChanged;
    }

    private protected void MarkTypographyAndLanguageSyncedLocked()
    {
        _cachedUiScaleVersion = FluentSkiaTypography.UiScaleVersion;
        _cachedUiCulture = LocalizationService.Instance.CurrentUiCulture;
    }

    private protected void InvalidateVisual() => _onInvalidate?.Invoke();
    private protected virtual void OnThemeChangedLocked()
    {
    }
    private protected virtual void OnContrastChangedLocked() => OnThemeChangedLocked();
    internal virtual void ReleaseCaches()
    {
    }

    /// <inheritdoc />
    public abstract void Dispose();
}

/// <summary>Shared base for Practice workspace Skia renderers sharing hand colors, note-name/fingering toggles, engine binding, and status pills.</summary>
public abstract class PracticeSkiaRendererBase : SkiaRendererBase
{
    private protected readonly SkiaRenderCache.CachedTextBlob[] _fingeringBlobs = new SkiaRenderCache.CachedTextBlob[6];
    private protected readonly SkiaRenderCache.CachedTextBlob[] _readyCountdownBlobs = new SkiaRenderCache.CachedTextBlob[SkiaRenderCache.MaxCachedCountdownSeconds + 1];
    private protected readonly SkiaRenderCache.CachedTextBlob[] _waitStartKeyBlobs = new SkiaRenderCache.CachedTextBlob[128];

    private protected SkiaRenderCache.CachedTextBlob _waitingBlob;
    private protected SkiaRenderCache.CachedTextBlob _waitStartChordBlob;
    private protected SkiaRenderCache.CachedTextBlob _waitStartGenericBlob;
    private protected SkiaRenderCache.CachedTextBlob _noSongBlob;
    private protected SKFont? _bannerFont;
    private protected SKFont? _fingeringFont;
    private protected PracticeEngine? _engine;
    private protected SKColor _rightHandColor = new(0x25, 0x63, 0xEB);
    private protected SKColor _leftHandColor = new(0x16, 0xA3, 0x4A);
    private protected bool _showNoteNames = true;
    private protected bool _showFingerings = true;

    private protected PracticeSkiaRendererBase(Action? onInvalidate) : base(onInvalidate)
    {
    }

    /// <summary>Gets or sets a value indicating whether pitch names are drawn on notes.</summary>
    public bool ShowNoteNames
    {
        get => GetLocked(ref _showNoteNames);
        set => SetLocked(ref _showNoteNames, value, OnShowNoteNamesChangedLocked);
    }

    /// <summary>Gets or sets a value indicating whether finger numbers (1–5) are drawn.</summary>
    public bool ShowFingerings
    {
        get => GetLocked(ref _showFingerings);
        set => SetLocked(ref _showFingerings, value);
    }

    /// <summary>Gets or sets the hex color used for right-hand notes.</summary>
    public string RightHandHexColor
    {
        get => SkiaRenderCache.GetHexColorLocked(_drawSync, ref _rightHandColor);
        set => SkiaRenderCache.SetHexColorLocked(_drawSync, ref _rightHandColor, value, _onInvalidate, OnHandColorChangedLocked);
    }

    /// <summary>Gets or sets the hex color used for left-hand notes.</summary>
    public string LeftHandHexColor
    {
        get => SkiaRenderCache.GetHexColorLocked(_drawSync, ref _leftHandColor);
        set => SkiaRenderCache.SetHexColorLocked(_drawSync, ref _leftHandColor, value, _onInvalidate, OnHandColorChangedLocked);
    }

    /// <summary>Binds the renderer to a <see cref="PracticeEngine"/> instance.</summary>
    public abstract void SetEngine(PracticeEngine? engine);

    private protected virtual void OnShowNoteNamesChangedLocked()
    {
    }

    private protected virtual void OnHandColorChangedLocked() => OnThemeChangedLocked();

    private protected void InitSharedPracticeBlobs(SKFont bannerFont, SKFont fingeringFont, string noSongMessage)
    {
        _bannerFont = bannerFont;
        _fingeringFont = fingeringFont;
        RebuildSharedPracticeBlobsLocked(noSongMessage, rebuildFingerings: true);
    }

    private protected void RebuildSharedPracticeBlobsLocked(string noSongMessage, bool rebuildFingerings)
    {
        if (rebuildFingerings && _fingeringFont is not null)
        {
            SkiaRenderCache.DisposeBlobArray(_fingeringBlobs, clearInPlace: true);
            for (int f = 1; f <= 5; f++)
            {
                _fingeringBlobs[f] = SkiaRenderCache.CreateTextBlob(f.ToString(CultureInfo.InvariantCulture), _fingeringFont, 8);
            }
        }
        SkiaRenderCache.DisposeBlobArray(_readyCountdownBlobs, clearInPlace: true);
        SkiaRenderCache.DisposeBlobArray(_waitStartKeyBlobs, clearInPlace: true);
        SkiaRenderCache.DisposeBlob(ref _noSongBlob);
        SkiaRenderCache.DisposeBlob(ref _waitingBlob);
        SkiaRenderCache.DisposeBlob(ref _waitStartChordBlob);
        SkiaRenderCache.DisposeBlob(ref _waitStartGenericBlob);
        if (_bannerFont is not null)
        {
            _noSongBlob = SkiaRenderCache.CreateTextBlob(noSongMessage, _bannerFont);
            _waitingBlob = SkiaRenderCache.CreateTextBlob(LocalizationService.Instance.CanvasWaitingForChord, _bannerFont);
            _waitStartChordBlob = SkiaRenderCache.CreateTextBlob(LocalizationService.GetString("Practice_WaitingForChordStart"), _bannerFont);
            _waitStartGenericBlob = SkiaRenderCache.CreateTextBlob(LocalizationService.GetString("Practice_WaitingForFirstKey"), _bannerFont);
        }
    }

    private protected void DisposeSharedPracticeBlobs()
    {
        SkiaRenderCache.DisposeBlobArray(_fingeringBlobs, clearInPlace: true);
        SkiaRenderCache.DisposeBlobArray(_readyCountdownBlobs, clearInPlace: true);
        SkiaRenderCache.DisposeBlobArray(_waitStartKeyBlobs, clearInPlace: true);
        SkiaRenderCache.DisposeBlob(ref _noSongBlob);
        SkiaRenderCache.DisposeBlob(ref _waitingBlob);
        SkiaRenderCache.DisposeBlob(ref _waitStartChordBlob);
        SkiaRenderCache.DisposeBlob(ref _waitStartGenericBlob);
        SkiaRenderCache.DisposeAndNull(ref _fingeringFont);
        SkiaRenderCache.DisposeAndNull(ref _bannerFont);
    }

    private protected SkiaRenderCache.CachedTextBlob GetOrCreateReadyCountdownBlob(int remainingSeconds)
    {
        int sec = Math.Clamp(remainingSeconds, 0, SkiaRenderCache.MaxCachedCountdownSeconds);
        ref SkiaRenderCache.CachedTextBlob blob = ref _readyCountdownBlobs[sec];
        if (blob.Blob is null && _bannerFont is not null)
        {
            blob = SkiaRenderCache.CreateTextBlob(SkiaRenderCache.FormatReadyCountdown(sec), _bannerFont);
        }
        return blob;
    }

    private protected SkiaRenderCache.CachedTextBlob SelectWaitStartKeyBlob(PracticeRenderSnapshot snapshot)
    {
        if (snapshot.WaitStartKeyTargetCount == 1 && snapshot.WaitStartKeyPitch is >= 0 and < 128)
        {
            ref SkiaRenderCache.CachedTextBlob entry = ref _waitStartKeyBlobs[snapshot.WaitStartKeyPitch];
            if (entry.Blob is null && _bannerFont is not null)
            {
                entry = SkiaRenderCache.CreateTextBlob(SkiaRenderCache.FormatWaitStartKey(snapshot.WaitStartKeyPitch), _bannerFont);
            }
            return entry;
        }
        return snapshot.WaitStartKeyTargetCount > 1 ? _waitStartChordBlob : _waitStartGenericBlob;
    }

    private protected static void SetPitchBit(ref ulong lo, ref ulong hi, int pitch)
    {
        if ((uint)pitch < 64u)
        {
            lo |= 1UL << pitch;
        }
        else if ((uint)pitch < 128u)
        {
            hi |= 1UL << (pitch - 64);
        }
    }
}
