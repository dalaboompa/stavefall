using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Stavefall.App.Input;

namespace Stavefall.App.Views;

/// <summary>In-window modal overlay guiding the user through tap-along audio/MIDI latency calibration.</summary>
public partial class CalibrationDialog : UserControl
{
    private readonly InputPaneOcclusionController _occlusion;
    private bool _handlersAttached;

    static CalibrationDialog() => UiaAccessibilityHelper.EnsureInitialized();

    /// <summary>Initializes a new instance of <see cref="CalibrationDialog"/>.</summary>
    public CalibrationDialog()
    {
        InitializeComponent();
        _occlusion = new InputPaneOcclusionController(this, CalibrationRootGrid, new Thickness(16.0), useParentBounds: true);
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_handlersAttached)
        {
            _handlersAttached = true;
            CalibrationRootGrid.SizeChanged += OnRootGridSizeChanged;
            CalibrationRootGrid.GotFocus += OnRootGridGotFocus;
        }
        _occlusion.Attach();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_handlersAttached)
        {
            _handlersAttached = false;
            CalibrationRootGrid.SizeChanged -= OnRootGridSizeChanged;
            CalibrationRootGrid.GotFocus -= OnRootGridGotFocus;
        }
        _occlusion.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnRootGridSizeChanged(object? sender, SizeChangedEventArgs e) => _occlusion.UpdateOcclusion();
    private void OnRootGridGotFocus(object? sender, GotFocusEventArgs e) => _occlusion.OnGotFocus(e.Source as Control);
}
