using Stavefall.Midi.Devices;

namespace Stavefall.App.Input;

/// <summary>Logical action resolved by <see cref="KeyboardInputRouter"/> from a keyboard event.</summary>
public enum KeyboardShortcutAction
{
    /// <summary>No shortcut or piano action matched.</summary>
    None = 0,
    /// <summary>Play or pause practice playback (<c>Space</c>).</summary>
    PlayPause,
    /// <summary>Restart playback from bar 1 or loop start (<c>R</c> / <c>Ctrl+R</c>).</summary>
    Restart,
    /// <summary>Set section loop start to current bar (<c>[</c>).</summary>
    SetLoopStart,
    /// <summary>Set section loop end to current bar (<c>]</c>).</summary>
    SetLoopEnd,
    /// <summary>Increase tempo by 5% (<c>+</c> / <c>=</c>).</summary>
    TempoUp,
    /// <summary>Decrease tempo by 5% (<c>-</c>).</summary>
    TempoDown,
    /// <summary>Toggle Wait mode (<c>W</c> / <c>Ctrl+W</c>).</summary>
    ToggleWaitMode,
    /// <summary>Cycle active practice hand (<c>H</c> / <c>Ctrl+H</c>).</summary>
    CycleHand,
    /// <summary>Open Auto Fingering options for the current song (<c>Ctrl+Shift+F</c>).</summary>
    AutoFingering,
    /// <summary>Toggle keyboard shortcuts help overlay (<c>?</c> / <c>F1</c>).</summary>
    ToggleHelpOverlay,
    /// <summary>Dismiss active modal overlay (<c>Esc</c>).</summary>
    DismissModal,
    /// <summary>Record a tap beat while latency calibration is active (<c>Space</c> / <c>Enter</c>).</summary>
    CalibrationTap,
    /// <summary>Hold or release virtual sustain pedal (<c>\</c>).</summary>
    SustainHold,
    /// <summary>Shift PC piano base octave up (<c>PageUp</c>).</summary>
    OctaveUp,
    /// <summary>Shift PC piano base octave down (<c>PageDown</c>).</summary>
    OctaveDown,
    /// <summary>Play or release a mapped PC piano key.</summary>
    PianoKey
}

/// <summary>Result of arbitrating a key event between global shortcuts and <see cref="KeyboardMidiMapper"/>.</summary>
public readonly record struct KeyboardRouteResult(KeyboardShortcutAction Action, MidiKeyboardKey? PianoKey = null, bool Handled = true);

