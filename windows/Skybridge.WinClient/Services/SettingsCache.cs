using System;
using System.IO;

namespace Skybridge.WinClient.Services;

/// <summary>Work only on cache* entries in the active settings directory.</summary>
internal static class SettingsCache
{
    internal static long Measure(string root, bool clear = false)
    {
        FileSystemInfo[] entries;
        try
        {
            var directory = new DirectoryInfo(root);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Cannot measure a redirected settings directory.");
            entries = directory.GetFileSystemInfos("cache*", new EnumerationOptions
            {
                MatchCasing = MatchCasing.CaseInsensitive,
                IgnoreInaccessible = false,
                AttributesToSkip = 0
            });
        }
        catch (Exception missing) when (missing is DirectoryNotFoundException or FileNotFoundException)
        {
            // A new profile does not have a cache directory yet.
            return 0;
        }

        long total = 0;
        foreach (var item in entries)
            total = checked(total + Visit(item, clear));
        // Measure again so new entries created during a clear are included.
        return clear ? Measure(root) : total;
    }

    private static long Visit(FileSystemInfo item, bool clear)
    {
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Cache links cannot be followed.");
        long bytes = 0;
        if (item is DirectoryInfo directory)
        {
            foreach (var child in directory.EnumerateFileSystemInfos())
                bytes = checked(bytes + Visit(child, clear));
        }
        else if (item is FileInfo file)
        {
            bytes = file.Length;
        }
        else
        {
            throw new IOException("Unsupported cache entry.");
        }
        if (clear) item.Delete();
        return bytes;
    }
}
