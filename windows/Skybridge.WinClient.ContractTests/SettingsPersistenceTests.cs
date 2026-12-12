using Skybridge.WinClient.Services;

internal static class SettingsPersistenceTests
{
    internal static readonly (string Name, Func<Task> Run)[] Cases =
    [
        ("unreadable or newer settings survive debounce and shutdown until explicit recovery", PreserveUntrusted),
        ("an idle or export-only instance cannot overwrite settings from another instance", IdleAndExport),
        ("settings import commits before publishing changes and fails if the target is locked", DurableImport),
        ("settings writers merge distinct preferences and reject competing edits", StaleWriters),
        ("independent processes preserve disjoint settings edits and report conflicts", ConcurrentProcesses),
        ("settings observers always see the complete appearance decision", CoherentAppearance),
        ("cache storage counts nested files and restricts clearing to the cache", CacheContents),
        ("busy storage returns an explicit bounded failure and can retry after release", WriterContention),
        ("late changes on disk cannot be replaced by defaults or stale delayed writes", LateReplacement),
        ("explicit reset retires the previous debounce callback without recreating a file", ResetBeforeDebounce),
    ];

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private static SettingsStore NewStore(DirectoryInfo root)
    {
        var store = new SettingsStore(root.FullName);
        Require(store.Save(new SkyBridgeSettings { Language = "ja" }).Succeeded, "Cannot prepare settings.");
        return store;
    }