/// <summary>Pure, UI-framework-agnostic key router that resolves focus suppression, modal keys, shortcuts, and PC piano keys.</summary>
public static class KeyboardInputRouter
{
    private static readonly (AppPhysicalKey Physical, AppKey Logical, MidiKeyboardKey Midi)[] PianoKeys =
    [
        (AppPhysicalKey.Z, AppKey.Z, MidiKeyboardKey.Z), (AppPhysicalKey.S, AppKey.S, MidiKeyboardKey.S), (AppPhysicalKey.X, AppKey.X, MidiKeyboardKey.X),
        (AppPhysicalKey.D, AppKey.D, MidiKeyboardKey.D), (AppPhysicalKey.C, AppKey.C, MidiKeyboardKey.C), (AppPhysicalKey.V, AppKey.V, MidiKeyboardKey.V),
        (AppPhysicalKey.G, AppKey.G, MidiKeyboardKey.G), (AppPhysicalKey.B, AppKey.B, MidiKeyboardKey.B), (AppPhysicalKey.H, AppKey.H, MidiKeyboardKey.H),
        (AppPhysicalKey.N, AppKey.N, MidiKeyboardKey.N), (AppPhysicalKey.J, AppKey.J, MidiKeyboardKey.J), (AppPhysicalKey.M, AppKey.M, MidiKeyboardKey.M),
        (AppPhysicalKey.Comma, AppKey.OemComma, MidiKeyboardKey.Comma), (AppPhysicalKey.L, AppKey.L, MidiKeyboardKey.L), (AppPhysicalKey.Period, AppKey.OemPeriod, MidiKeyboardKey.Period),
        (AppPhysicalKey.Semicolon, AppKey.OemSemicolon, MidiKeyboardKey.Semicolon), (AppPhysicalKey.Slash, AppKey.OemQuestion, MidiKeyboardKey.Slash),
        (AppPhysicalKey.Q, AppKey.Q, MidiKeyboardKey.Q), (AppPhysicalKey.Digit2, AppKey.D2, MidiKeyboardKey.D2), (AppPhysicalKey.W, AppKey.W, MidiKeyboardKey.W),
        (AppPhysicalKey.Digit3, AppKey.D3, MidiKeyboardKey.D3), (AppPhysicalKey.E, AppKey.E, MidiKeyboardKey.E), (AppPhysicalKey.R, AppKey.R, MidiKeyboardKey.R),
        (AppPhysicalKey.Digit5, AppKey.D5, MidiKeyboardKey.D5), (AppPhysicalKey.T, AppKey.T, MidiKeyboardKey.T), (AppPhysicalKey.Digit6, AppKey.D6, MidiKeyboardKey.D6),
        (AppPhysicalKey.Y, AppKey.Y, MidiKeyboardKey.Y), (AppPhysicalKey.Digit7, AppKey.D7, MidiKeyboardKey.D7), (AppPhysicalKey.U, AppKey.U, MidiKeyboardKey.U),
        (AppPhysicalKey.I, AppKey.I, MidiKeyboardKey.I), (AppPhysicalKey.Digit9, AppKey.D9, MidiKeyboardKey.D9), (AppPhysicalKey.O, AppKey.O, MidiKeyboardKey.O),
        (AppPhysicalKey.Digit0, AppKey.D0, MidiKeyboardKey.D0), (AppPhysicalKey.P, AppKey.P, MidiKeyboardKey.P)
    ];

