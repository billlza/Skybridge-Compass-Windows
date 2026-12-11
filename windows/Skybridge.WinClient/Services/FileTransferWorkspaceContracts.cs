using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Skybridge.WinClient.Services.FileTransfer;

namespace Skybridge.WinClient.Services;

public interface IFileTransferWorkspaceClient
{
    string BuildInitialStatus();

    string BuildPendingStatus();

    string BuildCompletedStatus(FileTransferWorkspaceSnapshot snapshot);

    string BuildCompletedStatusMessage();

    bool CanSelectFiles();

    bool CanSelectFolder();

    bool CanGenerateShareQr();

    string BuildSelectFilesPendingStatus();

    string BuildSelectFolderPendingStatus();

    string BuildShareQrPendingStatus();

    Task<FileTransferWorkspaceSnapshot> BuildReadOnlySnapshotAsync();

    Task ClearHistoryAsync() => throw new NotSupportedException("Transfer history is unavailable.");

    Task<FileTransferWorkspaceActionResult> BuildSelectFilesActionAsync();

    Task<FileTransferWorkspaceActionResult> BuildSelectFolderActionAsync();

    Task<FileTransferWorkspaceActionResult> BuildShareQrActionAsync();
}

public sealed record FileTransferWorkspaceSnapshot(
    DateTimeOffset CapturedAt,
    IReadOnlyList<FileTransferQueueItem> Queue,
    IReadOnlyList<FileTransferHistoryItem> History,
    IReadOnlyList<FileTransferSecurityFact> Security);

public sealed record FileTransferQueueItem(
    string Name,
    string State,
    string Size,
    string Binding,
    string Detail);

public sealed record FileTransferHistoryItem(
    string Name,
    string Result,
    string FileHash,
    string Detail,
    string? TransferId = null,
    long? VerifiedBytes = null)
{
    internal static FileTransferHistoryItem FromCompletion(string? expectedId, string name,
        ClassicFileTransferResult? result, Exception? failure, string receiptVerified)
    {
        if (failure is not null) return new(name, "Failed", "", failure.Message);
        if (result is null || string.IsNullOrEmpty(expectedId) || result.TransferId != expectedId || result.Bytes < 0)
            throw new InvalidDataException("File completion has no matching verified transfer result.");
        return new(result.FileName, result.SavedPath is null ? "Sent" : "Received", result.FileHash,
            result.SavedPath ?? receiptVerified, result.TransferId, result.Bytes);
    }
}

public sealed record FileTransferSecurityFact(
    string Label,
    string Value,
    string Detail);

public sealed record FileTransferWorkspaceActionResult(
    string Status,
    string Message,
    string Detail,
    string? ShareQrPayload = null,
    string? ShareQrPngBase64 = null);

