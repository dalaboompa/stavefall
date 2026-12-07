using Stavefall.App.Input;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

public class KeyboardInputRouterTests
{
    [Fact]
    public void RouteKeyDown_TextInputFocused_SuppressesShortcutsAndPianoKeys()
    {
        KeyboardRouteResult space = KeyboardInputRouter.RouteKeyDown(
            AppKey.Space, AppKeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: true, isKeyboardPianoEnabled: true);
        KeyboardRouteResult piano = KeyboardInputRouter.RouteKeyDown(
            AppKey.Z, AppKeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: true, isKeyboardPianoEnabled: true);

        Assert.Equal(KeyboardShortcutAction.None, space.Action);
        Assert.False(space.Handled);
        Assert.Equal(KeyboardShortcutAction.None, piano.Action);
        Assert.False(piano.Handled);
    }

    [Fact]
    public void RouteKeyDown_InteractiveControlFocused_DoesNotHijackSpaceForPlayPause_Wcag211()
    {
        // WCAG 2.1.1: when a CheckBox/Button/ToggleSwitch has keyboard focus, Space must activate the control, not trigger Play/Pause.
        KeyboardRouteResult spaceOnButton = KeyboardInputRouter.RouteKeyDown(
            AppKey.Space, AppKeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false,
            physicalKey: AppPhysicalKey.Space, isInteractiveControlFocused: true);

        Assert.Equal(KeyboardShortcutAction.None, spaceOnButton.Action);
        Assert.False(spaceOnButton.Handled);

        // When no interactive control has focus, Space toggles Play/Pause as expected.
        KeyboardRouteResult spaceOnStage = KeyboardInputRouter.RouteKeyDown(
            AppKey.Space, AppKeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false,
            physicalKey: AppPhysicalKey.Space, isInteractiveControlFocused: false);

        Assert.Equal(KeyboardShortcutAction.PlayPause, spaceOnStage.Action);
        Assert.True(spaceOnStage.Handled);
    }

    [Fact]
    public void RouteKeyDown_CalibrationModal_AllowsEscapeAndF1EvenWhenBpmNumberBoxFocused_AndProtectsFocusedButtons()
    {
        KeyboardRouteResult escInNumberBox = KeyboardInputRouter.RouteKeyDown(
            AppKey.Escape, AppKeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: true, isKeyboardPianoEnabled: true,
            isPracticeActive: false, isCalibrationOpen: true, isPostRunSummaryOpen: false);
        Assert.Equal(KeyboardShortcutAction.DismissModal, escInNumberBox.Action);
        Assert.True(escInNumberBox.Handled);

        KeyboardRouteResult f1InNumberBox = KeyboardInputRouter.RouteKeyDown(
            AppKey.F1, AppKeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: true, isKeyboardPianoEnabled: true,
            isPracticeActive: false, isCalibrationOpen: true, isPostRunSummaryOpen: false);
        Assert.Equal(KeyboardShortcutAction.ToggleHelpOverlay, f1InNumberBox.Action);
        Assert.True(f1InNumberBox.Handled);

        // Space/Enter on a focused button inside CalibrationDialog passes through to click the button instead of hijacking tap.
        KeyboardRouteResult enterOnButton = KeyboardInputRouter.RouteKeyDown(
            AppKey.Enter, AppKeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: false, isCalibrationOpen: true, isPostRunSummaryOpen: false,
            isInteractiveControlFocused: true);
        Assert.Equal(KeyboardShortcutAction.None, enterOnButton.Action);
        Assert.False(enterOnButton.Handled);

        // Unfocused Space during calibration routes to CalibrationTap.
        KeyboardRouteResult tapSpace = KeyboardInputRouter.RouteKeyDown(
            AppKey.Space, AppKeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: false, isCalibrationOpen: true, isPostRunSummaryOpen: false,
            isInteractiveControlFocused: false);
        Assert.Equal(KeyboardShortcutAction.CalibrationTap, tapSpace.Action);
        Assert.True(tapSpace.Handled);
    }

