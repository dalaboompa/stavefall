using Microsoft.UI.Xaml.Controls;
using Stavefall.App.ViewModels;
using Stavefall.Core.Fingering;

namespace Stavefall.App.Views;

/// <summary>Native WinUI 3 <see cref="ContentDialog"/> for configuring and running PianoPlayer Auto Fingering asynchronously.</summary>
public sealed partial class AutoFingeringDialog : ContentDialog
{
    private CancellationTokenSource? _activeCts;

    /// <summary>Initializes a new instance of <see cref="AutoFingeringDialog"/>.</summary>
    public AutoFingeringDialog(AutoFingeringDialogViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
    }

    /// <summary>Gets the strongly-typed view model driving this dialog.</summary>
    public AutoFingeringDialogViewModel ViewModel
    {
        get;
    }

    /// <summary>Gets a value indicating whether the user canceled an in-progress generation.</summary>
    public bool WasCanceled
    {
        get; private set;
    }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        ContentDialogButtonClickDeferral deferral = args.GetDeferral();
        WasCanceled = false;
        using var cts = new CancellationTokenSource();
        Volatile.Write(ref _activeCts, cts);
        try
        {
            AutoFingeringResult? result = await ViewModel.ExecuteAsync(cts.Token);
            if (result is null && !WasCanceled)
            {
                // Keep dialog open so the inline error InfoBar remains visible.
                args.Cancel = true;
            }
        }
        catch (OperationCanceledException)
        {
            WasCanceled = true;
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref _activeCts, null, cts);
            deferral.Complete();
        }
    }

    private void OnCloseButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
        => CancelRunningGeneration();

    private void OnDialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (args.Result != ContentDialogResult.Primary)
        {
            CancelRunningGeneration();
        }
    }

    private void CancelRunningGeneration()
    {
        CancellationTokenSource? cts = Volatile.Read(ref _activeCts);
        if (cts is null)
        {
            return;
        }
        WasCanceled = true;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
