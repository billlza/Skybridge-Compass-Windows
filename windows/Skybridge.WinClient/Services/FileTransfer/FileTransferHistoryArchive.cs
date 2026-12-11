using System.Text.Json;
using System.Text.Json.Serialization;

namespace Skybridge.WinClient.Services.FileTransfer;

// Serialize local history independently of transfer ACKs. The GUI can forget history
// without changing a live transfer or replaying old records as new notifications.
internal sealed class FileTransferHistoryArchive(string directory)
{
    private const int Capacity = 100;
    private const int MaxBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private sealed record Document(int Version, FileTransferHistoryItem[] Entries);
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;
    private bool? _enabled;
    private int _pending;
    private bool _clearRequired; // Accessed only by the serial writer.
    private long _generation;
    private IReadOnlyList<FileTransferHistoryItem> _entries = [];
    private string? _error;

    internal event Action? Changed;
    internal (IReadOnlyList<FileTransferHistoryItem> Entries, string? Error) Snapshot()
    {
        lock (_gate) return (_entries, _error);
    }

    internal Task SetEnabledAsync(bool enabled)
    {
        lock (_gate)
        {
            if (_enabled == enabled) return _tail;
            _enabled = enabled;
            _generation++;
            _entries = [];
            return Schedule(null, clear: !enabled);
        }
    }

    internal Task ClearAsync()
    {
        lock (_gate)
        {
            _generation++;
            return Schedule(null, clear: true);
        }
    }

    internal void Record(FileTransferHistoryItem item)
    {
        lock (_gate)
        {
            if (_enabled != true) return;
            if (_pending < Capacity)
            {
                Schedule(item, clear: false);
                return;
            }
            _error = "The transfer history writer is busy. This entry could not be saved.";
        }
        Changed?.Invoke();
    }

    internal Task DrainAsync()
    {
        lock (_gate) return _tail;
    }

    // Called under _gate. Only the worker touches the filesystem. Privacy operations
    // share the same FIFO as appends and remain available if the append queue fills.
    private Task Schedule(FileTransferHistoryItem? item, bool clear)
    {
        var generation = _generation;
        _pending++;
        _tail = _tail.ContinueWith(_ =>
        {
            try
            {
                var rows = UpdateStore(item, clear);
                lock (_gate)
                {
                    if (generation == _generation)
                    {
                        _entries = rows;
                        _error = null;
                    }
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                lock (_gate)
                {
                    if (generation == _generation) _error = failure.Message;
                }
            }
            finally
            {
                lock (_gate) _pending--;
            }
            Changed?.Invoke();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return _tail;
    }

    private FileTransferHistoryItem[] UpdateStore(FileTransferHistoryItem? item, bool clear)
    {
        _clearRequired |= clear;
        Directory.CreateDirectory(directory);
        using var lease = new FileStream(Path.Combine(directory, "transfer-history.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var path = Path.Combine(directory, "transfer-history.json");
        if (_clearRequired)
        {
            File.Delete(path);
            _clearRequired = false;
            if (item is null) return [];
        }
        FileTransferHistoryItem[] previous;
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > MaxBytes) throw new InvalidDataException("Transfer history exceeds its size limit.");
            var document = JsonSerializer.Deserialize<Document>(input, JsonOptions);
            if (document is not { Version: 1, Entries: { Length: <= Capacity } } || !document.Entries.All(IsValid))
                throw new InvalidDataException("Invalid transfer history.");
            previous = document.Entries;
        }
        catch (FileNotFoundException) { previous = []; }

        if (item is null) return previous;
        if (!IsValid(item)) throw new InvalidDataException("Invalid terminal transfer record.");
        FileTransferHistoryItem[] next = [item, .. previous.Take(Capacity - 1)];
        var temporary = Path.Combine(directory, $".transfer-history-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, new Document(1, next), JsonOptions);
                if (output.Length > MaxBytes) throw new InvalidDataException("Transfer history exceeds its size limit.");
                output.Flush(flushToDisk: true);
            }
            AtomicSessionFileCommitter.Instance.Commit(temporary, path);
        }
        finally { File.Delete(temporary); }
        return next;
    }

    private static bool IsValid(FileTransferHistoryItem? entry) =>
        entry is { Name.Length: > 0 and <= 1024, Detail.Length: <= 32768 }
        && entry.Result switch
        {
            "Sent" or "Received" => entry.TransferId is { Length: > 0 and <= 256 }
                && entry.VerifiedBytes >= 0 && entry.FileHash is { Length: 64 } && entry.FileHash.All(Uri.IsHexDigit),
            "Failed" => entry.TransferId is null && entry.VerifiedBytes is null && entry.FileHash == "",
            _ => false
        };
}
