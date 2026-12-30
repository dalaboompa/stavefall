using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace Stavefall.App.Controls;

/// <summary>Reusable Fluent 2 responsive settings card pairing a leading glyph, header, description, and trailing action content.</summary>
[ContentProperty(Name = nameof(ActionContent))]
public sealed partial class SettingsCard : UserControl
{
    /// <summary>Identifies the <see cref="IconGlyph"/> dependency property.</summary>
    public static readonly DependencyProperty IconGlyphProperty = DependencyProperty.Register(nameof(IconGlyph), typeof(string), typeof(SettingsCard), new PropertyMetadata(string.Empty));
    /// <summary>Identifies the <see cref="Header"/> dependency property.</summary>
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(nameof(Header), typeof(string), typeof(SettingsCard), new PropertyMetadata(string.Empty));
    /// <summary>Identifies the <see cref="Description"/> dependency property.</summary>
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(nameof(Description), typeof(string), typeof(SettingsCard), new PropertyMetadata(string.Empty));
    /// <summary>Identifies the <see cref="DescriptionContent"/> dependency property.</summary>
    public static readonly DependencyProperty DescriptionContentProperty = DependencyProperty.Register(nameof(DescriptionContent), typeof(object), typeof(SettingsCard), new PropertyMetadata(null, OnDescriptionContentChanged));
    /// <summary>Identifies the <see cref="AccentCaption"/> dependency property.</summary>
    public static readonly DependencyProperty AccentCaptionProperty = DependencyProperty.Register(nameof(AccentCaption), typeof(string), typeof(SettingsCard), new PropertyMetadata(string.Empty, OnAccentCaptionChanged));
    /// <summary>Identifies the <see cref="ActionContent"/> dependency property.</summary>
    public static readonly DependencyProperty ActionContentProperty = DependencyProperty.Register(nameof(ActionContent), typeof(object), typeof(SettingsCard), new PropertyMetadata(null, OnActionContentChanged));

    private bool _isCompact;
    private bool _capturedActionBounds;
    private double _originalMinWidth;
    private double _originalMaxWidth = double.PositiveInfinity;

    /// <summary>Initializes a new instance of <see cref="SettingsCard"/>.</summary>
    public SettingsCard() => InitializeComponent();

    /// <summary>Gets or sets the Segoe Fluent icon glyph displayed at the start of the card.</summary>
    public string IconGlyph
    {
        get => (string)GetValue(IconGlyphProperty); set => SetValue(IconGlyphProperty, value);
    }
    /// <summary>Gets or sets the bold title text of the card.</summary>
    public string Header
    {
        get => (string)GetValue(HeaderProperty); set => SetValue(HeaderProperty, value);
    }
    /// <summary>Gets or sets the secondary description text of the card.</summary>
    public string Description
    {
        get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value);
    }
    /// <summary>Gets or sets custom description UI content replacing the plain <see cref="Description"/> text block.</summary>
    public object? DescriptionContent
    {
        get => GetValue(DescriptionContentProperty); set => SetValue(DescriptionContentProperty, value);
    }
    /// <summary>Gets or sets an optional accent-colored third caption line below <see cref="Description"/>.</summary>
    public string AccentCaption
    {
        get => (string)GetValue(AccentCaptionProperty); set => SetValue(AccentCaptionProperty, value);
    }
    /// <summary>Gets or sets the trailing interactive control or action panel.</summary>
    public object? ActionContent
    {
        get => GetValue(ActionContentProperty); set => SetValue(ActionContentProperty, value);
    }
    /// <summary>Gets or sets a value indicating whether the trailing action wraps onto a second row at narrow widths.</summary>
    public bool IsResponsive { get; set; } = true;

    internal void SetCompact(bool compact)
    {
        _isCompact = compact;
        if (!IsResponsive)
        {
            return;
        }
        ActionCol.Width = compact ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(ActionHost, compact ? 1 : 0);
        Grid.SetColumn(ActionHost, compact ? 1 : 2);
        ActionHost.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        SyncActionContentAlignment();
    }

    private void SyncActionContentAlignment()
    {
        DependencyObject? labeledTarget = ActionContent switch
        {
            DependencyObject direct when direct is ComboBox or NumberBox or TextBox or Slider or ToggleSwitch => direct,
            Panel panel => FindSinglePrimaryInput(panel),
            _ => null
        };
        if (labeledTarget is not null && AutomationProperties.GetLabeledBy(labeledTarget) is null)
        {
            AutomationProperties.SetLabeledBy(labeledTarget, HeaderBlock);
        }

        if (!IsResponsive || ActionContent is not FrameworkElement element)
        {
            return;
        }

        if (element is ComboBox && double.IsNaN(element.Width))
        {
            if (!_capturedActionBounds)
            {
                _capturedActionBounds = true;
                _originalMinWidth = element.MinWidth;
                _originalMaxWidth = element.MaxWidth;
            }
            element.MinWidth = _isCompact ? 0.0 : _originalMinWidth;
            element.MaxWidth = _isCompact ? double.PositiveInfinity : _originalMaxWidth;
            element.HorizontalAlignment = _isCompact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
            return;
        }

        bool canStretch = double.IsNaN(element.Width) && double.IsPositiveInfinity(element.MaxWidth);
        element.HorizontalAlignment = _isCompact
            ? (canStretch ? HorizontalAlignment.Stretch : HorizontalAlignment.Left)
            : HorizontalAlignment.Right;
    }

    private static DependencyObject? FindSinglePrimaryInput(Panel panel)
    {
        DependencyObject? match = null;
        foreach (UIElement child in panel.Children)
        {
            if (child is ComboBox or NumberBox or TextBox or Slider or ToggleSwitch)
            {
                if (match is not null)
                {
                    return null;
                }
                match = child;
            }
        }
        return match;
    }

    private static void OnActionContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SettingsCard card)
        {
            card._capturedActionBounds = false;
            card.SyncActionContentAlignment();
        }
    }

    private static void OnDescriptionContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SettingsCard card)
        {
            bool hasCustom = e.NewValue is not null;
            card.DescriptionBlock.Visibility = hasCustom ? Visibility.Collapsed : Visibility.Visible;
            card.DescriptionHost.Visibility = hasCustom ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static void OnAccentCaptionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SettingsCard card)
        {
            card.AccentCaptionBlock.Visibility = string.IsNullOrEmpty(e.NewValue as string) ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
