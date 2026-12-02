using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Stavefall.Midi.Devices;

namespace Stavefall.App.Input;

/// <summary>Logical action resolved by <see cref="KeyboardInputRouter"/> from an Avalonia key event.</summary>
public enum KeyboardShortcutAction
{
    /// <summary>No shortcut or piano action matched; allow normal event propagation.</summary>
    None,
    /// <summary>Toggles Play/Pause (<c>Space</c>).</summary>
    PlayPause,
    /// <summary>Restarts playback from the start or loop start (<c>R</c> or <c>Ctrl+R</c>).</summary>
    Restart,
    /// <summary>Sets loop start bar to the current bar (<c>[</c>).</summary>
    SetLoopStart,
    /// <summary>Sets loop end bar to the current bar (<c>]</c>).</summary>
    SetLoopEnd,
    /// <summary>Increases tempo by 5% (<c>+</c>/<c>=</c>).</summary>
    TempoUp,
    /// <summary>Decreases tempo by 5% (<c>-</c>).</summary>
    TempoDown,
    /// <summary>Toggles Wait mode (<c>W</c> or <c>Ctrl+W</c>).</summary>
    ToggleWaitMode,
    /// <summary>Cycles active hand between Both, Right, and Left (<c>H</c> or <c>Ctrl+H</c>).</summary>
    CycleHand,
    /// <summary>Opens or closes the keyboard shortcuts help overlay (<c>?</c>, <c>F1</c>, or <c>Esc</c>).</summary>
    ToggleHelpOverlay,
    /// <summary>Routes the key to <see cref="KeyboardMidiMapper"/> as a piano note.</summary>
    PianoKey,
    /// <summary>Holds or releases virtual sustain pedal CC 64 (<c>\</c>).</summary>
    SustainHold,
    /// <summary>Shifts computer-keyboard piano range up one octave (<c>PageUp</c>).</summary>
    OctaveUp,
    /// <summary>Shifts computer-keyboard piano range down one octave (<c>PageDown</c>).</summary>
    OctaveDown,
    /// <summary>Dismisses the active modal dialog or overlay (<c>Esc</c>).</summary>
    DismissModal,
    /// <summary>Records a calibration beat tap (<c>Space</c> or <c>Enter</c>) while calibrating.</summary>
    CalibrationTap
}

/// <summary>Result of arbitrating a key event between R5 global shortcuts and <see cref="KeyboardMidiMapper"/>.</summary>
public readonly record struct KeyboardRouteResult(KeyboardShortcutAction Action, MidiKeyboardKey? PianoKey = null, bool Handled = true);

/// <summary>Pure key router that resolves focus suppression, modal keys, R5 shortcuts, and PC piano keys.</summary>
public static class KeyboardInputRouter
{
    /// <summary>Returns <see langword="true"/> when <paramref name="focusedElement"/> is a text, numeric, or open dropdown control.</summary>
    public static bool IsTextInputFocused(IInputElement? focusedElement)
    {
        for (Visual? current = focusedElement as Visual; current is not null; current = current.GetVisualParent())
        {
            if (current is TextBox or NumericUpDown or ComboBoxItem || current is ComboBox { IsDropDownOpen: true }) { return true; }
        }
        return false;
    }

    /// <summary>Routes a key-down event with full workspace and modal overlay arbitration.</summary>
    public static KeyboardRouteResult RouteKeyDown(
        Key key, KeyModifiers modifiers, bool isHelpOverlayOpen, bool isTextInputFocused,
        bool isKeyboardPianoEnabled, bool isPracticeActive, bool isCalibrationOpen, bool isPostRunSummaryOpen)
    {
        if (isTextInputFocused) { return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false); }
        GetModifierFlags(key, modifiers, out bool hasCtrl, out bool hasAlt, out bool hasShift, out bool isQuestionMark, out bool isF1);

