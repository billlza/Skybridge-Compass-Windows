using System.IO;
using System.Threading;

namespace Skybridge.WinClient.Services;

internal static class ExclusiveFileWriter
{
    // A separate file keeps the lock stable across the atomic rename. Never
    // unlink it while a different process might be acquiring the same lock.
    internal static FileStream Acquire(string filePath, int retries = 10)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(filePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException busy) when (attempt < retries && (busy.HResult & 0xffff) is 11 or 32 or 35)
            {
                // Windows sharing violation or a nonblocking advisory lock in portable tests.
                Thread.Sleep(10);
            }
        }
    }
}
