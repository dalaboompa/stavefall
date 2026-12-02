using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Stavefall.App.Input;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

public class KeyboardInputRouterTests
{
    [AvaloniaFact]
    public void RouteKeyDown_TextBoxFocused_SuppressesShortcutsAndPianoKeys()
    {
        Assert.True(KeyboardInputRouter.IsTextInputFocused(new TextBox()));
        Assert.False(KeyboardInputRouter.IsTextInputFocused(new Button()));

        KeyboardRouteResult space = KeyboardInputRouter.RouteKeyDown(
            Key.Space, KeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: true, isKeyboardPianoEnabled: true);
        KeyboardRouteResult piano = KeyboardInputRouter.RouteKeyDown(
            Key.Z, KeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: true, isKeyboardPianoEnabled: true);

        Assert.Equal(KeyboardShortcutAction.None, space.Action);
        Assert.False(space.Handled);
        Assert.Equal(KeyboardShortcutAction.None, piano.Action);
        Assert.False(piano.Handled);
    }

    [Fact]
    public void RouteKeyDown_HelpOverlayShortcutsCheckedBeforePianoSlash()
    {
        // Unmodified '/' is piano key E4 when PC Piano is enabled
        KeyboardRouteResult slashAsPiano = KeyboardInputRouter.RouteKeyDown(
            Key.OemQuestion, KeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        Assert.Equal(KeyboardShortcutAction.PianoKey, slashAsPiano.Action);
        Assert.Equal(MidiKeyboardKey.Slash, slashAsPiano.PianoKey);

        // Shift + '/' ('?') must toggle Help Overlay even when PC Piano is enabled
        KeyboardRouteResult questionMark = KeyboardInputRouter.RouteKeyDown(
            Key.OemQuestion, KeyModifiers.Shift, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        Assert.Equal(KeyboardShortcutAction.ToggleHelpOverlay, questionMark.Action);

        // F1 also toggles Help Overlay
        KeyboardRouteResult f1 = KeyboardInputRouter.RouteKeyDown(
            Key.F1, KeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        Assert.Equal(KeyboardShortcutAction.ToggleHelpOverlay, f1.Action);

        // Escape closes open Help Overlay, Tab/Enter/Space pass through for dialog controls, and unrelated keys are swallowed
        KeyboardRouteResult esc = KeyboardInputRouter.RouteKeyDown(
            Key.Escape, KeyModifiers.None, isHelpOverlayOpen: true, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        Assert.Equal(KeyboardShortcutAction.ToggleHelpOverlay, esc.Action);

        KeyboardRouteResult swallowed = KeyboardInputRouter.RouteKeyDown(
            Key.W, KeyModifiers.None, isHelpOverlayOpen: true, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        Assert.Equal(KeyboardShortcutAction.None, swallowed.Action);
        Assert.True(swallowed.Handled);

        foreach (Key dialogKey in new[] { Key.Tab, Key.Enter, Key.Space })
        {
            KeyboardRouteResult passthrough = KeyboardInputRouter.RouteKeyDown(
                dialogKey, KeyModifiers.None, isHelpOverlayOpen: true, isTextInputFocused: false, isKeyboardPianoEnabled: true);
            Assert.Equal(KeyboardShortcutAction.None, passthrough.Action);
            Assert.False(passthrough.Handled);
        }
    }

    [Theory]
    [InlineData(Key.W, KeyboardShortcutAction.ToggleWaitMode, MidiKeyboardKey.W)]
    [InlineData(Key.R, KeyboardShortcutAction.Restart, MidiKeyboardKey.R)]
    [InlineData(Key.H, KeyboardShortcutAction.CycleHand, MidiKeyboardKey.H)]
    public void RouteKeyDown_CollidingWRHKeys_ArbitrateBetweenPcPianoAndShortcuts(
        Key key,
        KeyboardShortcutAction expectedShortcut,
        MidiKeyboardKey expectedPianoKey)
    {
        // PC Piano ON + unmodified -> plays piano key
        KeyboardRouteResult asPiano = KeyboardInputRouter.RouteKeyDown(
            key, KeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        Assert.Equal(KeyboardShortcutAction.PianoKey, asPiano.Action);
        Assert.Equal(expectedPianoKey, asPiano.PianoKey);

        // PC Piano ON + Ctrl -> ALWAYS triggers shortcut
        KeyboardRouteResult asCtrlShortcut = KeyboardInputRouter.RouteKeyDown(
            key, KeyModifiers.Control, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        Assert.Equal(expectedShortcut, asCtrlShortcut.Action);

        // PC Piano OFF + unmodified -> triggers shortcut directly
        KeyboardRouteResult asDirectShortcut = KeyboardInputRouter.RouteKeyDown(
            key, KeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: false);
        Assert.Equal(expectedShortcut, asDirectShortcut.Action);
    }

    [Theory]
    [InlineData(Key.Space, KeyModifiers.None, KeyboardShortcutAction.PlayPause)]
    [InlineData(Key.OemOpenBrackets, KeyModifiers.None, KeyboardShortcutAction.SetLoopStart)]
    [InlineData(Key.OemCloseBrackets, KeyModifiers.None, KeyboardShortcutAction.SetLoopEnd)]
    [InlineData(Key.OemPlus, KeyModifiers.None, KeyboardShortcutAction.TempoUp)]
    [InlineData(Key.Add, KeyModifiers.None, KeyboardShortcutAction.TempoUp)]
    [InlineData(Key.OemMinus, KeyModifiers.None, KeyboardShortcutAction.TempoDown)]
    [InlineData(Key.Subtract, KeyModifiers.None, KeyboardShortcutAction.TempoDown)]
    public void RouteKeyDown_NonCollidingR5Shortcuts_AlwaysActive(
        Key key,
        KeyModifiers modifiers,
        KeyboardShortcutAction expectedAction)
    {
        KeyboardRouteResult withPiano = KeyboardInputRouter.RouteKeyDown(
            key, modifiers, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        KeyboardRouteResult withoutPiano = KeyboardInputRouter.RouteKeyDown(
            key, modifiers, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: false);

        Assert.Equal(expectedAction, withPiano.Action);
        Assert.Equal(expectedAction, withoutPiano.Action);
    }

    [Fact]
    public void RouteKeyDown_And_RouteKeyUp_HandleSustainAndOctaveShift()
    {
        KeyboardRouteResult sustainDown = KeyboardInputRouter.RouteKeyDown(
            Key.Oem5, KeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        KeyboardRouteResult sustainUp = KeyboardInputRouter.RouteKeyUp(Key.Oem5, isTextInputFocused: false);
        KeyboardRouteResult octUp = KeyboardInputRouter.RouteKeyDown(
            Key.PageUp, KeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        KeyboardRouteResult octDown = KeyboardInputRouter.RouteKeyDown(
            Key.PageDown, KeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        KeyboardRouteResult keyUp = KeyboardInputRouter.RouteKeyUp(Key.W, isTextInputFocused: false);

        Assert.Equal(KeyboardShortcutAction.SustainHold, sustainDown.Action);
        Assert.Equal(KeyboardShortcutAction.SustainHold, sustainUp.Action);
        Assert.Equal(KeyboardShortcutAction.OctaveUp, octUp.Action);
        Assert.Equal(KeyboardShortcutAction.OctaveDown, octDown.Action);
        Assert.Equal(KeyboardShortcutAction.PianoKey, keyUp.Action);
        Assert.Equal(MidiKeyboardKey.W, keyUp.PianoKey);
    }

    [Theory]
    [InlineData(Key.W)]
    [InlineData(Key.R)]
    [InlineData(Key.H)]
    [InlineData(Key.OemQuestion)]
    [InlineData(Key.Oem5)]
    public void RouteKeyUp_WhenKeyboardPianoDisabled_ReturnsNoneAndUnhandled(Key key)
    {
        KeyboardRouteResult result = KeyboardInputRouter.RouteKeyUp(
            key,
            isTextInputFocused: false,
            isKeyboardPianoEnabled: false);

        Assert.Equal(KeyboardShortcutAction.None, result.Action);
        Assert.False(result.Handled);
        Assert.Null(result.PianoKey);
    }

    [Theory]
    [InlineData(Key.Q, KeyboardShortcutAction.PianoKey, MidiKeyboardKey.Q)]
    [InlineData(Key.W, KeyboardShortcutAction.PianoKey, MidiKeyboardKey.W)]
    [InlineData(Key.Oem5, KeyboardShortcutAction.SustainHold, null)]
    [InlineData(Key.Space, KeyboardShortcutAction.None, null)]
    public void RouteKeyUp_WhenTextInputFocused_ReturnsMatchedReleaseActionWithHandledFalse(
        Key key,
        KeyboardShortcutAction expectedAction,
        MidiKeyboardKey? expectedPianoKey)
    {
        KeyboardRouteResult result = KeyboardInputRouter.RouteKeyUp(
            key,
            isTextInputFocused: true,
            isKeyboardPianoEnabled: true);

        Assert.Equal(expectedAction, result.Action);
        Assert.Equal(expectedPianoKey, result.PianoKey);
        Assert.False(result.Handled);
    }

    [AvaloniaFact]
    public void IsTextInputFocused_RecognizesComboBoxItemOpenComboBoxAndVisualDescendants()
    {
        var closedCombo = new ComboBox { IsDropDownOpen = false };
        var openCombo = new ComboBox { IsDropDownOpen = true };
        var comboBoxItem = new ComboBoxItem();
        var itemChild = new TextBlock();
        comboBoxItem.Content = itemChild;

        var hostWindow = new Window
        {
            Content = new StackPanel
            {
                Children = { closedCombo, openCombo, comboBoxItem }
            }
        };
        hostWindow.Show();

        try
        {
            Assert.False(KeyboardInputRouter.IsTextInputFocused(closedCombo));
            Assert.True(KeyboardInputRouter.IsTextInputFocused(openCombo));
            Assert.True(KeyboardInputRouter.IsTextInputFocused(comboBoxItem));
            Assert.True(KeyboardInputRouter.IsTextInputFocused(itemChild));

            var textBox = new TextBox();
            Assert.True(KeyboardInputRouter.IsTextInputFocused(textBox));
            Assert.True(KeyboardInputRouter.IsTextInputFocused(new NumericUpDown()));
            Assert.False(KeyboardInputRouter.IsTextInputFocused(new Button()));
        }
        finally
        {
            hostWindow.Close();
        }
    }

    [Theory]
    // AZERTY: the US "Z" position types "W", "Q" types "A", "6" types "-", "M" types ",".
    [InlineData(Key.W, PhysicalKey.Z, MidiKeyboardKey.Z)]
    [InlineData(Key.A, PhysicalKey.Q, MidiKeyboardKey.Q)]
    [InlineData(Key.OemMinus, PhysicalKey.Digit6, MidiKeyboardKey.D6)]
    [InlineData(Key.OemComma, PhysicalKey.M, MidiKeyboardKey.M)]
    // QWERTZ: the US "Y" position types "Z" and the US "Z" position types "Y".
    [InlineData(Key.Z, PhysicalKey.Y, MidiKeyboardKey.Y)]
    [InlineData(Key.Y, PhysicalKey.Z, MidiKeyboardKey.Z)]
    // QWERTY: physical and logical agree.
    [InlineData(Key.Z, PhysicalKey.Z, MidiKeyboardKey.Z)]
    [InlineData(Key.OemQuestion, PhysicalKey.Slash, MidiKeyboardKey.Slash)]
    public void PcPiano_MapsByPhysicalPosition_OnAnyLayout(Key logical, PhysicalKey physical, MidiKeyboardKey expected)
    {
        KeyboardRouteResult down = KeyboardInputRouter.RouteKeyDown(
            logical, KeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false, physicalKey: physical);
        Assert.Equal(KeyboardShortcutAction.PianoKey, down.Action);
        Assert.Equal(expected, down.PianoKey);

        KeyboardRouteResult up = KeyboardInputRouter.RouteKeyUp(logical, isTextInputFocused: false, isKeyboardPianoEnabled: true, physicalKey: physical);
        Assert.Equal(KeyboardShortcutAction.PianoKey, up.Action);
        Assert.Equal(expected, up.PianoKey);
    }

    [Fact]
    public void PcPiano_PhysicalMapping_KeepsShortcutsForNonPianoKeys()
    {
        // AZERTY "=" sits on the physical Equal key, which is not a piano key: it still raises the tempo.
        KeyboardRouteResult tempo = KeyboardInputRouter.RouteKeyDown(
            Key.OemPlus, KeyModifiers.None, false, false, isKeyboardPianoEnabled: true, isPracticeActive: true,
            isCalibrationOpen: false, isPostRunSummaryOpen: false, physicalKey: PhysicalKey.Equal);
        Assert.Equal(KeyboardShortcutAction.TempoUp, tempo.Action);

        KeyboardRouteResult space = KeyboardInputRouter.RouteKeyDown(
            Key.Space, KeyModifiers.None, false, false, isKeyboardPianoEnabled: true, isPracticeActive: true,
            isCalibrationOpen: false, isPostRunSummaryOpen: false, physicalKey: PhysicalKey.Space);
        Assert.Equal(KeyboardShortcutAction.PlayPause, space.Action);

        // ISO keyboards: the key left of Z (IntlBackslash) also holds the virtual sustain pedal.
        KeyboardRouteResult sustain = KeyboardInputRouter.RouteKeyDown(
            Key.OemBackslash, KeyModifiers.None, false, false, isKeyboardPianoEnabled: true, isPracticeActive: true,
            isCalibrationOpen: false, isPostRunSummaryOpen: false, physicalKey: PhysicalKey.IntlBackslash);
        Assert.Equal(KeyboardShortcutAction.SustainHold, sustain.Action);

        // With PC Piano off, logical W still toggles Wait mode wherever it is on the keyboard.
        KeyboardRouteResult wait = KeyboardInputRouter.RouteKeyDown(
            Key.W, KeyModifiers.None, false, false, isKeyboardPianoEnabled: false, isPracticeActive: true,
            isCalibrationOpen: false, isPostRunSummaryOpen: false, physicalKey: PhysicalKey.Z);
        Assert.Equal(KeyboardShortcutAction.ToggleWaitMode, wait.Action);
    }
}