    [Fact]
    public void RouteKeyDown_HelpOverlayShortcutsCheckedBeforePianoSlash_AndAllowsScrollKeys()
    {
        KeyboardRouteResult slashAsPiano = KeyboardInputRouter.RouteKeyDown(
            AppKey.OemQuestion, AppKeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        Assert.Equal(KeyboardShortcutAction.PianoKey, slashAsPiano.Action);
        Assert.Equal(MidiKeyboardKey.Slash, slashAsPiano.PianoKey);

        KeyboardRouteResult questionMark = KeyboardInputRouter.RouteKeyDown(
            AppKey.OemQuestion, AppKeyModifiers.Shift, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        Assert.Equal(KeyboardShortcutAction.ToggleHelpOverlay, questionMark.Action);

        KeyboardRouteResult f1 = KeyboardInputRouter.RouteKeyDown(
            AppKey.F1, AppKeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        Assert.Equal(KeyboardShortcutAction.ToggleHelpOverlay, f1.Action);

        KeyboardRouteResult esc = KeyboardInputRouter.RouteKeyDown(
            AppKey.Escape, AppKeyModifiers.None, isHelpOverlayOpen: true, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        Assert.Equal(KeyboardShortcutAction.ToggleHelpOverlay, esc.Action);

        KeyboardRouteResult swallowed = KeyboardInputRouter.RouteKeyDown(
            AppKey.W, AppKeyModifiers.None, isHelpOverlayOpen: true, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        Assert.Equal(KeyboardShortcutAction.None, swallowed.Action);
        Assert.True(swallowed.Handled);

        foreach (AppKey dialogKey in new[] { AppKey.Tab, AppKey.Enter, AppKey.Space, AppKey.Up, AppKey.Down, AppKey.PageUp, AppKey.PageDown, AppKey.Home, AppKey.End })
        {
            KeyboardRouteResult passthrough = KeyboardInputRouter.RouteKeyDown(
                dialogKey, AppKeyModifiers.None, isHelpOverlayOpen: true, isTextInputFocused: false, isKeyboardPianoEnabled: true);
            Assert.Equal(KeyboardShortcutAction.None, passthrough.Action);
            Assert.False(passthrough.Handled);
        }
    }

    [Theory]
    [InlineData(AppKey.W, KeyboardShortcutAction.ToggleWaitMode, MidiKeyboardKey.W)]
    [InlineData(AppKey.R, KeyboardShortcutAction.Restart, MidiKeyboardKey.R)]
    [InlineData(AppKey.H, KeyboardShortcutAction.CycleHand, MidiKeyboardKey.H)]
    public void RouteKeyDown_CollidingWRHKeys_ArbitrateBetweenPcPianoAndShortcuts(
        AppKey key,
        KeyboardShortcutAction expectedShortcut,
        MidiKeyboardKey expectedPianoKey)
    {
        KeyboardRouteResult asPiano = KeyboardInputRouter.RouteKeyDown(
            key, AppKeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        Assert.Equal(KeyboardShortcutAction.PianoKey, asPiano.Action);
        Assert.Equal(expectedPianoKey, asPiano.PianoKey);

        KeyboardRouteResult asCtrlShortcut = KeyboardInputRouter.RouteKeyDown(
            key, AppKeyModifiers.Control, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        Assert.Equal(expectedShortcut, asCtrlShortcut.Action);

        KeyboardRouteResult asDirectShortcut = KeyboardInputRouter.RouteKeyDown(
            key, AppKeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: false);
        Assert.Equal(expectedShortcut, asDirectShortcut.Action);
    }

    [Theory]
    [InlineData(AppKey.Space, AppKeyModifiers.None, KeyboardShortcutAction.PlayPause)]
    [InlineData(AppKey.OemOpenBrackets, AppKeyModifiers.None, KeyboardShortcutAction.SetLoopStart)]
    [InlineData(AppKey.OemCloseBrackets, AppKeyModifiers.None, KeyboardShortcutAction.SetLoopEnd)]
    [InlineData(AppKey.OemPlus, AppKeyModifiers.None, KeyboardShortcutAction.TempoUp)]
    [InlineData(AppKey.Add, AppKeyModifiers.None, KeyboardShortcutAction.TempoUp)]
    [InlineData(AppKey.OemMinus, AppKeyModifiers.None, KeyboardShortcutAction.TempoDown)]
    [InlineData(AppKey.Subtract, AppKeyModifiers.None, KeyboardShortcutAction.TempoDown)]
    public void RouteKeyDown_NonCollidingR5Shortcuts_AlwaysActive(
        AppKey key,
        AppKeyModifiers modifiers,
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
            AppKey.OemPipe, AppKeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        KeyboardRouteResult sustainUp = KeyboardInputRouter.RouteKeyUp(AppKey.OemPipe, isTextInputFocused: false);
        KeyboardRouteResult octUp = KeyboardInputRouter.RouteKeyDown(
            AppKey.PageUp, AppKeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        KeyboardRouteResult octDown = KeyboardInputRouter.RouteKeyDown(
            AppKey.PageDown, AppKeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true);
        KeyboardRouteResult keyUp = KeyboardInputRouter.RouteKeyUp(AppKey.W, isTextInputFocused: false);

        Assert.Equal(KeyboardShortcutAction.SustainHold, sustainDown.Action);
        Assert.Equal(KeyboardShortcutAction.SustainHold, sustainUp.Action);
        Assert.Equal(KeyboardShortcutAction.OctaveUp, octUp.Action);
        Assert.Equal(KeyboardShortcutAction.OctaveDown, octDown.Action);
        Assert.Equal(KeyboardShortcutAction.PianoKey, keyUp.Action);
        Assert.Equal(MidiKeyboardKey.W, keyUp.PianoKey);
    }

    [Theory]
    [InlineData(AppKey.W)]
    [InlineData(AppKey.R)]
    [InlineData(AppKey.H)]
    [InlineData(AppKey.OemQuestion)]
    [InlineData(AppKey.OemPipe)]
    public void RouteKeyUp_WhenKeyboardPianoDisabled_ReturnsNoneAndUnhandled(AppKey key)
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
    [InlineData(AppKey.Q, KeyboardShortcutAction.PianoKey, MidiKeyboardKey.Q)]
    [InlineData(AppKey.W, KeyboardShortcutAction.PianoKey, MidiKeyboardKey.W)]
    [InlineData(AppKey.OemPipe, KeyboardShortcutAction.SustainHold, null)]
    [InlineData(AppKey.Space, KeyboardShortcutAction.None, null)]
    public void RouteKeyUp_WhenTextInputFocused_ReturnsMatchedReleaseActionWithHandledFalse(
        AppKey key,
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

    [Theory]
    // AZERTY: the US "Z" position types "W", "Q" types "A", "6" types "-", "M" types ",".
    [InlineData(AppKey.W, AppPhysicalKey.Z, MidiKeyboardKey.Z)]
    [InlineData(AppKey.A, AppPhysicalKey.Q, MidiKeyboardKey.Q)]
    [InlineData(AppKey.OemMinus, AppPhysicalKey.Digit6, MidiKeyboardKey.D6)]
    [InlineData(AppKey.OemComma, AppPhysicalKey.M, MidiKeyboardKey.M)]
    // QWERTZ: the US "Y" position types "Z" and the US "Z" position types "Y".
    [InlineData(AppKey.Z, AppPhysicalKey.Y, MidiKeyboardKey.Y)]
    [InlineData(AppKey.Y, AppPhysicalKey.Z, MidiKeyboardKey.Z)]
    // QWERTY: physical and logical agree.
    [InlineData(AppKey.Z, AppPhysicalKey.Z, MidiKeyboardKey.Z)]
    [InlineData(AppKey.OemQuestion, AppPhysicalKey.Slash, MidiKeyboardKey.Slash)]
    public void PcPiano_MapsByPhysicalPosition_OnAnyLayout(AppKey logical, AppPhysicalKey physical, MidiKeyboardKey expected)
    {
        KeyboardRouteResult down = KeyboardInputRouter.RouteKeyDown(
            logical, AppKeyModifiers.None, isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false, physicalKey: physical);
        Assert.Equal(KeyboardShortcutAction.PianoKey, down.Action);
        Assert.Equal(expected, down.PianoKey);

        KeyboardRouteResult up = KeyboardInputRouter.RouteKeyUp(logical, isTextInputFocused: false, isKeyboardPianoEnabled: true, physicalKey: physical);
        Assert.Equal(KeyboardShortcutAction.PianoKey, up.Action);
        Assert.Equal(expected, up.PianoKey);
    }

    [Theory]
    [InlineData(0x2Cu, false, AppPhysicalKey.Z)]
    [InlineData(0x10u, false, AppPhysicalKey.Q)]
    [InlineData(0x15u, false, AppPhysicalKey.Y)]
    [InlineData(0x07u, false, AppPhysicalKey.Digit6)]
    [InlineData(0x32u, false, AppPhysicalKey.M)]
    [InlineData(0x56u, false, AppPhysicalKey.IntlBackslash)]
    [InlineData(0x39u, false, AppPhysicalKey.Space)]
    [InlineData(0x0Du, false, AppPhysicalKey.Equal)]
    public void Win32ScanCodeMapper_MapsHardwareScanCodesDeterministically(uint scanCode, bool isExtended, AppPhysicalKey expected)
    {
        Assert.Equal(expected, Win32ScanCodeMapper.FromScanCode(scanCode, isExtended));
    }

    [Fact]
    public void PcPiano_PhysicalMapping_KeepsShortcutsForNonPianoKeys()
    {
        KeyboardRouteResult tempo = KeyboardInputRouter.RouteKeyDown(
            AppKey.OemPlus, AppKeyModifiers.None, false, false, isKeyboardPianoEnabled: true, isPracticeActive: true,
            isCalibrationOpen: false, isPostRunSummaryOpen: false, physicalKey: AppPhysicalKey.Equal);
        Assert.Equal(KeyboardShortcutAction.TempoUp, tempo.Action);

        KeyboardRouteResult space = KeyboardInputRouter.RouteKeyDown(
            AppKey.Space, AppKeyModifiers.None, false, false, isKeyboardPianoEnabled: true, isPracticeActive: true,
            isCalibrationOpen: false, isPostRunSummaryOpen: false, physicalKey: AppPhysicalKey.Space);
        Assert.Equal(KeyboardShortcutAction.PlayPause, space.Action);

        KeyboardRouteResult sustain = KeyboardInputRouter.RouteKeyDown(
            AppKey.OemBackslash, AppKeyModifiers.None, false, false, isKeyboardPianoEnabled: true, isPracticeActive: true,
            isCalibrationOpen: false, isPostRunSummaryOpen: false, physicalKey: AppPhysicalKey.IntlBackslash);
        Assert.Equal(KeyboardShortcutAction.SustainHold, sustain.Action);

        KeyboardRouteResult wait = KeyboardInputRouter.RouteKeyDown(
            AppKey.W, AppKeyModifiers.None, false, false, isKeyboardPianoEnabled: false, isPracticeActive: true,
            isCalibrationOpen: false, isPostRunSummaryOpen: false, physicalKey: AppPhysicalKey.Z);
        Assert.Equal(KeyboardShortcutAction.ToggleWaitMode, wait.Action);
    }
}
