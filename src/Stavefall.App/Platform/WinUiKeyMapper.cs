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
        >= VirtualKey.Number0 and <= VirtualKey.Number9 => (AppKey)((int)AppKey.D0 + ((int)key - (int)VirtualKey.Number0)),
        >= VirtualKey.A and <= VirtualKey.Z => (AppKey)((int)AppKey.A + ((int)key - (int)VirtualKey.A)),
        _ => AppKey.None
    };

    /// <summary>Reads the current Ctrl/Alt/Shift modifier state on the WinUI UI thread.</summary>
    public static AppKeyModifiers ReadCurrentModifiers() =>
        (IsDown(VirtualKey.Control) ? AppKeyModifiers.Control : AppKeyModifiers.None)
        | (IsDown(VirtualKey.Menu) ? AppKeyModifiers.Alt : AppKeyModifiers.None)
        | (IsDown(VirtualKey.Shift) ? AppKeyModifiers.Shift : AppKeyModifiers.None);

    /// <summary>Extracts the physical US-layout scan code from <paramref name="args"/>.</summary>
    public static AppPhysicalKey ToPhysicalKey(KeyRoutedEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return Win32ScanCodeMapper.FromScanCode(args.KeyStatus.ScanCode, args.KeyStatus.IsExtendedKey);
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="focusedElement"/> is a text box, number box, or open combo box.</summary>
    public static bool IsTextInputFocused(object? focusedElement) =>
        HasAncestor(focusedElement, static cur => cur is TextBox or NumberBox or ComboBoxItem || cur is ComboBox { IsDropDownOpen: true });

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="focusedElement"/> is an interactive control whose Space/Enter
    /// activation must not be hijacked by global shortcuts (WCAG 2.1.1).
    /// </summary>
    public static bool IsInteractiveControlFocused(object? focusedElement) =>
        HasAncestor(focusedElement, static cur => cur is ButtonBase or ToggleSwitch or Slider or ComboBox or NavigationViewItem or SplitButton or Expander);

    /// <summary>Returns <see langword="true"/> when <paramref name="focusedElement"/> is a <see cref="Slider"/> (so PageUp/PageDown step the slider).</summary>
    public static bool IsSliderFocused(object? focusedElement) =>
        HasAncestor(focusedElement, static cur => cur is Slider);

    private static bool HasAncestor(object? focusedElement, Func<DependencyObject, bool> predicate)
    {
        for (DependencyObject? cur = focusedElement as DependencyObject; cur is not null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (predicate(cur))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
}
