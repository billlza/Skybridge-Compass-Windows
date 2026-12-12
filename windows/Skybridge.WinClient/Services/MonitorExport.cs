using System;
using System.IO;
using System.Threading.Tasks;

namespace Skybridge.WinClient.Services;

internal static class MonitorExport
{
    // Once the owner defers a provider update, it must finish it exactly once,
    // including after a failed write. A provider refusal is not a saved file.
    internal static async Task WriteAsync(Func<Task> write, Func<Task<bool>> finish)
    {
        try
        {
            await write();
        }
        catch (Exception writeError)
        {
            try { await CompleteAsync(finish); }
            catch (Exception completionError)
            {
                throw new AggregateException(writeError, completionError);
            }
            throw;
        }
        await CompleteAsync(finish);
    }

    private static async Task CompleteAsync(Func<Task<bool>> finish)
    {
        if (!await finish()) throw new IOException("The storage provider did not confirm the monitor export.");
    }
}
