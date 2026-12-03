using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Stavefall.App.Input;

internal sealed class InputPaneOcclusionController(Control owner, Control target, Thickness baseMargin, bool useParentBounds)
{
    private IInputPane? _inputPane;

    public void Attach()
    {
        IInputPane? inputPane = TopLevel.GetTopLevel(owner)?.InputPane;
        if (!ReferenceEquals(_inputPane, inputPane))
        {
            Detach();
            _inputPane = inputPane;
            if (_inputPane is not null)
            {
                _inputPane.StateChanged += OnInputPaneStateChanged;
            }
        }
        UpdateOcclusion();
    }

    public void Detach()
    {
        if (_inputPane is not null)
        {
            _inputPane.StateChanged -= OnInputPaneStateChanged;
            _inputPane = null;
        }
        if (target.Margin != baseMargin)
        {
            target.Margin = baseMargin;
        }
    }

    public void OnGotFocus(Control? source)
    {
        IInputPane? inputPane = _inputPane ?? TopLevel.GetTopLevel(owner)?.InputPane;
        if (inputPane is not null && (inputPane.State == InputPaneState.Open || inputPane.OccludedRect.Height > 0.0))
        {
            BringFocusedControlIntoView(source);
        }
    }

    public void UpdateOcclusion()
    {
        TopLevel? topLevel = TopLevel.GetTopLevel(owner);
        IInputPane? inputPane = _inputPane ?? topLevel?.InputPane;
        if (topLevel is null || inputPane is null || (inputPane.State != InputPaneState.Open && inputPane.OccludedRect.Height <= 0.0))
        {
            if (target.Margin != baseMargin)
            {
                target.Margin = baseMargin;
            }
            return;
        }

        double bottomInTopLevel = topLevel.ClientSize.Height;
        Visual? measureVisual = useParentBounds ? target.GetVisualParent() : owner;
        if (measureVisual is not null && measureVisual.Bounds.Height > 0.0
            && measureVisual.TranslatePoint(new Point(0.0, measureVisual.Bounds.Height), topLevel) is { } translatedBottom)
        {
            bottomInTopLevel = translatedBottom.Y;
        }

        double overlap = Math.Max(0.0, bottomInTopLevel - inputPane.OccludedRect.Top);
        var desired = new Thickness(baseMargin.Left, baseMargin.Top, baseMargin.Right, baseMargin.Bottom + overlap);
        if (target.Margin != desired)
        {
            target.Margin = desired;
        }
    }

    private void OnInputPaneStateChanged(object? sender, InputPaneStateEventArgs e)
    {
        UpdateOcclusion();
        if (e.NewState == InputPaneState.Open || e.EndRect.Height > 0.0)
        {
            BringFocusedControlIntoView(null);
        }
    }

    private void BringFocusedControlIntoView(Control? source)
    {
        Dispatcher.UIThread.Post(() =>
        {
            TopLevel? topLevel = TopLevel.GetTopLevel(owner);
            Control? focused = source ?? topLevel?.FocusManager?.GetFocusedElement() as Control;
            if (focused is not null && target.IsVisualAncestorOf(focused))
            {
                focused.BringIntoView();
            }
        }, DispatcherPriority.Loaded);
    }
}
