using Avalonia;
using Avalonia.Controls;

namespace Stavefall.App.Views;

/// <summary>Modal help overlay displaying R5 keyboard shortcuts, PC piano key mappings, and shortcut arbitration rules.</summary>
public partial class ShortcutsHelpOverlay : UserControl
{
    private TopLevel? _topLevel;
    private bool _handlersAttached;

    /// <summary>Initializes a new instance of <see cref="ShortcutsHelpOverlay"/>.</summary>
    public ShortcutsHelpOverlay() => InitializeComponent();

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_handlersAttached)
        {
            _handlersAttached = true;
            HelpOverlayRootGrid.SizeChanged += OnRootGridSizeChanged;
        }
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (!ReferenceEquals(_topLevel, topLevel))
        {
            if (_topLevel is not null)
            {
                _topLevel.SizeChanged -= OnTopLevelSizeChanged;
            }
            _topLevel = topLevel;
            if (_topLevel is not null)
            {
                _topLevel.SizeChanged += OnTopLevelSizeChanged;
            }
        }
        UpdateCardsLayout(_topLevel?.Bounds.Width > 0 ? _topLevel.Bounds.Width : HelpOverlayRootGrid.Bounds.Width,
            _topLevel?.Bounds.Height > 0 ? _topLevel.Bounds.Height : HelpOverlayRootGrid.Bounds.Height);
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_handlersAttached)
        {
            _handlersAttached = false;
            HelpOverlayRootGrid.SizeChanged -= OnRootGridSizeChanged;
        }
        if (_topLevel is not null)
        {
            _topLevel.SizeChanged -= OnTopLevelSizeChanged;
            _topLevel = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnTopLevelSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateCardsLayout(e.NewSize.Width, e.NewSize.Height);

    private void OnRootGridSizeChanged(object? sender, SizeChangedEventArgs e) =>
        UpdateCardsLayout(e.NewSize.Width, _topLevel?.Bounds.Height > 0 ? _topLevel.Bounds.Height : e.NewSize.Height);

    private void UpdateCardsLayout(double width, double height)
    {
        if (!double.IsFinite(width) || width <= 0 || !double.IsFinite(height) || height <= 0)
        {
            return;
        }
        bool isNarrow = width < 760.0 || height < 650.0;
        ShortcutsCardsGrid.ColumnDefinitions = new ColumnDefinitions(isNarrow ? "*" : "*,*");
        ShortcutsCardsGrid.RowDefinitions = new RowDefinitions(isNarrow ? "Auto,Auto" : "Auto");
        Grid.SetColumn(PracticeShortcutsCard, 0);
        Grid.SetRow(PracticeShortcutsCard, 0);
        Grid.SetColumn(PcPianoShortcutsCard, isNarrow ? 0 : 1);
        Grid.SetRow(PcPianoShortcutsCard, isNarrow ? 1 : 0);
    }
}
