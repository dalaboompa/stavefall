using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Stavefall.App.Localization;
using Stavefall.App.ViewModels;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Windows.UI;

namespace Stavefall.App.Converters;

/// <summary>Converts <see cref="bool"/> to <see cref="Visibility"/>.</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    /// <summary>Gets or sets a value indicating whether to invert the boolean before mapping to <see cref="Visibility"/>.</summary>
    public bool Invert
    {
        get; set;
    }

    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        bool flag = value is bool b && b;
        if (Invert)
        {
            flag = !flag;
        }
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        bool visible = value is Visibility v && v == Visibility.Visible;
        return Invert ? !visible : visible;
    }
}

/// <summary>Negates a <see cref="bool"/> value for XAML bindings.</summary>
public sealed class BoolNegationConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language) => value is bool b ? !b : true;

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language) => value is bool b ? !b : false;
}

/// <summary>Converts a <c>#RRGGBB</c>/<c>#AARRGGBB</c> string or packed <c>uint</c> ARGB value to a cached WinUI <see cref="SolidColorBrush"/>.</summary>
public sealed class ArgbToBrushConverter : IValueConverter
{
    private const int MaxCacheEntries = 256;

    [ThreadStatic]
    private static Dictionary<uint, SolidColorBrush>? s_brushCache;

    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        uint argb = value switch
        {
            uint u => u,
            string hex => HexColorParser.ParseOrDefault(hex),
            _ => 0xFF2563EBu
        };

        Dictionary<uint, SolidColorBrush> cache = s_brushCache ??= new Dictionary<uint, SolidColorBrush>(16);
        if (cache.TryGetValue(argb, out SolidColorBrush? cached))
        {
            return cached;
        }
        if (cache.Count >= MaxCacheEntries)
        {
            cache.Clear();
        }

        var brush = new SolidColorBrush(Color.FromArgb(
            (byte)((argb >> 24) & 0xFF),
            (byte)((argb >> 16) & 0xFF),
            (byte)((argb >> 8) & 0xFF),
            (byte)(argb & 0xFF)));
        cache[argb] = brush;
        return brush;
    }

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
}

/// <summary>Converts <see cref="MidiOutputMode"/> into human-friendly Fluent 2 labels instead of raw enum names.</summary>
public sealed class OutputModeDisplayConverter : IValueConverter
{
    /// <summary>Formats a <see cref="MidiOutputMode"/> into user-facing text.</summary>
    public static string Format(MidiOutputMode mode) => mode switch
    {
        MidiOutputMode.BuiltInPiano => LocalizationService.GetString("OutputMode_BuiltInPiano"),
        MidiOutputMode.PianoMidiOut => LocalizationService.GetString("OutputMode_PianoMidiOut"),
        MidiOutputMode.GsWavetableSynth => LocalizationService.GetString("OutputMode_GsWavetableSynth"),
        MidiOutputMode.None => LocalizationService.GetString("OutputMode_None"),
        _ => mode.ToString()
    };

    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is MidiOutputMode mode ? Format(mode) : value?.ToString() ?? string.Empty;

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
}

/// <summary>Converts <see cref="PracticeMode"/> into clean spaced labels (<c>Play Along</c>, <c>Wait</c>, <c>Listen</c>).</summary>
public sealed class PracticeModeDisplayConverter : IValueConverter
{
    /// <summary>Formats a <see cref="PracticeMode"/> into user-facing text.</summary>
    public static string Format(PracticeMode mode) => mode switch
    {
        PracticeMode.PlayAlong => LocalizationService.GetString("PracticeMode_PlayAlong"),
        PracticeMode.Wait => LocalizationService.GetString("PracticeMode_Wait"),
        PracticeMode.Listen => LocalizationService.GetString("PracticeMode_Listen"),
        _ => mode.ToString()
    };

    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is PracticeMode mode ? Format(mode) : value?.ToString() ?? string.Empty;

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
}

/// <summary>Converts nullable <see cref="decimal"/> ViewModel properties to and from WinUI <c>NumberBox.Value</c> (<see cref="double"/>).</summary>
public sealed class DecimalToDoubleConverter : IValueConverter
{
    private const double MaxSafeDecimalDouble = 79_228_162_514_264_337_593_543_950_335.0;

    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is decimal d ? (double)d : double.NaN;

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        value is double d && double.IsFinite(d) && Math.Abs(d) <= MaxSafeDecimalDouble
            ? (decimal?)Math.Round(d, 4)
            : null!;
}

/// <summary>Converts <see cref="int"/> (or <see cref="double"/>) ViewModel properties to and from WinUI <c>Slider.Value</c> (<see cref="double"/>).</summary>
public sealed class IntToDoubleConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value switch
        {
            int i => (double)i,
            double d when double.IsFinite(d) => d,
            _ => 0.0
        };

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        if (value is not double d || !double.IsFinite(d))
        {
            if (targetType == typeof(double))
            {
                return 0.0;
            }
            return 0;
        }
        if (targetType == typeof(double))
        {
            return d;
        }
        return (int)Math.Round(d);
    }
}

/// <summary>Converts non-empty strings to <see cref="Visibility.Visible"/> and blank strings to <see cref="Visibility.Collapsed"/>.</summary>
public sealed class StringNotEmptyToVisibilityConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is string s && !string.IsNullOrWhiteSpace(s) ? Visibility.Visible : Visibility.Collapsed;

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
}
