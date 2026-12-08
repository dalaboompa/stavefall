using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Stavefall.Core.Models;

namespace Stavefall.App.Localization;

/// <summary>Converts <see cref="PracticeHand"/> into localized hand labels.</summary>
public sealed class PracticeHandDisplayConverter : IValueConverter
{
    /// <summary>Formats a <see cref="PracticeHand"/> into localized user-facing text.</summary>
    public static string Format(PracticeHand hand) => hand switch
    {
        PracticeHand.Both => LocalizationService.GetString("PracticeHand_Both"),
        PracticeHand.Right => LocalizationService.GetString("PracticeHand_Right"),
        PracticeHand.Left => LocalizationService.GetString("PracticeHand_Left"),
        _ => hand.ToString()
    };

    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is PracticeHand hand ? Format(hand) : value?.ToString() ?? string.Empty;

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
}

/// <summary>Converts <see cref="HandAssignment"/> into localized track assignment labels.</summary>
public sealed class HandAssignmentDisplayConverter : IValueConverter
{
    /// <summary>Formats a <see cref="HandAssignment"/> into localized user-facing text.</summary>
    public static string Format(HandAssignment hand) => hand switch
    {
        HandAssignment.Right => LocalizationService.GetString("HandAssignment_Right"),
        HandAssignment.Left => LocalizationService.GetString("HandAssignment_Left"),
        HandAssignment.Ignored => LocalizationService.GetString("HandAssignment_Ignored"),
        _ => hand.ToString()
    };

    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is HandAssignment hand ? Format(hand) : value?.ToString() ?? string.Empty;

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
}

/// <summary>Converts theme option keys (<c>System</c>, <c>Light</c>, <c>Dark</c>) into localized display labels.</summary>
public sealed class ThemeDisplayConverter : IValueConverter
{
    /// <summary>Formats a theme key into localized user-facing text.</summary>
    public static string Format(string? themeKey) => themeKey switch
    {
        "System" => LocalizationService.GetString("Theme_System"),
        "Light" => LocalizationService.GetString("Theme_Light"),
        "Dark" => LocalizationService.GetString("Theme_Dark"),
        _ => themeKey ?? string.Empty
    };

    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is string themeKey ? Format(themeKey) : value?.ToString() ?? string.Empty;

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
}

/// <summary>Converts <see cref="PlayModeStartReadiness"/> into localized readiness mode labels.</summary>
public sealed class PlayModeStartReadinessDisplayConverter : IValueConverter
{
    /// <summary>Formats a <see cref="PlayModeStartReadiness"/> into localized user-facing text.</summary>
    public static string Format(PlayModeStartReadiness readiness) => readiness switch
    {
        PlayModeStartReadiness.Countdown => LocalizationService.GetString("PlayModeReadiness_Countdown"),
        PlayModeStartReadiness.WaitForFirstKey => LocalizationService.GetString("PlayModeReadiness_WaitForFirstKey"),
        _ => readiness.ToString()
    };

    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is PlayModeStartReadiness readiness ? Format(readiness) : value?.ToString() ?? string.Empty;

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
}

/// <summary>Converts <see cref="LibrarySortOrder"/> into localized sort option labels.</summary>
public sealed class LibrarySortOrderDisplayConverter : IValueConverter
{
    /// <summary>Formats a <see cref="LibrarySortOrder"/> into localized user-facing text.</summary>
    public static string Format(LibrarySortOrder sortOrder) => sortOrder switch
    {
        LibrarySortOrder.Default => LocalizationService.GetString("LibrarySort_Default"),
        LibrarySortOrder.TitleAscending => LocalizationService.GetString("LibrarySort_TitleAsc"),
        LibrarySortOrder.TitleDescending => LocalizationService.GetString("LibrarySort_TitleDesc"),
        LibrarySortOrder.RecentlyPracticed => LocalizationService.GetString("LibrarySort_RecentlyPracticed"),
        LibrarySortOrder.BestScoreDescending => LocalizationService.GetString("LibrarySort_BestScoreDesc"),
        LibrarySortOrder.DurationAscending => LocalizationService.GetString("LibrarySort_DurationAsc"),
        LibrarySortOrder.DurationDescending => LocalizationService.GetString("LibrarySort_DurationDesc"),
        LibrarySortOrder.RecentlyAdded => LocalizationService.GetString("LibrarySort_RecentlyAdded"),
        _ => sortOrder.ToString()
    };

    /// <inheritdoc />
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is LibrarySortOrder sortOrder ? Format(sortOrder) : value?.ToString() ?? string.Empty;

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
}
