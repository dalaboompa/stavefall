using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Stavefall.App.Input;
using Windows.System;
using Windows.UI.Core;

namespace Stavefall.App.Platform;

/// <summary>Bridges WinUI 3 <see cref="KeyRoutedEventArgs"/> and focus targets into <see cref="KeyboardInputRouter"/>.</summary>
public static class WinUiKeyMapper
{
    /// <summary>Maps a WinUI <see cref="VirtualKey"/> to an <see cref="AppKey"/>.</summary>
    public static AppKey ToAppKey(VirtualKey key) => key switch
    {
        VirtualKey.Space => AppKey.Space,
        VirtualKey.Enter => AppKey.Enter,
        VirtualKey.Escape => AppKey.Escape,
        VirtualKey.Tab => AppKey.Tab,
        VirtualKey.F1 => AppKey.F1,
        VirtualKey.PageUp => AppKey.PageUp,
        VirtualKey.PageDown => AppKey.PageDown,
        VirtualKey.Up => AppKey.Up,
        VirtualKey.Down => AppKey.Down,
        VirtualKey.Left => AppKey.Left,
        VirtualKey.Right => AppKey.Right,
        VirtualKey.Home => AppKey.Home,
        VirtualKey.End => AppKey.End,
        VirtualKey.Add => AppKey.Add,
        VirtualKey.Subtract => AppKey.Subtract,
        (VirtualKey)0xBB => AppKey.OemPlus,          // VK_OEM_PLUS
        (VirtualKey)0xBD => AppKey.OemMinus,         // VK_OEM_MINUS
        (VirtualKey)0xDB => AppKey.OemOpenBrackets,  // VK_OEM_4 '['
        (VirtualKey)0xDD => AppKey.OemCloseBrackets, // VK_OEM_6 ']'
        (VirtualKey)0xBC => AppKey.OemComma,         // VK_OEM_COMMA ','
        (VirtualKey)0xBE => AppKey.OemPeriod,        // VK_OEM_PERIOD '.'
        (VirtualKey)0xBA => AppKey.OemSemicolon,     // VK_OEM_1 ';'
        (VirtualKey)0xBF => AppKey.OemQuestion,      // VK_OEM_2 '/'
        (VirtualKey)0xDC => AppKey.OemPipe,          // VK_OEM_5 '\'
        (VirtualKey)0xE2 => AppKey.OemBackslash,     // VK_OEM_102 ISO '\'
        VirtualKey.Number0 => AppKey.D0,
        VirtualKey.Number1 => AppKey.D1,
        VirtualKey.Number2 => AppKey.D2,
        VirtualKey.Number3 => AppKey.D3,
        VirtualKey.Number4 => AppKey.D4,
        VirtualKey.Number5 => AppKey.D5,
        VirtualKey.Number6 => AppKey.D6,
        VirtualKey.Number7 => AppKey.D7,
        VirtualKey.Number8 => AppKey.D8,
        VirtualKey.Number9 => AppKey.D9,
        >= VirtualKey.A and <= VirtualKey.Z => (AppKey)((int)AppKey.A + ((int)key - (int)VirtualKey.A)),
        _ => AppKey.None
    };

    /// <summary>Reads the current Ctrl/Alt/Shift modifier state on the WinUI UI thread.</summary>
    public static AppKeyModifiers ReadCurrentModifiers()
    {
        AppKeyModifiers mods = AppKeyModifiers.None;
        if (IsDown(VirtualKey.Control))
        {
            mods |= AppKeyModifiers.Control;
        }
        if (IsDown(VirtualKey.Menu))
        {
            mods |= AppKeyModifiers.Alt;
        }
        if (IsDown(VirtualKey.Shift))
        {
            mods |= AppKeyModifiers.Shift;
        }
        return mods;
    }

    /// <summary>Extracts the physical US-layout scan code from <paramref name="args"/>.</summary>
    public static AppPhysicalKey ToPhysicalKey(KeyRoutedEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return Win32ScanCodeMapper.FromScanCode(args.KeyStatus.ScanCode, args.KeyStatus.IsExtendedKey);
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="focusedElement"/> is a text box, number box, or open combo box.</summary>
    public static bool IsTextInputFocused(object? focusedElement)
    {
        for (DependencyObject? cur = focusedElement as DependencyObject; cur is not null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is TextBox or NumberBox or ComboBoxItem || cur is ComboBox { IsDropDownOpen: true })
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="focusedElement"/> is an interactive control whose Space/Enter
    /// activation must not be hijacked by global shortcuts (WCAG 2.1.1).
    /// </summary>
    public static bool IsInteractiveControlFocused(object? focusedElement)
    {
        for (DependencyObject? cur = focusedElement as DependencyObject; cur is not null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is CheckBox or ToggleButton or ToggleSwitch or RadioButton or Button or Slider or ComboBox or NavigationViewItem)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
}
