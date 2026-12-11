using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Skybridge.WinClient.Services;

internal sealed record SharedCloudDevice(string Name, string Model, bool Online, long LastSeenMs);
internal sealed record MacCloudDirectoryReply(string Kind, Guid RequestId, string Status, SharedCloudDevice[] Devices);

// One request owner per established WebRTC session. Directory entries have no endpoint or trust fields.
internal sealed class MacCloudDirectory
{
    internal const string Capability = "skybridge.icloud-directory.v1";
    internal const string ResponseKind = "skybridge.icloud-directory.response.v1";
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };
    private sealed record Pending(Guid Id, TaskCompletionSource<MacCloudDirectoryReply> Reply);
    private readonly object _gate = new();
    private Pending? _pending;

    internal async Task<MacCloudDirectoryReply> RequestAsync(Func<byte[], CancellationToken, Task> send,
        Action requireCurrent, CancellationToken lifetime)
    {
        requireCurrent();
        var request = new Pending(Guid.NewGuid(), new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate)
        {
            if (_pending is not null) throw new InvalidOperationException("A Mac directory request is already pending.");
            _pending = request;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            requireCurrent();
            await send(JsonSerializer.SerializeToUtf8Bytes(new
            {
                kind = "skybridge.icloud-directory.request.v1", requestId = request.Id
            }), deadline.Token).ConfigureAwait(false);
            var result = await request.Reply.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            lifetime.ThrowIfCancellationRequested();
            requireCurrent();
            return result;
        }
        catch (OperationCanceledException) when (!lifetime.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The Mac did not respond to the directory request in time.");
        }
        finally { lock (_gate) _pending = null; }
    }

    internal void Receive(JsonElement root, int byteCount)
    {
        Pending? request;
        lock (_gate) request = _pending;
        if (request is null || !root.TryGetProperty("requestId", out var id) ||
            id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var value) || value != request.Id) return;
        try
        {
            if (byteCount > 80 * 1024) throw new InvalidDataException("The Mac directory exceeds its size limit.");
            var reply = root.Deserialize<MacCloudDirectoryReply>(Options);
            if (reply is not { Kind: ResponseKind, Devices.Length: <= 128 } ||
                reply.Status is not ("shared" or "declined" or "unavailable" or "busy") ||
                (reply.Status != "shared" && reply.Devices.Length != 0))
                throw new InvalidDataException("Invalid Mac directory response.");
            var latest = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds();
            foreach (var row in reply.Devices)
                if (row is null || !ValidText(row.Name) || !ValidText(row.Model) || row.LastSeenMs < 0 || row.LastSeenMs > latest)
                    throw new InvalidDataException("Invalid device in the Mac directory.");
            request.Reply.TrySetResult(reply);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        {
            request.Reply.TrySetException(error);
        }
    }

    private static bool ValidText(string? value) => !string.IsNullOrWhiteSpace(value)
        && Encoding.UTF8.GetByteCount(value) <= 256 && !value.Any(char.IsControl);
}
