using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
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

    private void AttachViewModel(CalibrationViewModel? vm)
    {
        if (ReferenceEquals(_boundVm, vm))
        {
            return;
        }
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
        }
        _boundVm = vm;
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args) =>
        AttachViewModel(args.NewValue as CalibrationViewModel);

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
        AttachViewModel(DataContext as CalibrationViewModel);
        if (DialogCard.Shadow is ThemeShadow shadow && !shadow.Receivers.Contains(SmokeBackdropGrid))
        {
            shadow.Receivers.Add(SmokeBackdropGrid);
        }
        if (_inputPaneController is null && ((App)Application.Current).MainWindow is { } window)
        {
            _inputPaneController = WinUiInputPaneController.TryAttach(WindowNative.GetWindowHandle(window), CalibrationScrollViewer);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (DialogCard.Shadow is ThemeShadow shadow)
        {
            _ = shadow.Receivers.Remove(SmokeBackdropGrid);
        }
        AttachViewModel(null);
        _inputPaneController?.Dispose();
        _inputPaneController = null;
    }
}
