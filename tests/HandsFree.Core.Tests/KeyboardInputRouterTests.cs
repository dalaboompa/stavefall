using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using HandsFree.App.Input;
using HandsFree.Midi.Devices;
using Xunit;

namespace HandsFree.Core.Tests;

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
}
