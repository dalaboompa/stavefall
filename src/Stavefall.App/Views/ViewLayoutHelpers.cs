using System.Globalization;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Stavefall.App.Views;

internal static class ViewLayoutHelpers
{
    internal static void RefreshComboBoxItemTemplate(ComboBox combo)
    {
        if (combo.ItemTemplate is { } template)
        {
            combo.ItemTemplate = null;
            combo.ItemTemplate = template;
        }
    }

    internal static void ApplyResponsiveCard(ColumnDefinition ctrlCol, FrameworkElement control, bool compact)
    {
        ctrlCol.Width = compact ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(control, compact ? 1 : 0);
        Grid.SetColumn(control, compact ? 1 : 2);
        control.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    internal static void ShowInfoBar(InfoBar bar, InfoBarSeverity severity, string message)
    {
        bar.Severity = severity;
        bar.Message = message;
        bar.Visibility = Visibility.Visible;
        bar.IsOpen = true;
    }

    internal static void AnnounceInfoBarUpdate(
        InfoBar bar,
        InfoBarSeverity severity,
        string? title,
        string? message,
        string activityId,
        bool wasAlreadyOpen)
    {
        bar.Severity = severity;
        if (!wasAlreadyOpen)
        {
            return;
        }

        string announcement = string.IsNullOrWhiteSpace(title)
            ? (message ?? string.Empty)
            : string.IsNullOrWhiteSpace(message)
                ? title
                : $"{title}. {message}";
        if (!string.IsNullOrWhiteSpace(announcement) && FrameworkElementAutomationPeer.CreatePeerForElement(bar) is { } peer)
        {
            peer.RaiseNotificationEvent(
                AutomationNotificationKind.ActionCompleted,
                AutomationNotificationProcessing.ImportantMostRecent,
                announcement,
                activityId);
        }
    }

    internal static void HandleSongDragOver(DragEventArgs e, string caption)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = caption;
            e.DragUIOverride.IsCaptionVisible = true;
            e.Handled = true;
        }
    }

    internal static async Task<string[]> ExtractDroppedPathsAsync(DragEventArgs e)
    {
        IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
        return items.OfType<StorageFile>().Select(static f => f.Path).Where(static p => !string.IsNullOrWhiteSpace(p)).ToArray();
    }

    internal static FileSavePicker CreateSavePicker(Window window, string suggestedFileName, string typeLabel, string extension)
    {
        ArgumentNullException.ThrowIfNull(window);
        var picker = new FileSavePicker(window.AppWindow.Id)
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = suggestedFileName,
            DefaultFileExtension = extension
        };
        picker.FileTypeChoices.Add(typeLabel, [extension]);
        return picker;
    }

    internal static FileOpenPicker CreateOpenPicker(Window window, PickerLocationId location, string? commitText, params string[] extensions)
    {
        ArgumentNullException.ThrowIfNull(window);
        var picker = new FileOpenPicker(window.AppWindow.Id)
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = location
        };
        if (!string.IsNullOrEmpty(commitText))
        {
            picker.CommitButtonText = commitText;
        }
        for (int i = 0; i < extensions.Length; i++)
        {
            picker.FileTypeFilter.Add(extensions[i]);
        }
        return picker;
    }

    internal static T WriteFileAtomically<T>(string destinationPath, Func<string, T> writeToTempFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(writeToTempFile);

        string directory = Path.GetDirectoryName(destinationPath) ?? string.Empty;
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = Path.Combine(
            directory,
            string.Create(CultureInfo.InvariantCulture, $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp"));
        try
        {
            T result = writeToTempFile(tempPath);
            File.Move(tempPath, destinationPath, overwrite: true);
            return result;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            throw;
        }
    }
}
