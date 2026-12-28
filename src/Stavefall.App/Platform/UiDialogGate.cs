using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Stavefall.App.Localization;

namespace Stavefall.App.Platform;

/// <summary>Serializes WinUI 3 <see cref="ContentDialog"/> invocations within a window and propagates XamlRoot, theme, and FlowDirection.</summary>
internal sealed class UiDialogGate
{
    private int _isOpen;

    /// <summary>Gets the shared window-level dialog gate.</summary>
    public static UiDialogGate Shared { get; } = new();

    /// <summary>Gets a value indicating whether a guarded <see cref="ContentDialog"/> is currently open.</summary>
    public bool IsDialogOpen => Volatile.Read(ref _isOpen) != 0;

    /// <summary>Shows <paramref name="dialog"/> on <paramref name="owner"/> if no other guarded dialog is currently open.</summary>
    public Task<ContentDialogResult?> ShowAsync(ContentDialog dialog, FrameworkElement owner)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        ArgumentNullException.ThrowIfNull(owner);
        return owner.XamlRoot is null
            ? Task.FromResult<ContentDialogResult?>(null)
            : RunExclusiveAsync(async () =>
            {
                dialog.XamlRoot = owner.XamlRoot;
                dialog.RequestedTheme = owner.ActualTheme;
                dialog.FlowDirection = LocalizationService.Instance.CurrentFlowDirection;
                return await dialog.ShowAsync();
            });
    }

    /// <summary>Runs an asynchronous non-WinUI dialog operation under the same non-blocking re-entrancy gate (for tests).</summary>
    internal async Task<T?> RunExclusiveAsync<T>(Func<Task<T>> operation) where T : struct
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (Interlocked.CompareExchange(ref _isOpen, 1, 0) != 0)
            return null;
        try
        {
            return await operation();
        }
        finally
        {
            Volatile.Write(ref _isOpen, 0);
        }
    }
}
