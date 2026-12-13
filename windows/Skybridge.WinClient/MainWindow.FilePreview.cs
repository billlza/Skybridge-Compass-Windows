using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.FileTransfer;
using Windows.Storage;

namespace Skybridge.WinClient;

public sealed partial class MainWindow
{
    // A removed file may be chosen again under the same path. Never carry the
    // old window, descriptor or callback over to that new selection.
    private readonly Dictionary<DraftFile, DraftPreviewWindow> _filePreviews = new(ReferenceEqualityComparer.Instance);

    private async void OnDraftSizeChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not TextBlock label) return;
        label.Text = string.Empty;
        if (args.NewValue is not DraftFile { IsFolder: false } item || _hostShutdownInProgress) return;
        string size;
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var file = await StorageFile.GetFileFromPathAsync(item.Path).AsTask(budget.Token);
            var bytes = (await file.GetBasicPropertiesAsync().AsTask(budget.Token)).Size;
            size = bytes switch
            {
                >= 1UL << 30 => $"{bytes / (double)(1UL << 30):0.##} GiB",
                >= 1UL << 20 => $"{bytes / (double)(1UL << 20):0.##} MiB",
                >= 1024 => $"{bytes / 1024d:0.##} KiB",
                _ => $"{bytes} B"
            };
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            size = RemoteControlText("FileTransferDraftSizeUnavailable");
        }
        if (!_hostShutdownInProgress && ReferenceEquals(label.DataContext, item)) label.Text = size;
    }

    private async void OnPreviewDraft(object sender, RoutedEventArgs args)
    {
        if (_hostShutdownInProgress || sender is not FrameworkElement { DataContext: DraftFile { CanPreview: true } item }) return;
        var (files, sending) = _fileTransferWorkspace.DraftSnapshot();
        if (sending || !files.Any(file => ReferenceEquals(file, item))) return;
        var message = RemoteControlText("FileTransferDraftPreviewError");
        DraftPreviewWindow? window = null;
        try
        {
            if (_filePreviews.TryGetValue(item, out var existing)) { existing.Activate(); return; }
            window = new DraftPreviewWindow(item, message, RemoteControlText("FileTransferDraftAudioOutputError"));
            _filePreviews.Add(item, window);
            window.Closed += OnPreviewClosed;
            window.ShowAt(AppWindow.Id, RootShell.XamlRoot.RasterizationScale);
            await window.LoadAsync();
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            window?.Close();
            WindowsRuntimeLog.Write(WindowsLogLevel.Error, "FilePreview", failure.GetType().Name);
            if (!_hostShutdownInProgress) ViewModel.ApplyLiveFileTransfer(_fileTransferWorkspace.Snapshot(), message);
        }
    }

    private void OnPreviewClosed(object sender, WindowEventArgs args)
    {
        if (sender is not DraftPreviewWindow window) return;
        window.Closed -= OnPreviewClosed;
        if (_filePreviews.TryGetValue(window.Item, out var current) && ReferenceEquals(current, window))
            _filePreviews.Remove(window.Item);
    }

    private void RetireFilePreviews(IReadOnlyList<DraftFile>? retained = null)
    {
        foreach (var (file, window) in _filePreviews.ToArray())
            if (retained is null || !retained.Any(item => ReferenceEquals(item, file))) window.Close();
    }
}
