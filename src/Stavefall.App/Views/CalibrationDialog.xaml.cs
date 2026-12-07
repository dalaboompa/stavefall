using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Stavefall.App.Platform;
using Stavefall.App.ViewModels;
using WinRT.Interop;

namespace Stavefall.App.Views;

/// <summary>Guided tap-along latency calibration modal overlay.</summary>
public sealed partial class CalibrationDialog : UserControl
{
    private WinUiInputPaneController? _inputPaneController;
    private CalibrationViewModel? _boundVm;

    /// <summary>Initializes a new instance of <see cref="CalibrationDialog"/>.</summary>
    public CalibrationDialog()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
        }
        _boundVm = args.NewValue as CalibrationViewModel;
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CalibrationViewModel.IsActive) && _boundVm is { IsActive: true })
        {
            _ = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (_boundVm is { IsActive: true } && TapBeatButton.IsEnabled)
                {
                    _ = TapBeatButton.Focus(FocusState.Programmatic);
                }
            });
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_inputPaneController is null && ((App)Application.Current).MainWindow is { } window)
        {
            _inputPaneController = WinUiInputPaneController.TryAttach(WindowNative.GetWindowHandle(window), CalibrationScrollViewer);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm = null;
        }
        _inputPaneController?.Dispose();
        _inputPaneController = null;
    }
}
