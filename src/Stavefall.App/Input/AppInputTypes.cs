namespace Stavefall.App.Input;

/// <summary>UI-framework-independent logical keyboard key codes used by <see cref="KeyboardInputRouter"/> and ViewModels.</summary>
public enum AppKey
{
    /// <summary>No key or unmapped key.</summary>
    None = 0,
    /// <summary>Spacebar.</summary>
    Space,
    /// <summary>Enter / Return.</summary>
    Enter,
    /// <summary>Escape.</summary>
    Escape,
    /// <summary>Tab.</summary>
    Tab,
    /// <summary>F1 help key.</summary>
    F1,
    /// <summary>Page Up.</summary>
    PageUp,
    /// <summary>Page Down.</summary>
    PageDown,
    /// <summary>Up arrow.</summary>
    Up,
    /// <summary>Down arrow.</summary>
    Down,
    /// <summary>Left arrow.</summary>
    Left,
    /// <summary>Right arrow.</summary>
    Right,
    /// <summary>Home key.</summary>
    Home,
    /// <summary>End key.</summary>
    End,
    /// <summary>Numpad Add (+).</summary>
    Add,
    /// <summary>Numpad Subtract (-).</summary>
    Subtract,
    /// <summary>OEM Plus (= / +).</summary>
    OemPlus,
    /// <summary>OEM Minus (- / _).</summary>
    OemMinus,
    /// <summary>OEM Open Brackets ([).</summary>
    OemOpenBrackets,
    /// <summary>OEM Close Brackets (]).</summary>
    OemCloseBrackets,
    /// <summary>OEM Comma (,).</summary>
    OemComma,
    /// <summary>OEM Period (.).</summary>
    OemPeriod,
    /// <summary>OEM Semicolon (; / OEM1).</summary>
    OemSemicolon,
    /// <summary>OEM Question (/ / ? / OEM2).</summary>
    OemQuestion,
    /// <summary>OEM Pipe / Backslash (\ / | / OEM5).</summary>
    OemPipe,
    /// <summary>OEM 102 / ISO Backslash.</summary>
    OemBackslash,
    /// <summary>Digit 0.</summary>
    D0,
    /// <summary>Digit 1.</summary>
    D1,
    /// <summary>Digit 2.</summary>
    D2,
    /// <summary>Digit 3.</summary>
    D3,
    /// <summary>Digit 4.</summary>
    D4,
    /// <summary>Digit 5.</summary>
    D5,
    /// <summary>Digit 6.</summary>
    D6,
    /// <summary>Digit 7.</summary>
    D7,
    /// <summary>Digit 8.</summary>
    D8,
    /// <summary>Digit 9.</summary>
    D9,
    /// <summary>Letter A.</summary>
    A,
    /// <summary>Letter B.</summary>
    B,
    /// <summary>Letter C.</summary>
    C,
    /// <summary>Letter D.</summary>
    D,
    /// <summary>Letter E.</summary>
    E,
    /// <summary>Letter F.</summary>
    F,
    /// <summary>Letter G.</summary>
    G,
    /// <summary>Letter H.</summary>
    H,
    /// <summary>Letter I.</summary>
    I,
    /// <summary>Letter J.</summary>
    J,
    /// <summary>Letter K.</summary>
    K,
    /// <summary>Letter L.</summary>
    L,
    /// <summary>Letter M.</summary>
    M,
    /// <summary>Letter N.</summary>
    N,
    /// <summary>Letter O.</summary>
    O,
    /// <summary>Letter P.</summary>
    P,
    /// <summary>Letter Q.</summary>
    Q,
    /// <summary>Letter R.</summary>
    R,
    /// <summary>Letter S.</summary>
    S,
    /// <summary>Letter T.</summary>
    T,
    /// <summary>Letter U.</summary>
    U,
    /// <summary>Letter V.</summary>
    V,
    /// <summary>Letter W.</summary>
    W,
    /// <summary>Letter X.</summary>
    X,
    /// <summary>Letter Y.</summary>
    Y,
    /// <summary>Letter Z.</summary>
    Z
}

/// <summary>UI-framework-independent modifier key flags.</summary>
[Flags]
public enum AppKeyModifiers
{
    /// <summary>No modifiers pressed.</summary>
    None = 0,
    /// <summary>Control key pressed.</summary>
    Control = 1,
    /// <summary>Alt / Menu key pressed.</summary>
    Alt = 2,
    /// <summary>Shift key pressed.</summary>
    Shift = 4
}

