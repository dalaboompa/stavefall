using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Stavefall.App.Views;

/// <summary>Keyboard shortcuts, PC keyboard piano layout, and touch/pen gestures reference overlay.</summary>
public sealed partial class ShortcutsHelpOverlay : UserControl
{
    /// <summary>Initializes a new instance of <see cref="ShortcutsHelpOverlay"/>.</summary>
    public ShortcutsHelpOverlay()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (HelpOverlayCard.Shadow is ThemeShadow shadow && !shadow.Receivers.Contains(SmokeBackdropGrid))
        {
            shadow.Receivers.Add(SmokeBackdropGrid);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (HelpOverlayCard.Shadow is ThemeShadow shadow)
        {
            _ = shadow.Receivers.Remove(SmokeBackdropGrid);
        }
    }
}
