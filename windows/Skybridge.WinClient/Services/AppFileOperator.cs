using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Skybridge.WinClient.Services.FileTransfer;

namespace Skybridge.WinClient.Services;

internal abstract record FileRecipientSelection
{
    internal sealed record Connected(LanFileRecipient Recipient) : FileRecipientSelection;
    internal sealed record WebRtc(WindowsWebRtcFileRecipient Recipient) : FileRecipientSelection;
    internal sealed record Discovered(DiscoveryBrowserPeerCandidate Candidate) : FileRecipientSelection;
}

// Only live file routes are eligible. A display name, room code, saved pin
// or discovery record is never an operator file destination.
internal sealed record AppFileRecipient(string Reference, string Name, string Transport, FileRecipientSelection Selection)
{
    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    internal static string ReferenceFor(Guid generation, string device, string signer)
    {
        if (generation == Guid.Empty || string.IsNullOrWhiteSpace(device) || !IsDigest(signer))
            throw new AppOperatorException("invalid_file_recipient", "The receiver has no current authenticated file route.");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[8];
        foreach (var item in new[] { generation.ToString("D"), device, signer })
        {
            var data = Encoding.UTF8.GetBytes(item);
            BinaryPrimitives.WriteUInt64BigEndian(length, (ulong)data.Length);
            sha.AppendData(length);
            sha.AppendData(data);
        }
        return "file-" + Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    internal static AppFileRecipient[] Current(IEnumerable<LanFileRecipient> live, WindowsWebRtcFileRecipient? room)
    {
        var targets = live.Where(route => route is { SupportsApproval: true, Port: > 0 })
            .Select(route => new AppFileRecipient(ReferenceFor(route.RouteGeneration, route.DeviceId, route.SignerFingerprint),
                route.DisplayName, route.IsUsb ? "usb" : "network", new FileRecipientSelection.Connected(route))).ToList();
        if (room is not null)
            targets.Add(new(ReferenceFor(room.Owner.OwnerId, room.DeviceId, room.SignerFingerprint),
                room.Name, "webrtc", new FileRecipientSelection.WebRtc(room)));
        if (targets.Count > 256 || targets.Any(t => string.IsNullOrWhiteSpace(t.Name) ||
            t.Name.Any(char.IsControl) || Encoding.UTF8.GetByteCount(t.Name) > 512) ||
            targets.DistinctBy(t => t.Reference, StringComparer.Ordinal).Count() != targets.Count)
            throw new AppOperatorException("invalid_file_catalog", "The file recipients could not be identified unambiguously.");
        return targets.ToArray();
    }
}

internal static class AppFileOperator
{
    internal const string List = "crossnet.file.recipients";
    internal const string Send = "crossnet.file.send";
    internal const string Runtime = "windows_app_runtime";
    // Keep the legacy status schema and its short command channel available
    // even during a long, approval-bound file transfer.
    internal static string PipeName(int pid) => $"SkyBridge.OperatorControl.v1.{pid}.Files";

    internal static int Deadline(JsonElement args)
    {
        AppOperatorServer.RequireProperties(args, "device_ref", "path", "timeout_seconds");
        if (!args.GetProperty("timeout_seconds").TryGetInt32(out int seconds) || seconds is < 1 or > 3600)
            throw new AppOperatorException("invalid_parameters", "File deadlines range from 1 to 3600 seconds.");
        return seconds;
    }

    private static FileInfo Source(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Contains('\0') ||
            (OperatingSystem.IsWindows() && (path.Length < 4 || !char.IsAsciiLetter(path[0]) ||
             path[1] != ':' || path.AsSpan(2).Contains(':'))))
            throw new AppOperatorException("invalid_file_source", "Select an absolute path to one local file.");
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > ClassicFileTransferWire.MaximumFileBytes ||
            (file.Attributes & (FileAttributes.Device | FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new AppOperatorException("invalid_file_source", "Select a regular file within the transfer limit.");
        for (var directory = file.Directory; directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new AppOperatorException("invalid_file_source", "Select a local file without redirected directories.");
        return file;
    }

    internal static async Task<JsonObject> ExecuteAsync(AppOperatorRequest request,
        Func<AppFileRecipient[]> current,
        Func<FileRecipientSelection, string, CancellationToken, Task<ClassicFileTransferResult>> transmit,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var args = request.Parameters;
        if (request.Method == List)
        {
            AppOperatorServer.RequireProperties(args);
            var result = new JsonObject { ["runtime_target"] = Runtime,
                ["recipients"] = new JsonArray(current().Select(t => (JsonNode)new JsonObject
                    { ["device_ref"] = t.Reference, ["name"] = t.Name, ["transport"] = t.Transport }).ToArray()) };
            if (Encoding.UTF8.GetByteCount(result.ToJsonString()) > AppOperatorServer.MaxMessageBytes - 256)
                throw new AppOperatorException("file_catalog_too_large", "Select a smaller set of active file connections.");
            return result;
        }
        if (request.Method != Send)
            throw new AppOperatorException("method_not_supported", "This endpoint lists and sends files only.");
        int seconds = Deadline(args);
        string? reference = args.GetProperty("device_ref").GetString();
        if (reference is not { Length: 69 } || !reference.StartsWith("file-", StringComparison.Ordinal) ||
            !AppFileRecipient.IsDigest(reference[5..]))
            throw new AppOperatorException("invalid_parameters", "Use a current file recipient reference.");
        var selected = current().Where(target => target.Reference == reference).Take(2).ToArray();
        if (selected.Length != 1)
            throw new AppOperatorException("file_recipient_no_longer_current", "Select the recipient again from the live list.");
        var target = selected[0];
        var file = Source(args.GetProperty("path").GetString());
        long bytes = file.Length;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        ClassicFileTransferResult delivery;
        try { delivery = await transmit(target.Selection, file.FullName, deadline.Token); }
        catch (FileDeliveryUnconfirmedException)
        { throw new AppOperatorException("delivery_unconfirmed", "Check the receiving device before resending."); }
        catch (ClassicFileTransferRejectedException)
        { throw new AppOperatorException("receiver_declined", "The recipient did not accept this file."); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        { throw new AppOperatorException("transfer_cancelled", "The file request ended without a verified receipt."); }
        if (delivery.Bytes != bytes || delivery.FileName != file.Name || !AppFileRecipient.IsDigest(delivery.FileHash) ||
            !Guid.TryParseExact(delivery.TransferId, "D", out var transfer) || transfer == Guid.Empty)
            throw new AppOperatorException("delivery_unconfirmed", "The receipt did not identify the selected file.");
        return new() { ["runtime_target"] = Runtime, ["device_ref"] = reference,
            ["transport"] = target.Transport, ["receipt_verified"] = true,
            ["delivery"] = new JsonObject { ["transfer_id"] = delivery.TransferId, ["bytes"] = delivery.Bytes, ["sha256"] = delivery.FileHash } };
    }
}