/// <summary>
/// Physical keyboard scan-code positions named after US ANSI layout so PC Piano keeps the same physical key geometry
/// across QWERTY, AZERTY, QWERTZ, and ISO international keyboards.
/// </summary>
public enum AppPhysicalKey
{
    /// <summary>No physical scan code provided.</summary>
    None = 0,
    /// <summary>Physical Space key (scan code 0x39).</summary>
    Space,
    /// <summary>Physical Equal key (scan code 0x0D).</summary>
    Equal,
    /// <summary>Physical Backslash key (scan code 0x2B).</summary>
    Backslash,
    /// <summary>Physical ISO IntlBackslash key left of Z (scan code 0x56).</summary>
    IntlBackslash,
    /// <summary>Physical Z key (scan code 0x2C).</summary>
    Z,
    /// <summary>Physical S key (scan code 0x1F).</summary>
    S,
    /// <summary>Physical X key (scan code 0x2D).</summary>
    X,
    /// <summary>Physical D key (scan code 0x20).</summary>
    D,
    /// <summary>Physical C key (scan code 0x2E).</summary>
    C,
    /// <summary>Physical V key (scan code 0x2F).</summary>
    V,
    /// <summary>Physical G key (scan code 0x22).</summary>
    G,
    /// <summary>Physical B key (scan code 0x30).</summary>
    B,
    /// <summary>Physical H key (scan code 0x23).</summary>
    H,
    /// <summary>Physical N key (scan code 0x31).</summary>
    N,
    /// <summary>Physical J key (scan code 0x24).</summary>
    J,
    /// <summary>Physical M key (scan code 0x32).</summary>
    M,
    /// <summary>Physical Comma key (scan code 0x33).</summary>
    Comma,
    /// <summary>Physical L key (scan code 0x26).</summary>
    L,
    /// <summary>Physical Period key (scan code 0x34).</summary>
    Period,
    /// <summary>Physical Semicolon key (scan code 0x27).</summary>
    Semicolon,
    /// <summary>Physical Slash key (scan code 0x35, non-extended).</summary>
    Slash,
    /// <summary>Physical Q key (scan code 0x10).</summary>
    Q,
    /// <summary>Physical Digit 2 key (scan code 0x03).</summary>
    Digit2,
    /// <summary>Physical W key (scan code 0x11).</summary>
    W,
    /// <summary>Physical Digit 3 key (scan code 0x04).</summary>
    Digit3,
    /// <summary>Physical E key (scan code 0x12).</summary>
    E,
    /// <summary>Physical R key (scan code 0x13).</summary>
    R,
    /// <summary>Physical Digit 5 key (scan code 0x06).</summary>
    Digit5,
    /// <summary>Physical T key (scan code 0x14).</summary>
    T,
    /// <summary>Physical Digit 6 key (scan code 0x07).</summary>
    Digit6,
    /// <summary>Physical Y key (scan code 0x15).</summary>
    Y,
    /// <summary>Physical Digit 7 key (scan code 0x08).</summary>
    Digit7,
    /// <summary>Physical U key (scan code 0x16).</summary>
    U,
    /// <summary>Physical I key (scan code 0x17).</summary>
    I,
    /// <summary>Physical Digit 9 key (scan code 0x0A).</summary>
    Digit9,
    /// <summary>Physical O key (scan code 0x18).</summary>
    O,
    /// <summary>Physical Digit 0 key (scan code 0x0B).</summary>
    Digit0,
    /// <summary>Physical P key (scan code 0x19).</summary>
    P
}

/// <summary>Maps Windows hardware scan codes (Set 1 / <c>KeyRoutedEventArgs.KeyStatus.ScanCode</c>) to <see cref="AppPhysicalKey"/>.</summary>
public static class Win32ScanCodeMapper
{
    /// <summary>Converts a Win32 XT Set-1 hardware scan code into an <see cref="AppPhysicalKey"/>.</summary>
    public static AppPhysicalKey FromScanCode(uint scanCode, bool isExtendedKey)
    {
        if (isExtendedKey)
        {
            return AppPhysicalKey.None;
        }
        return scanCode switch
        {
            0x03 => AppPhysicalKey.Digit2,
            0x04 => AppPhysicalKey.Digit3,
            0x06 => AppPhysicalKey.Digit5,
            0x07 => AppPhysicalKey.Digit6,
            0x08 => AppPhysicalKey.Digit7,
            0x0A => AppPhysicalKey.Digit9,
            0x0B => AppPhysicalKey.Digit0,
            0x0D => AppPhysicalKey.Equal,
            0x10 => AppPhysicalKey.Q,
            0x11 => AppPhysicalKey.W,
            0x12 => AppPhysicalKey.E,
            0x13 => AppPhysicalKey.R,
            0x14 => AppPhysicalKey.T,
            0x15 => AppPhysicalKey.Y,
            0x16 => AppPhysicalKey.U,
            0x17 => AppPhysicalKey.I,
            0x18 => AppPhysicalKey.O,
            0x19 => AppPhysicalKey.P,
            0x1F => AppPhysicalKey.S,
            0x20 => AppPhysicalKey.D,
            0x22 => AppPhysicalKey.G,
            0x23 => AppPhysicalKey.H,
            0x24 => AppPhysicalKey.J,
            0x26 => AppPhysicalKey.L,
            0x27 => AppPhysicalKey.Semicolon,
            0x2B => AppPhysicalKey.Backslash,
            0x2C => AppPhysicalKey.Z,
            0x2D => AppPhysicalKey.X,
            0x2E => AppPhysicalKey.C,
            0x2F => AppPhysicalKey.V,
            0x30 => AppPhysicalKey.B,
            0x31 => AppPhysicalKey.N,
            0x32 => AppPhysicalKey.M,
            0x33 => AppPhysicalKey.Comma,
            0x34 => AppPhysicalKey.Period,
            0x35 => AppPhysicalKey.Slash,
            0x39 => AppPhysicalKey.Space,
            0x56 => AppPhysicalKey.IntlBackslash,
            _ => AppPhysicalKey.None
        };
    }
}