    /// <summary>Routes a key-down event with full workspace, focus, and modal overlay arbitration.</summary>
    public static KeyboardRouteResult RouteKeyDown(
        AppKey key, AppKeyModifiers modifiers, bool isHelpOverlayOpen, bool isTextInputFocused,
        bool isKeyboardPianoEnabled, bool isPracticeActive, bool isCalibrationOpen, bool isPostRunSummaryOpen,
        AppPhysicalKey physicalKey = AppPhysicalKey.None, bool isInteractiveControlFocused = false,
        bool isCalibrationActive = false, bool isCalibrationCancelOrSaveFocused = false,
        bool isSliderFocused = false)
    {
        bool hasCtrl = (modifiers & AppKeyModifiers.Control) != 0, hasAlt = (modifiers & AppKeyModifiers.Alt) != 0, hasShift = (modifiers & AppKeyModifiers.Shift) != 0;
        bool isQuestionMark = key == AppKey.OemQuestion && hasShift && !hasCtrl && !hasAlt;
        bool isF1 = key == AppKey.F1 && !hasCtrl && !hasAlt;

        // CE-23: Allow Esc to dismiss Help/Calibration overlays and F1 to toggle Help even when a text/number input has focus.
        if (isTextInputFocused)
        {
            if (isHelpOverlayOpen && key == AppKey.Escape && !hasCtrl && !hasAlt)
                return new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay);
            if (isCalibrationOpen && !isHelpOverlayOpen && key == AppKey.Escape && !hasCtrl && !hasAlt)
                return new KeyboardRouteResult(KeyboardShortcutAction.DismissModal);
            return isF1 ? new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay) : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        }

        if (isHelpOverlayOpen)
            return isF1 || isQuestionMark || (key == AppKey.Escape && !hasCtrl && !hasAlt)
                ? new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay)
                : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: !IsModalNavigationKey(key, hasCtrl, hasAlt));

        if (isCalibrationOpen || isPostRunSummaryOpen)
        {
            if (key == AppKey.Escape && !hasCtrl && !hasAlt)
                return new KeyboardRouteResult(KeyboardShortcutAction.DismissModal);
            if (isCalibrationOpen && !hasCtrl && !hasAlt)
            {
                if (key == AppKey.Space && isCalibrationActive && !isCalibrationCancelOrSaveFocused)
                    return new KeyboardRouteResult(KeyboardShortcutAction.CalibrationTap);
                if (key is AppKey.Space or AppKey.Enter)
                    return isInteractiveControlFocused
                        ? new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false)
                        : new KeyboardRouteResult(KeyboardShortcutAction.CalibrationTap);
            }
            return isF1 || isQuestionMark
                ? new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay)
                : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: !IsModalNavigationKey(key, hasCtrl, hasAlt));
        }

        if (!isPracticeActive)
        {
            if (hasCtrl && hasShift && !hasAlt && key == AppKey.F)
                return new KeyboardRouteResult(KeyboardShortcutAction.AutoFingering);
            return isF1 || isQuestionMark
                ? new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay)
                : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        }

        return RoutePracticeKeyDown(key, physicalKey, hasCtrl, hasAlt, hasShift, isQuestionMark, isF1, isKeyboardPianoEnabled, isInteractiveControlFocused, isSliderFocused);
    }

    /// <summary>Routes a key-down event into either a practice shortcut, a PC piano key, or unhandled pass-through.</summary>
    public static KeyboardRouteResult RouteKeyDown(
        AppKey key, AppKeyModifiers modifiers, bool isHelpOverlayOpen, bool isTextInputFocused, bool isKeyboardPianoEnabled,
        AppPhysicalKey physicalKey = AppPhysicalKey.None, bool isInteractiveControlFocused = false) =>
        RouteKeyDown(key, modifiers, isHelpOverlayOpen, isTextInputFocused, isKeyboardPianoEnabled,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false, physicalKey, isInteractiveControlFocused);

    /// <summary>Routes a key-up event to release any matching held PC piano key or virtual sustain pedal.</summary>
    public static KeyboardRouteResult RouteKeyUp(AppKey key, bool isTextInputFocused, bool isKeyboardPianoEnabled = true, AppPhysicalKey physicalKey = AppPhysicalKey.None)
    {
        if (!isKeyboardPianoEnabled)
            return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        bool handled = !isTextInputFocused;
        if (IsSustainKey(key, physicalKey))
            return new KeyboardRouteResult(KeyboardShortcutAction.SustainHold, Handled: handled);
        return TryMapPianoKey(key, physicalKey) is { } pianoKey
            ? new KeyboardRouteResult(KeyboardShortcutAction.PianoKey, pianoKey, Handled: handled)
            : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
    }

    /// <summary>Computes the next vertical scroll offset for modal keyboard navigation keys.</summary>
    public static bool TryComputeModalScrollOffset(
        AppKey key, AppKeyModifiers modifiers, double currentOffset, double viewportHeight, double scrollableHeight, out double targetOffset)
    {
        targetOffset = currentOffset;
        if ((modifiers & (AppKeyModifiers.Control | AppKeyModifiers.Alt)) != 0
            || key is not (AppKey.Up or AppKey.Down or AppKey.PageUp or AppKey.PageDown or AppKey.Home or AppKey.End)
            || !double.IsFinite(scrollableHeight) || scrollableHeight <= 0.5)
            return false;

        double current = double.IsFinite(currentOffset) ? Math.Clamp(currentOffset, 0.0, scrollableHeight) : 0.0;
        double pageStep = double.IsFinite(viewportHeight) && viewportHeight > 48.0 ? viewportHeight * 0.85 : 240.0;
        targetOffset = key switch
        {
            AppKey.Up => Math.Max(0.0, current - 48.0),
            AppKey.Down => Math.Min(scrollableHeight, current + 48.0),
            AppKey.PageUp => Math.Max(0.0, current - pageStep),
            AppKey.PageDown => Math.Min(scrollableHeight, current + pageStep),
            AppKey.Home => 0.0,
            AppKey.End => scrollableHeight,
            _ => current
        };
        return true;
    }

    private static KeyboardRouteResult RoutePracticeKeyDown(
        AppKey key, AppPhysicalKey physicalKey, bool hasCtrl, bool hasAlt, bool hasShift, bool isQuestionMark, bool isF1,
        bool isKeyboardPianoEnabled, bool isInteractiveControlFocused, bool isSliderFocused)
    {
        if (isF1 || isQuestionMark)
            return new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay);
        if (isInteractiveControlFocused && key is AppKey.Space or AppKey.Enter && !hasCtrl && !hasAlt)
            return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        if (isKeyboardPianoEnabled && physicalKey != AppPhysicalKey.None && !hasCtrl && !hasAlt && !hasShift && TryMapPhysicalKey(physicalKey) is { } physicalPianoKey)
            return new KeyboardRouteResult(KeyboardShortcutAction.PianoKey, physicalPianoKey);
        if (hasCtrl && !hasAlt)
            return hasShift && key == AppKey.F
                ? new KeyboardRouteResult(KeyboardShortcutAction.AutoFingering)
                : TryMapWrH(key) is { } ctrlAction ? new KeyboardRouteResult(ctrlAction) : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        if (hasAlt)
            return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);

        KeyboardShortcutAction global = (key, hasShift) switch
        {
            (AppKey.Space, false) => KeyboardShortcutAction.PlayPause,
            (AppKey.OemOpenBrackets, false) => KeyboardShortcutAction.SetLoopStart,
            (AppKey.OemCloseBrackets, false) => KeyboardShortcutAction.SetLoopEnd,
            (AppKey.OemPlus or AppKey.Add, _) => KeyboardShortcutAction.TempoUp,
            (AppKey.OemMinus or AppKey.Subtract, _) => KeyboardShortcutAction.TempoDown,
            _ => KeyboardShortcutAction.None
        };
        if (global != KeyboardShortcutAction.None)
            return new KeyboardRouteResult(global);
        if (!isKeyboardPianoEnabled)
            return !hasShift && TryMapWrH(key) is { } action ? new KeyboardRouteResult(action) : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        if (IsSustainKey(key, physicalKey))
            return new KeyboardRouteResult(KeyboardShortcutAction.SustainHold);
        if (key is AppKey.PageUp or AppKey.PageDown)
        {
            return isSliderFocused
                ? new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false)
                : new KeyboardRouteResult(key == AppKey.PageUp ? KeyboardShortcutAction.OctaveUp : KeyboardShortcutAction.OctaveDown);
        }
        return !hasShift && TryMapPianoKey(key, physicalKey) is { } pianoKey
            ? new KeyboardRouteResult(KeyboardShortcutAction.PianoKey, pianoKey)
            : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
    }

    private static bool IsModalNavigationKey(AppKey key, bool hasCtrl, bool hasAlt) =>
        !hasCtrl && !hasAlt && key is AppKey.Tab or AppKey.Enter or AppKey.Space or AppKey.Up or AppKey.Down or AppKey.PageUp or AppKey.PageDown or AppKey.Home or AppKey.End;

    private static KeyboardShortcutAction? TryMapWrH(AppKey key) => key switch
    {
        AppKey.W => KeyboardShortcutAction.ToggleWaitMode,
        AppKey.R => KeyboardShortcutAction.Restart,
        AppKey.H => KeyboardShortcutAction.CycleHand,
        _ => null
    };

    private static MidiKeyboardKey? TryMapPianoKey(AppKey key, AppPhysicalKey physicalKey) =>
        physicalKey != AppPhysicalKey.None ? TryMapPhysicalKey(physicalKey) : TryMapLogicalKey(key);

    private static MidiKeyboardKey? TryMapPhysicalKey(AppPhysicalKey physicalKey)
    {
        foreach ((AppPhysicalKey p, _, MidiKeyboardKey m) in PianoKeys)
            if (p == physicalKey)
                return m;
        return null;
    }

    private static MidiKeyboardKey? TryMapLogicalKey(AppKey key)
    {
        foreach ((_, AppKey l, MidiKeyboardKey m) in PianoKeys)
            if (l == key)
                return m;
        return null;
    }

    private static bool IsSustainKey(AppKey key, AppPhysicalKey physicalKey) =>
        physicalKey != AppPhysicalKey.None ? physicalKey is AppPhysicalKey.Backslash or AppPhysicalKey.IntlBackslash : key is AppKey.OemPipe or AppKey.OemBackslash;
}
