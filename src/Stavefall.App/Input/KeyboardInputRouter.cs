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
    /// <summary>Routes a key-down event with full workspace, focus, and modal overlay arbitration.</summary>
    public static KeyboardRouteResult RouteKeyDown(
        AppKey key, AppKeyModifiers modifiers, bool isHelpOverlayOpen, bool isTextInputFocused,
        bool isKeyboardPianoEnabled, bool isPracticeActive, bool isCalibrationOpen, bool isPostRunSummaryOpen,
        AppPhysicalKey physicalKey = AppPhysicalKey.None, bool isInteractiveControlFocused = false,
        bool isCalibrationActive = false, bool isCalibrationCancelOrSaveFocused = false)
    {
        GetModifierFlags(key, modifiers, out bool hasCtrl, out bool hasAlt, out bool hasShift, out bool isQuestionMark, out bool isF1);

        // Allow Esc / F1 to escape or toggle help even when a NumberBox inside CalibrationDialog has focus.
        if (isTextInputFocused)
        {
            if (isCalibrationOpen && !isHelpOverlayOpen && key == AppKey.Escape && !hasCtrl && !hasAlt)
            {
                return new KeyboardRouteResult(KeyboardShortcutAction.DismissModal);
            }
            if (isF1)
            {
                return new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay);
            }
            return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        }

        if (isHelpOverlayOpen)
        {
            return RouteHelpOverlayKey(key, isF1, isQuestionMark, hasCtrl, hasAlt);
        }

        if (isCalibrationOpen)
        {
            if (key == AppKey.Escape && !hasCtrl && !hasAlt)
            {
                return new KeyboardRouteResult(KeyboardShortcutAction.DismissModal);
            }
            if (key == AppKey.Space && isCalibrationActive && !hasCtrl && !hasAlt && !isCalibrationCancelOrSaveFocused)
            {
                return new KeyboardRouteResult(KeyboardShortcutAction.CalibrationTap);
            }
            if ((key == AppKey.Space || key == AppKey.Enter) && !hasCtrl && !hasAlt)
            {
                if (isInteractiveControlFocused)
                {
                    return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
                }
                return new KeyboardRouteResult(KeyboardShortcutAction.CalibrationTap);
            }
            if (isF1 || isQuestionMark)
            {
                return new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay);
            }
            return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: !IsModalNavigationKey(key, hasCtrl, hasAlt));
        }

        if (isPostRunSummaryOpen)
        {
            if (key == AppKey.Escape && !hasCtrl && !hasAlt)
            {
                return new KeyboardRouteResult(KeyboardShortcutAction.DismissModal);
            }
            if (isF1 || isQuestionMark)
            {
                return new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay);
            }
            return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: !IsModalNavigationKey(key, hasCtrl, hasAlt));
        }

        if (!isPracticeActive)
        {
            if (hasCtrl && hasShift && !hasAlt && key == AppKey.F)
            {
                return new KeyboardRouteResult(KeyboardShortcutAction.AutoFingering);
            }
            return isF1 || isQuestionMark
                ? new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay)
                : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        }

        return RoutePracticeKeyDown(key, physicalKey, hasCtrl, hasAlt, hasShift, isQuestionMark, isF1, isKeyboardPianoEnabled, isInteractiveControlFocused);
    }

    /// <summary>Routes a key-down event into either a practice shortcut, a PC piano key, or unhandled pass-through.</summary>
    public static KeyboardRouteResult RouteKeyDown(
        AppKey key, AppKeyModifiers modifiers, bool isHelpOverlayOpen, bool isTextInputFocused, bool isKeyboardPianoEnabled,
        AppPhysicalKey physicalKey = AppPhysicalKey.None, bool isInteractiveControlFocused = false)
    {
        if (isTextInputFocused)
        {
            return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        }
        GetModifierFlags(key, modifiers, out bool hasCtrl, out bool hasAlt, out bool hasShift, out bool isQuestionMark, out bool isF1);
        return isHelpOverlayOpen
            ? RouteHelpOverlayKey(key, isF1, isQuestionMark, hasCtrl, hasAlt)
            : RoutePracticeKeyDown(key, physicalKey, hasCtrl, hasAlt, hasShift, isQuestionMark, isF1, isKeyboardPianoEnabled, isInteractiveControlFocused);
    }

    /// <summary>Routes a key-up event to release any matching held PC piano key or virtual sustain pedal.</summary>
    public static KeyboardRouteResult RouteKeyUp(AppKey key, bool isTextInputFocused, bool isKeyboardPianoEnabled = true, AppPhysicalKey physicalKey = AppPhysicalKey.None)
    {
        if (!isKeyboardPianoEnabled)
        {
            return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        }
        bool handled = !isTextInputFocused;
        if (IsSustainKey(key, physicalKey))
        {
            return new KeyboardRouteResult(KeyboardShortcutAction.SustainHold, Handled: handled);
        }
        return TryMapPianoKey(key, physicalKey, out MidiKeyboardKey pianoKey)
            ? new KeyboardRouteResult(KeyboardShortcutAction.PianoKey, pianoKey, Handled: handled)
            : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
    }

    private static KeyboardRouteResult RoutePracticeKeyDown(
        AppKey key, AppPhysicalKey physicalKey, bool hasCtrl, bool hasAlt, bool hasShift, bool isQuestionMark, bool isF1,
        bool isKeyboardPianoEnabled, bool isInteractiveControlFocused)
    {
        if (isF1 || isQuestionMark)
        {
            return new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay);
        }

        // WCAG 2.1.1: never steal Space/Enter from a focused CheckBox, ToggleButton, Button, Slider, or ComboBox.
        if (isInteractiveControlFocused && key is AppKey.Space or AppKey.Enter && !hasCtrl && !hasAlt)
        {
            return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        }

        // With a known physical key, piano keys win over symbol shortcuts: on AZERTY the key in the US "6" position
        // types "-", which must play a note rather than lower the tempo. On QWERTY the two sets never overlap.
        if (isKeyboardPianoEnabled && physicalKey != AppPhysicalKey.None && !hasCtrl && !hasAlt && !hasShift
            && TryMapPhysicalKey(physicalKey, out MidiKeyboardKey physicalPianoKey))
        {
            return new KeyboardRouteResult(KeyboardShortcutAction.PianoKey, physicalPianoKey);
        }
        if (hasCtrl && !hasAlt)
        {
            if (hasShift && key == AppKey.F)
            {
                return new KeyboardRouteResult(KeyboardShortcutAction.AutoFingering);
            }
            return TryMapWrH(key) is { } ctrlAction
                ? new KeyboardRouteResult(ctrlAction)
                : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        }
        if (hasAlt)
        {
            return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        }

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
        {
            return new KeyboardRouteResult(global);
        }

        if (!isKeyboardPianoEnabled)
        {
            return !hasShift && TryMapWrH(key) is { } action
                ? new KeyboardRouteResult(action)
                : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        }

        if (IsSustainKey(key, physicalKey))
        {
            return new KeyboardRouteResult(KeyboardShortcutAction.SustainHold);
        }
        if (key == AppKey.PageUp)
        {
            return new KeyboardRouteResult(KeyboardShortcutAction.OctaveUp);
        }
        if (key == AppKey.PageDown)
        {
            return new KeyboardRouteResult(KeyboardShortcutAction.OctaveDown);
        }
        if (!hasShift && TryMapPianoKey(key, physicalKey, out MidiKeyboardKey pianoKey))
        {
            return new KeyboardRouteResult(KeyboardShortcutAction.PianoKey, pianoKey);
        }
        return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
    }

    private static KeyboardRouteResult RouteHelpOverlayKey(AppKey key, bool isF1, bool isQuestionMark, bool hasCtrl, bool hasAlt)
    {
        if (isF1 || isQuestionMark || (key == AppKey.Escape && !hasCtrl && !hasAlt))
        {
            return new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay);
        }
        return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: !IsModalNavigationKey(key, hasCtrl, hasAlt));
    }

    /// <summary>Computes the next vertical scroll offset for modal keyboard navigation keys (<c>Up</c>, <c>Down</c>, <c>PageUp</c>, <c>PageDown</c>, <c>Home</c>, <c>End</c>).</summary>
    public static bool TryComputeModalScrollOffset(
        AppKey key, AppKeyModifiers modifiers, double currentOffset, double viewportHeight, double scrollableHeight, out double targetOffset)
    {
        targetOffset = currentOffset;
        if ((modifiers & (AppKeyModifiers.Control | AppKeyModifiers.Alt)) != 0)
        {
            return false;
        }
        if (key is not (AppKey.Up or AppKey.Down or AppKey.PageUp or AppKey.PageDown or AppKey.Home or AppKey.End))
        {
            return false;
        }
        if (!double.IsFinite(scrollableHeight) || scrollableHeight <= 0.5)
        {
            return false;
        }

        double current = double.IsFinite(currentOffset) ? Math.Clamp(currentOffset, 0.0, scrollableHeight) : 0.0;
        double lineStep = 48.0;
        double pageStep = double.IsFinite(viewportHeight) && viewportHeight > lineStep ? viewportHeight * 0.85 : 240.0;

        targetOffset = key switch
        {
            AppKey.Up => Math.Max(0.0, current - lineStep),
            AppKey.Down => Math.Min(scrollableHeight, current + lineStep),
            AppKey.PageUp => Math.Max(0.0, current - pageStep),
            AppKey.PageDown => Math.Min(scrollableHeight, current + pageStep),
            AppKey.Home => 0.0,
            AppKey.End => scrollableHeight,
            _ => current
        };
        return true;
    }

    private static bool IsModalNavigationKey(AppKey key, bool hasCtrl, bool hasAlt) =>
        !hasCtrl && !hasAlt && key is AppKey.Tab or AppKey.Enter or AppKey.Space or AppKey.Up or AppKey.Down or AppKey.PageUp or AppKey.PageDown or AppKey.Home or AppKey.End;

    private static void GetModifierFlags(AppKey key, AppKeyModifiers modifiers, out bool hasCtrl, out bool hasAlt, out bool hasShift, out bool isQuestionMark, out bool isF1)
    {
        hasCtrl = (modifiers & AppKeyModifiers.Control) != 0;
        hasAlt = (modifiers & AppKeyModifiers.Alt) != 0;
        hasShift = (modifiers & AppKeyModifiers.Shift) != 0;
        isQuestionMark = key == AppKey.OemQuestion && hasShift && !hasCtrl && !hasAlt;
        isF1 = key == AppKey.F1 && !hasCtrl && !hasAlt;
    }

    private static KeyboardShortcutAction? TryMapWrH(AppKey key) => key switch
    {
        AppKey.W => KeyboardShortcutAction.ToggleWaitMode,
        AppKey.R => KeyboardShortcutAction.Restart,
        AppKey.H => KeyboardShortcutAction.CycleHand,
        _ => null
    };

    private static readonly (AppKey Key, MidiKeyboardKey PianoKey)[] PianoKeyMap =
    [
        (AppKey.Z, MidiKeyboardKey.Z), (AppKey.S, MidiKeyboardKey.S), (AppKey.X, MidiKeyboardKey.X), (AppKey.D, MidiKeyboardKey.D),
        (AppKey.C, MidiKeyboardKey.C), (AppKey.V, MidiKeyboardKey.V), (AppKey.G, MidiKeyboardKey.G), (AppKey.B, MidiKeyboardKey.B),
        (AppKey.H, MidiKeyboardKey.H), (AppKey.N, MidiKeyboardKey.N), (AppKey.J, MidiKeyboardKey.J), (AppKey.M, MidiKeyboardKey.M),
        (AppKey.OemComma, MidiKeyboardKey.Comma), (AppKey.L, MidiKeyboardKey.L), (AppKey.OemPeriod, MidiKeyboardKey.Period),
        (AppKey.Q, MidiKeyboardKey.Q), (AppKey.D2, MidiKeyboardKey.D2), (AppKey.W, MidiKeyboardKey.W), (AppKey.D3, MidiKeyboardKey.D3),
        (AppKey.E, MidiKeyboardKey.E), (AppKey.R, MidiKeyboardKey.R), (AppKey.D5, MidiKeyboardKey.D5), (AppKey.T, MidiKeyboardKey.T),
        (AppKey.D6, MidiKeyboardKey.D6), (AppKey.Y, MidiKeyboardKey.Y), (AppKey.D7, MidiKeyboardKey.D7), (AppKey.U, MidiKeyboardKey.U),
        (AppKey.I, MidiKeyboardKey.I), (AppKey.D9, MidiKeyboardKey.D9), (AppKey.O, MidiKeyboardKey.O), (AppKey.D0, MidiKeyboardKey.D0),
        (AppKey.P, MidiKeyboardKey.P), (AppKey.OemSemicolon, MidiKeyboardKey.Semicolon), (AppKey.OemQuestion, MidiKeyboardKey.Slash)
    ];

    private static readonly (AppPhysicalKey Key, MidiKeyboardKey PianoKey)[] PhysicalPianoKeyMap =
    [
        (AppPhysicalKey.Z, MidiKeyboardKey.Z), (AppPhysicalKey.S, MidiKeyboardKey.S), (AppPhysicalKey.X, MidiKeyboardKey.X), (AppPhysicalKey.D, MidiKeyboardKey.D),
        (AppPhysicalKey.C, MidiKeyboardKey.C), (AppPhysicalKey.V, MidiKeyboardKey.V), (AppPhysicalKey.G, MidiKeyboardKey.G), (AppPhysicalKey.B, MidiKeyboardKey.B),
        (AppPhysicalKey.H, MidiKeyboardKey.H), (AppPhysicalKey.N, MidiKeyboardKey.N), (AppPhysicalKey.J, MidiKeyboardKey.J), (AppPhysicalKey.M, MidiKeyboardKey.M),
        (AppPhysicalKey.Comma, MidiKeyboardKey.Comma), (AppPhysicalKey.L, MidiKeyboardKey.L), (AppPhysicalKey.Period, MidiKeyboardKey.Period),
        (AppPhysicalKey.Q, MidiKeyboardKey.Q), (AppPhysicalKey.Digit2, MidiKeyboardKey.D2), (AppPhysicalKey.W, MidiKeyboardKey.W), (AppPhysicalKey.Digit3, MidiKeyboardKey.D3),
        (AppPhysicalKey.E, MidiKeyboardKey.E), (AppPhysicalKey.R, MidiKeyboardKey.R), (AppPhysicalKey.Digit5, MidiKeyboardKey.D5), (AppPhysicalKey.T, MidiKeyboardKey.T),
        (AppPhysicalKey.Digit6, MidiKeyboardKey.D6), (AppPhysicalKey.Y, MidiKeyboardKey.Y), (AppPhysicalKey.Digit7, MidiKeyboardKey.D7), (AppPhysicalKey.U, MidiKeyboardKey.U),
        (AppPhysicalKey.I, MidiKeyboardKey.I), (AppPhysicalKey.Digit9, MidiKeyboardKey.D9), (AppPhysicalKey.O, MidiKeyboardKey.O), (AppPhysicalKey.Digit0, MidiKeyboardKey.D0),
        (AppPhysicalKey.P, MidiKeyboardKey.P), (AppPhysicalKey.Semicolon, MidiKeyboardKey.Semicolon), (AppPhysicalKey.Slash, MidiKeyboardKey.Slash)
    ];

    private static bool TryMapPianoKey(AppKey key, AppPhysicalKey physicalKey, out MidiKeyboardKey pianoKey)
        => physicalKey != AppPhysicalKey.None ? TryMapPhysicalKey(physicalKey, out pianoKey) : TryMapLogicalKey(key, out pianoKey);

    private static bool TryMapPhysicalKey(AppPhysicalKey physicalKey, out MidiKeyboardKey pianoKey)
    {
        for (int i = 0; i < PhysicalPianoKeyMap.Length; i++)
        {
            if (PhysicalPianoKeyMap[i].Key == physicalKey)
            {
                pianoKey = PhysicalPianoKeyMap[i].PianoKey;
                return true;
            }
        }
        pianoKey = default;
        return false;
    }

    private static bool TryMapLogicalKey(AppKey key, out MidiKeyboardKey pianoKey)
    {
        for (int i = 0; i < PianoKeyMap.Length; i++)
        {
            if (PianoKeyMap[i].Key == key)
            {
                pianoKey = PianoKeyMap[i].PianoKey;
                return true;
            }
        }
        pianoKey = default;
        return false;
    }

    private static bool IsSustainKey(AppKey key, AppPhysicalKey physicalKey)
        => physicalKey != AppPhysicalKey.None
            ? physicalKey is AppPhysicalKey.Backslash or AppPhysicalKey.IntlBackslash
            : key is AppKey.OemPipe or AppKey.OemBackslash;
}
