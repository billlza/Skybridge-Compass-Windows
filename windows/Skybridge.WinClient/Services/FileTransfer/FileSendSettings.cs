using System.Diagnostics;

namespace Skybridge.WinClient.Services.FileTransfer;

internal sealed class FileSendSettings
{
    internal int ChunkBytes { get; }
    internal double BytesPerSecond { get; }

    internal int AutomaticResumeAttempts { get; }
    internal FileSendSettings(int chunkBytes, double limitMiBPerSecond, bool automaticResume = true, int retryCount = 3)
    {
        if (chunkBytes is < ClassicFileTransferWire.MinimumChunkBytes or > ClassicFileTransferWire.MaximumChunkBytes)
            throw new InvalidDataException("Choose a transfer chunk size between 64 KiB and 512 KiB in File Transfer settings.");
        if (!double.IsFinite(limitMiBPerSecond) || limitMiBPerSecond is < 0 or > 500)
            throw new InvalidDataException("Choose a transfer speed between 0 and 500 MiB/s in File Transfer settings.");
        if (retryCount is < 0 or > 10) throw new InvalidDataException("Invalid automatic transfer retry count.");
        AutomaticResumeAttempts = automaticResume ? retryCount : 0;
        ChunkBytes = chunkBytes;
        BytesPerSecond = limitMiBPerSecond * 1024 * 1024;
        if (BytesPerSecond > 0 && chunkBytes / BytesPerSecond >= 25)
            throw new InvalidDataException("The selected speed cannot deliver a chunk within the receiver's deadline.");
    }

    internal sealed class Pacer(double bytesPerSecond)
    {
        private long _lastSend = Stopwatch.GetTimestamp();

        internal async ValueTask WaitAsync(int bytes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (bytesPerSecond == 0) return;
            var interval = TimeSpan.FromSeconds(bytes / bytesPerSecond);
            var delay = interval - Stopwatch.GetElapsedTime(_lastSend);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, token).ConfigureAwait(false);
            _lastSend = Stopwatch.GetTimestamp();
        }
    }
}