        if (isHelpOverlayOpen) { return RouteHelpOverlayKey(key, isF1, isQuestionMark, hasCtrl, hasAlt); }
        if (isCalibrationOpen)
        {
            if (key == Key.Escape && !hasCtrl && !hasAlt) { return new KeyboardRouteResult(KeyboardShortcutAction.DismissModal); }
            if ((key == Key.Space || key == Key.Enter) && !hasCtrl && !hasAlt) { return new KeyboardRouteResult(KeyboardShortcutAction.CalibrationTap); }
            if (isF1 || isQuestionMark) { return new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay); }
            return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: key != Key.Tab);
        }

        if (isPostRunSummaryOpen)
        {
            if (key == Key.Escape && !hasCtrl && !hasAlt) { return new KeyboardRouteResult(KeyboardShortcutAction.DismissModal); }
            if (isF1 || isQuestionMark) { return new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay); }
            return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: !(key is Key.Tab or Key.Enter or Key.Space && !hasCtrl && !hasAlt));
        }

        if (!isPracticeActive)
        {
            return isF1 || isQuestionMark
                ? new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay)
                : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        }

        return RoutePracticeKeyDown(key, hasCtrl, hasAlt, hasShift, isQuestionMark, isF1, isKeyboardPianoEnabled);
    }

    /// <summary>Routes a key-down event into either an R5 shortcut, a PC piano key, or unhandled pass-through.</summary>
    public static KeyboardRouteResult RouteKeyDown(
        Key key, KeyModifiers modifiers, bool isHelpOverlayOpen, bool isTextInputFocused, bool isKeyboardPianoEnabled)
    {
        if (isTextInputFocused) { return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false); }
        GetModifierFlags(key, modifiers, out bool hasCtrl, out bool hasAlt, out bool hasShift, out bool isQuestionMark, out bool isF1);
        return isHelpOverlayOpen
            ? RouteHelpOverlayKey(key, isF1, isQuestionMark, hasCtrl, hasAlt)
            : RoutePracticeKeyDown(key, hasCtrl, hasAlt, hasShift, isQuestionMark, isF1, isKeyboardPianoEnabled);
    }

    /// <summary>Routes a key-up event to release any matching held PC piano key or virtual sustain pedal.</summary>
    public static KeyboardRouteResult RouteKeyUp(Key key, bool isTextInputFocused, bool isKeyboardPianoEnabled = true)
    {
        if (!isKeyboardPianoEnabled) { return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false); }
        bool handled = !isTextInputFocused;
        if (IsSustainKey(key)) { return new KeyboardRouteResult(KeyboardShortcutAction.SustainHold, Handled: handled); }
        return TryMapAvaloniaKey(key, out MidiKeyboardKey pianoKey)
            ? new KeyboardRouteResult(KeyboardShortcutAction.PianoKey, pianoKey, Handled: handled)
            : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
    }

    private static KeyboardRouteResult RoutePracticeKeyDown(
        Key key, bool hasCtrl, bool hasAlt, bool hasShift, bool isQuestionMark, bool isF1, bool isKeyboardPianoEnabled)
    {
        if (isF1 || isQuestionMark) { return new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay); }
        if (hasCtrl && !hasAlt)
        {
            return TryMapWrH(key) is { } ctrlAction
                ? new KeyboardRouteResult(ctrlAction)
                : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        }
        if (hasAlt) { return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false); }

        KeyboardShortcutAction global = (key, hasShift) switch
        {
            (Key.Space, false) => KeyboardShortcutAction.PlayPause,
            (Key.OemOpenBrackets, false) => KeyboardShortcutAction.SetLoopStart,
            (Key.OemCloseBrackets, false) => KeyboardShortcutAction.SetLoopEnd,
            (Key.OemPlus or Key.Add, _) => KeyboardShortcutAction.TempoUp,
            (Key.OemMinus or Key.Subtract, _) => KeyboardShortcutAction.TempoDown,
            _ => KeyboardShortcutAction.None
        };
        if (global != KeyboardShortcutAction.None) { return new KeyboardRouteResult(global); }

        if (!isKeyboardPianoEnabled)
        {
            return !hasShift && TryMapWrH(key) is { } action
                ? new KeyboardRouteResult(action)
                : new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
        }

        if (IsSustainKey(key)) { return new KeyboardRouteResult(KeyboardShortcutAction.SustainHold); }
        if (key == Key.PageUp) { return new KeyboardRouteResult(KeyboardShortcutAction.OctaveUp); }
        if (key == Key.PageDown) { return new KeyboardRouteResult(KeyboardShortcutAction.OctaveDown); }
        if (!hasShift && TryMapAvaloniaKey(key, out MidiKeyboardKey pianoKey)) { return new KeyboardRouteResult(KeyboardShortcutAction.PianoKey, pianoKey); }
        return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: false);
    }

    private static KeyboardRouteResult RouteHelpOverlayKey(Key key, bool isF1, bool isQuestionMark, bool hasCtrl, bool hasAlt)
    {
        if (isF1 || isQuestionMark || key == Key.Escape) { return new KeyboardRouteResult(KeyboardShortcutAction.ToggleHelpOverlay); }
        return new KeyboardRouteResult(KeyboardShortcutAction.None, Handled: !(key is Key.Tab or Key.Enter or Key.Space && !hasCtrl && !hasAlt));
    }

    private static void GetModifierFlags(Key key, KeyModifiers modifiers, out bool hasCtrl, out bool hasAlt, out bool hasShift, out bool isQuestionMark, out bool isF1)
    {
        hasCtrl = (modifiers & KeyModifiers.Control) != 0;
        hasAlt = (modifiers & KeyModifiers.Alt) != 0;
        hasShift = (modifiers & KeyModifiers.Shift) != 0;
        isQuestionMark = (key == Key.OemQuestion || key == Key.Oem2) && hasShift && !hasCtrl && !hasAlt;
        isF1 = key == Key.F1 && !hasCtrl && !hasAlt;
    }

    private static KeyboardShortcutAction? TryMapWrH(Key key) => key switch
    {
        Key.W => KeyboardShortcutAction.ToggleWaitMode,
        Key.R => KeyboardShortcutAction.Restart,
        Key.H => KeyboardShortcutAction.CycleHand,
        _ => null
    };

    private static readonly (Key Key, MidiKeyboardKey PianoKey)[] PianoKeyMap =
    [
        (Key.Z, MidiKeyboardKey.Z), (Key.S, MidiKeyboardKey.S), (Key.X, MidiKeyboardKey.X), (Key.D, MidiKeyboardKey.D),
        (Key.C, MidiKeyboardKey.C), (Key.V, MidiKeyboardKey.V), (Key.G, MidiKeyboardKey.G), (Key.B, MidiKeyboardKey.B),
        (Key.H, MidiKeyboardKey.H), (Key.N, MidiKeyboardKey.N), (Key.J, MidiKeyboardKey.J), (Key.M, MidiKeyboardKey.M),
        (Key.OemComma, MidiKeyboardKey.Comma), (Key.L, MidiKeyboardKey.L), (Key.OemPeriod, MidiKeyboardKey.Period),
        (Key.Q, MidiKeyboardKey.Q), (Key.D2, MidiKeyboardKey.D2), (Key.W, MidiKeyboardKey.W), (Key.D3, MidiKeyboardKey.D3),
        (Key.E, MidiKeyboardKey.E), (Key.R, MidiKeyboardKey.R), (Key.D5, MidiKeyboardKey.D5), (Key.T, MidiKeyboardKey.T),
        (Key.D6, MidiKeyboardKey.D6), (Key.Y, MidiKeyboardKey.Y), (Key.D7, MidiKeyboardKey.D7), (Key.U, MidiKeyboardKey.U),
        (Key.I, MidiKeyboardKey.I), (Key.D9, MidiKeyboardKey.D9), (Key.O, MidiKeyboardKey.O), (Key.D0, MidiKeyboardKey.D0),
        (Key.P, MidiKeyboardKey.P), (Key.Oem1, MidiKeyboardKey.Semicolon), (Key.OemSemicolon, MidiKeyboardKey.Semicolon),
        (Key.Oem2, MidiKeyboardKey.Slash), (Key.OemQuestion, MidiKeyboardKey.Slash)
    ];

    private static bool TryMapAvaloniaKey(Key key, out MidiKeyboardKey pianoKey)
    {
        for (int i = 0; i < PianoKeyMap.Length; i++)
        {
            if (PianoKeyMap[i].Key == key) { pianoKey = PianoKeyMap[i].PianoKey; return true; }
        }
        pianoKey = default;
        return false;
    }

    private static bool IsSustainKey(Key key) => key is Key.Oem5 or Key.OemPipe or Key.OemBackslash;
}