    private static async Task PreserveUntrusted()
    {
        var root = Directory.CreateTempSubdirectory("desktop-settings-");
        try
        {
            var store = NewStore(root);
            var original = File.ReadAllBytes(store.FilePath);
            SettingsService locked;
            using (var held = File.Open(store.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                locked = new(store);
                Require(!locked.RuntimeTruth.Trusted, "Locked configuration was mistaken for a first launch.");
            }
            locked.Dispose();
            Require(File.ReadAllBytes(store.FilePath).SequenceEqual(original), "An unreadable profile was replaced on exit.");
            foreach (var content in new[] { "", "{corrupt", "{\"SchemaVersion\":1000}", "{\"Language\":\"unsupported\"}" })
            {
                File.WriteAllText(store.FilePath, content);
                using (var untrusted = new SettingsService(store))
                {
                    Require(!untrusted.RuntimeTruth.Trusted, "Bad profile was trusted.");
                    untrusted.Language = "en-US";
                    await Task.Delay(550);
                    Require(File.ReadAllText(store.FilePath) == content, "Delayed save replaced an unreadable profile.");
                    Require(!untrusted.ExportTo(store.FilePath), "Export cannot overwrite the live profile.");
                }
                Require(File.ReadAllText(store.FilePath) == content, "Shutdown replaced an unreadable profile.");
            }
            var backup = Path.Combine(root.FullName, "backup.json");
            File.WriteAllBytes(backup, original);
            using var restored = new SettingsService(store);
            Require(restored.ImportFrom(backup) && restored.RuntimeTruth.Trusted && restored.Language == "ja"
                && store.Load().Settings.Language == "ja", "An explicit valid import did not recover the profile.");
        }
        finally { root.Delete(true); }
    }

    private static Task IdleAndExport()
    {
        var root = Directory.CreateTempSubdirectory("desktop-settings-");
        try
        {
            var store = NewStore(root);
            var backup = Path.Combine(root.FullName, "export.json");
            using (var idle = new SettingsService(new SettingsStore(root.FullName)))
            using (var exporting = new SettingsService(new SettingsStore(root.FullName)))
            {
                using (var changed = new SettingsService(store)) changed.Language = "en-US";
                Require(exporting.ExportTo(backup), "Export failed.");
                Require(store.ImportFrom(backup).Settings.Language == "ja", "Export must use this instance's snapshot.");
                Require(store.Load().Settings.Language == "en-US", "Export overwrote a newer saved language.");
            }
            Require(store.Load().Settings.Language == "en-US", "Idle instance overwrote a newer saved language.");
            Require(!new SettingsStore(root.FullName).ExportTo(store.FilePath, new SkyBridgeSettings()).Succeeded,
                "Direct export replaced the active profile.");
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
    }

    private static async Task DurableImport()
    {
        var root = Directory.CreateTempSubdirectory("desktop-settings-");
        try
        {
            var store = NewStore(root);
            var source = Path.Combine(root.FullName, "backup.json");
            Require(store.ExportTo(source, new SkyBridgeSettings { Language = "zh-Hans" }).Succeeded, "Backup failed.");
            using var service = new SettingsService(store);
            int updates = 0;
            service.SettingsChanged += (_, _) =>
            {
                updates++;
                Require(store.Load().Settings.Language == "zh-Hans", "Settings were published before persistence.");
            };
            var original = File.ReadAllBytes(store.FilePath);
            using (var held = File.Open(store.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Require(!service.ImportFrom(source), "Import falsely succeeded while the destination was locked.");
                Require(service.RuntimeTruth.LastWriteStatus == SettingsStoreWriteStatus.IoFailure,
                    "The destination error was reported as a bad backup.");
            }
            await Task.Delay(550);
            Require(service.Language == "ja" && updates == 0 && File.ReadAllBytes(store.FilePath).SequenceEqual(original),
                "Failed import changed live effects or scheduled a later write.");
            Require(service.ImportFrom(source) && updates == 1 && service.Language == "zh-Hans", "Valid retry failed.");
            Require(new SettingsStore(root.FullName).Load().Settings.Language == "zh-Hans", "Import was not durable.");
            Require(!root.GetFiles("*.tmp").Any(), "Staged settings survived the transaction.");
        }
        finally { root.Delete(true); }
    }

    private static Task StaleWriters()
    {
        var root = Directory.CreateTempSubdirectory("desktop-settings-");
        try
        {
            var store = NewStore(root);
            using (var second = new SettingsService(new SettingsStore(root.FullName)))
            {
                using (var first = new SettingsService(store))
                {
                    first.Language = "en-US";
                    first.AppearanceMode = "light";
                }
                second.KeepSystemAwakeDuringTransfer = true;
            }
            var merged = store.Load();
            Require(merged.Trusted && merged.Settings.Language == "en-US" && merged.Settings.AppearanceMode == "light"
                && !merged.Settings.UseDarkMode && merged.Settings.KeepSystemAwakeDuringTransfer,
                "A disjoint settings change reverted another writer.");
            var stale = new SettingsService(new SettingsStore(root.FullName));
            using (var first = new SettingsService(store)) first.Language = "system";
            stale.Language = "zh-Hans";
            stale.Dispose();
            Require(stale.RuntimeTruth.LastErrorCode == "settings_write_conflict" && store.Load().Settings.Language == "system",
                "Competing edits must preserve the earlier commit and request a reload.");
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
    }

    private static Task CoherentAppearance()
    {
        var root = Directory.CreateTempSubdirectory("desktop-settings-");
        try
        {
            var store = NewStore(root);
            using var service = new SettingsService(store);
            int changes = 0;
            service.SettingsChanged += (_, _) =>
            {
                var snapshot = service.Snapshot;
                Require(snapshot.AppearanceMode == (snapshot.UseDarkMode ? "dark" : "light"),
                    "An effect observed two conflicting appearance values.");
                changes++;
            };
            service.AppearanceMode = "light";
            service.UseDarkMode = true;
            Require(changes == 4, "Appearance or compatibility notification was dropped.");
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
    }

    private static Task CacheContents()
    {
        var root = Directory.CreateTempSubdirectory("desktop-settings-");
        try
        {
            var store = NewStore(root);
            Require(SettingsCache.Measure(root.FullName) == 0, "A fresh profile reported cached data.");
            var nested = root.CreateSubdirectory("Cache1").CreateSubdirectory("nested");
            File.WriteAllBytes(Path.Combine(nested.FullName, "piece"), new byte[67]);
            File.WriteAllBytes(Path.Combine(root.FullName, "cache-index"), new byte[11]);
            Require(SettingsCache.Measure(root.FullName) == 78, "Wrong measured cache size.");
            Require(SettingsCache.Measure(root.FullName, clear: true) == 0 && root.GetFileSystemInfos("cache*").Length == 0
                && !Directory.Exists(nested.FullName) && store.Load().Settings.Language == "ja",
                "Cache clearing missed data or changed the active profile.");
            if (!OperatingSystem.IsWindows())
            {
                var link = Path.Combine(root.FullName, "cache-external");
                File.CreateSymbolicLink(link, store.FilePath);
                foreach (bool clear in new[] { false, true })
                {
                    try { SettingsCache.Measure(root.FullName, clear); }
                    catch (IOException) { continue; }
                    throw new InvalidOperationException("A redirected cache entry was treated as local data.");
                }
                Require(File.Exists(link) && store.Load().Settings.Language == "ja", "Redirected data was modified.");
            }
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
    }

    private static async Task WriterContention()
    {
        var root = Directory.CreateTempSubdirectory("desktop-settings-");
        try
        {
            var store = NewStore(root);
            var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var service = new SettingsService(store))
            {
                service.PersistenceFailed += reason => changed.TrySetResult(reason);
                using (File.Open(store.FilePath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    service.Language = "en-US";
                    var code = await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Require(code == "settings_save_io_failure" && store.Load().Settings.Language == "ja",
                        "The delayed writer ignored the lease or did not surface the error.");
                }
            }
            Require(store.Load().Settings.Language == "en-US" && !root.GetFiles("*.tmp").Any(),
                "Exit did not flush the still-pending edit after contention ended.");
        }
        finally { root.Delete(true); }
    }

    internal static async Task OtherWriter()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var root = new DirectoryInfo(Environment.CurrentDirectory);
        Require(root.Name.StartsWith("desktop-concurrent-settings-", StringComparison.Ordinal), "Missing isolated profile.");
        var store = new SettingsStore(root.FullName);
        var baseline = store.Load();
        Require(baseline.Trusted && baseline.Settings.Language == "ja", "Missing initial settings.");
        Console.WriteLine("ready");
        var operation = await Console.In.ReadLineAsync(limit.Token);
        var next = baseline.Settings.Clone();
        if (operation == "appearance") next.AppearanceMode = "system";
        else if (operation == "competing") next.Language = "zh-Hans";
        else throw new InvalidDataException("Unexpected test operation.");
        Console.WriteLine(store.Save(next, baseline).Status);
    }

    private static async Task ConcurrentProcesses()
    {
        foreach (var operation in new[] { "appearance", "competing" })
        {
            var root = Directory.CreateTempSubdirectory("desktop-concurrent-settings-");
            try
            {
                var store = NewStore(root);
                var baseline = store.Load();
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                using var child = new System.Diagnostics.Process();
                var start = child.StartInfo;
                start.FileName = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test host.");
                start.UseShellExecute = false;
                start.CreateNoWindow = true;
                start.WorkingDirectory = root.FullName;
                if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(SettingsPersistenceTests).Assembly.Location);
                start.ArgumentList.Add("--settings-other-writer");
                start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
                Require(child.Start(), "Cannot launch the independent settings writer.");
                var error = child.StandardError.ReadToEndAsync();
                try
                {
                    Require(await child.StandardOutput.ReadLineAsync(limit.Token) == "ready", "Second writer failed to load settings.");
                    var next = baseline.Settings.Clone();
                    next.Language = "en-US";
                    await child.StandardInput.WriteLineAsync(operation);
                    var first = store.Save(next, baseline);
                    var second = await child.StandardOutput.ReadLineAsync(limit.Token);
                    await child.WaitForExitAsync(limit.Token);
                    Require(child.ExitCode == 0 && (await error).Length == 0, "The second writer failed.");
                    var actual = store.Load();
                    Require(actual.Trusted && !root.GetFiles("*.tmp").Any(), "Corrupt or incomplete commit.");
                    if (operation == "appearance")
                        Require(first.Succeeded && second == "Saved" && actual.Settings.Language == "en-US"
                            && actual.Settings.AppearanceMode == "system", "A disjoint concurrent edit was lost.");
                    else
                        Require(first.Succeeded && second == "Conflict" && actual.Settings.Language == "en-US"
                            || first.Status == SettingsStoreWriteStatus.Conflict && second == "Saved" && actual.Settings.Language == "zh-Hans",
                            "Two competing commits were accepted or both were lost.");
                }
                finally
                {
                    if (!child.HasExited)
                    {
                        child.Kill();
                        await child.WaitForExitAsync();
                    }
                }
            }
            finally { root.Delete(true); }
        }
    }

    private static Task LateReplacement()
    {
        var root = Directory.CreateTempSubdirectory("desktop-settings-");
        try
        {
            var store = NewStore(root);
            var service = new SettingsService(store) { Language = "en-US" };
            File.WriteAllText(store.FilePath, "{\"SchemaVersion\":999}");
            service.Dispose();
            Require(store.Load().Status == SettingsStoreLoadStatus.SchemaMismatch && service.RuntimeTruth.LastErrorCode.Length > 0,
                "A pending user change overwrote a newer schema.");
            var current = NewStore(root);
            using (var stale = new SettingsService(current) { Language = "en-US" })
                Require(new SettingsStore(root.FullName).Reset().Succeeded, "Another instance failed to reset.");
            Require(!File.Exists(store.FilePath), "A pending write resurrected a removed profile.");
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
    }

    private static async Task ResetBeforeDebounce()
    {
        var root = Directory.CreateTempSubdirectory("desktop-settings-");
        try
        {
            var store = NewStore(root);
            using (var service = new SettingsService(store) { Language = "en-US" })
            {
                Require(service.Reset(), "Explicit reset failed.");
                Require(service.Language == "system" && service.RuntimeTruth.Trusted, "Reset did not update the model.");
                await Task.Delay(550);
                Require(!File.Exists(store.FilePath), "Reset did not retire the scheduled write.");
            }
            Require(!File.Exists(store.FilePath), "Dispose recreated the deleted settings.");
        }
        finally { root.Delete(true); }
    }
}
