using System.Diagnostics;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.FileTransfer;
using Skybridge.WinClient.Services.Audio;
using Skybridge.WinClient.Services.RemoteControl;

internal static class ShellInteractionTests
{
    internal static readonly (string Name, Func<Task> Run)[] Cases =
    [
        ("notification center opens the real surface and bounds unread history", NotificationsAsync),
        ("transfer notifications distinguish repeated files and do not replay after clear", TransfersAsync),
        ("late transfer snapshots cannot rearm cleared, muted or newer notifications", DelayedTransferNotificationsAsync),
        ("recent connections omit active, remembered and other-account peers", RecentDevicesAsync),
        ("clearing offline history preserves active, known, rediscovered and newly reconnected devices", ClearOfflineAsync),
        ("file batches append distinct selections and retain their authenticated recipient until cleared", DraftAsync),
        ("media preview follows the 24 Mac file extensions without changing a pending transfer", PreviewAsync),
        ("transfer history survives restart and respects clear and opt-out ordering", HistoryAsync),
        ("clearing a full transfer archive survives reopen and leaves received files intact", FullHistoryAsync),
        ("appearance menu and settings share persisted theme ownership", AppearanceAsync),
        ("animation and glass switches survive a restart independently of the selected scene", EffectsAsync),
        ("desktop performance choices persist and detailed logging restores the selected level", PerformanceAndLoggingAsync),
        ("legacy dark setting survives migration and invalid backgrounds are rejected", MigrationAsync)
    ];

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static Task RecentDevicesAsync()
    {
        var authority = SessionAuthority.ForSupabaseProject("https://test.example");
        var owner = new AccountAudioAuthorization(new(authority, "subject", "tenant"));
        var other = new AccountAudioAuthorization(new(authority, "other", "tenant"));
        var recent = new RecentDeviceConnections();
        var end = new TaskCompletionSource();
        recent.Observe(owner, "first", "one", "Laptop", end.Task);
        Check(recent.Read(owner, []).Count == 0, "An active device was displayed as disconnected.");
        end.SetResult();
        Check(recent.Read(other, []).Count == 0 && recent.Read(owner, []).Single().DeviceId == "first", "Recent connection crossed an account.");
        recent.Observe(owner, "second", "two", "Laptop", Task.FromResult(0));
        Check(recent.Read(owner, [new("first", "Laptop", "one", false, false, true)]).Single().DeviceId == "second",
            "Equal display names merged distinct devices or a remembered peer was duplicated.");
        owner.Revoke();
        Check(recent.Read(owner, []).Count == 0, "A revoked account exposed a recent peer.");
        return Task.CompletedTask;
    }

    private static Task ClearOfflineAsync()
    {
        var scope = new AudioAccountScope(SessionAuthority.ForSupabaseProject("https://test.example"), "subject", "tenant");
        var account = new AccountAudioAuthorization(scope);
        var other = new AccountAudioAuthorization(scope);
        var recent = new RecentDeviceConnections();
        foreach (string id in new[] { "nearby-device", "marked-device", "removed-device", "fresh-device", "active-device", "removed-device" })
        {
            var visit = new TaskCompletionSource();
            recent.Observe(account, id, "signer", "Same name", visit.Task);
            visit.SetResult();
        }
        var shown = recent.Read(account, []);
        Check(shown.Count == 5, "Expected a deduplicated display.");
        recent.Observe(other, "removed-device", "signer", "Same name", Task.CompletedTask);
        var fresh = new TaskCompletionSource();
        recent.Observe(account, "fresh-device", "signer", "Same name", fresh.Task);
        fresh.SetResult();
        var active = new TaskCompletionSource();
        recent.Observe(account, "active-device", "signer", "Same name", active.Task);
        RemoteControlIdentityStore.RememberedPeer[] known = [new("id:marked-device", "Same name", "signer", false, false, true)];
        var count = recent.ClearOffline(account, shown, known, ["id:nearby-device"]);
        Check(count == 1 && recent.ClearOffline(account, shown, known, ["id:nearby-device"]) == 0,
            "Clear removed an active replacement or reused stale history.");
        Check(recent.Read(account, known, ["nearby-device"]).Single().DeviceId == "fresh-device" &&
            recent.Read(other, []).Single().DeviceId == "removed-device", "Clearing history crossed an account or lost a fresh visit.");
        active.SetResult();
        Check(recent.Read(account, []).Select(d => d.DeviceId).ToHashSet().SetEquals(
            ["active-device", "fresh-device", "marked-device", "nearby-device"]), "Old duplicates reappeared or protected history disappeared.");
        account.Revoke();
        try
        {
            recent.ClearOffline(account, shown, [], []);
            throw new InvalidOperationException("A revoked account accepted a history change.");
        }
        catch (AudioAccountRevokedException)
        {
            Check(recent.Read(other, []).Count == 1, "A revoked account cleared a replacement account.");
        }
        return Task.CompletedTask;
    }

    private static Task PreviewAsync()
    {
        var draft = new FileSelectionDraft();
        string Local(string name) => Path.GetFullPath(name);
        foreach (var (kind, group) in new[]
        {
            (DraftMediaKind.Image, "jpg jpeg png gif bmp tiff tif heic heif webp"),
            (DraftMediaKind.Video, "mp4 mov avi mkv wmv flv m4v"),
            (DraftMediaKind.Audio, "mp3 wav aac flac m4a aiff aif")
        })
        {
            foreach (var extension in group.Split(' '))
            {
                var path = Local("待传送." + extension.ToUpperInvariant());
                Check(draft.TryAdd([path], false), "Failed to stage a supported media file.");
                var item = draft.Files.Last();
                Check(item.MediaKind == kind && item.CanPreview && !new DraftFile(path, true).CanPreview,
                    "A folder acquired a preview, or the selected item lost its media type.");
            }
        }
        var original = draft.Files;
        draft.Bind("peer", "signer");
        draft.MarkDeliveryUnconfirmed(original[0]);
        foreach (var name in new[] { ".jpg", "photo.jpeg.exe", "archive.zip", "list.m3u8", "note", "video.mp4.txt" })
            Check(!new DraftFile(Local(name), false).CanPreview, "Unrelated file received media controls.");
        Check(original.Count == 24 && draft.Files.All(file => file.CanPreview) &&
            draft.Files.Zip(original).All(pair => ReferenceEquals(pair.First, pair.Second)) &&
            draft.NeedsReceiptCheck && !draft.Accepts("other", "signer"), "Preview eligibility mutated a pending transfer.");
        draft.Remove(original[0]);
        Check(draft.TryAdd([original[0].Path], false) && !ReferenceEquals(draft.Files.Last(), original[0]),
            "Re-adding a path revived its retired selection.");
        return Task.CompletedTask;
    }

    private static Task DraftAsync()
    {
        var draft = new FileSelectionDraft();
        string A(string name) => Path.Combine(Path.GetTempPath(), name);
        Check(draft.TryAdd([A("first")], false) && draft.TryAdd([A("second"), A("first")], false)
            && draft.Files.Select(f => f.Name).SequenceEqual(["first", "second"]), "Selected files were replaced, duplicated, or reordered.");
        Check(!draft.TryAdd([A("folder")], true) && !draft.TryAdd(["relative"], false)
            && !draft.TryAdd(Enumerable.Range(0, 64).Select(i => A(i.ToString())).ToArray(), false)
            && draft.Files.Count == 2, "Invalid selection changed the pending batch.");
        draft.Bind("peer", "signer");
        draft.Remove(draft.Files[0]);
        Check(!draft.NeedsReceiptCheck && !draft.Accepts("peer", "different") && !draft.Accepts("other", "signer"), "First receipt released the remaining batch's owner.");
        draft.MarkDeliveryUnconfirmed(draft.Files[0]);
        Check(draft.NeedsReceiptCheck && draft.TryAdd([A("third")], false) && draft.NeedsReceiptCheck,
            "Appending lost the uncertain delivery.");
        draft.ConfirmRecipientChecked();
        Check(!draft.NeedsReceiptCheck && !draft.Accepts("different", "signer"), "Receipt confirmation released the pinned recipient.");
        draft.Clear();
        Check(draft.Files.Count == 0 && !draft.NeedsReceiptCheck && draft.Accepts("other", "signer")
            && draft.TryAdd([A("folder")], true) && draft.Files.Single().IsFolder, "Clear did not release the draft and its owner.");
        return Task.CompletedTask;
    }

    private static async Task HistoryAsync()
    {
        var directory = Directory.CreateTempSubdirectory("skybridge-history-");
        try
        {
            var archive = new FileTransferHistoryArchive(directory.FullName);
            var item = new FileTransferHistoryItem("first.txt", "Sent", new string('a', 64), "verified", "one", 12);
            await archive.SetEnabledAsync(true);
            archive.Record(item);
            await archive.DrainAsync();
            var reopened = new FileTransferHistoryArchive(directory.FullName);
            await reopened.SetEnabledAsync(true);
            Check(reopened.Snapshot().Entries.SequenceEqual([item]), "Relaunched history lost the verified transfer.");
            reopened.Record(item with { Name = "second.txt", TransferId = "two" });
            await reopened.ClearAsync();
            Check(reopened.Snapshot() is { Entries.Count: 0, Error: null }, "Clear did not follow the pending append.");
            reopened.Record(item);
            await reopened.SetEnabledAsync(false);
            reopened.Record(item with { Name = "private.txt" });
            await reopened.SetEnabledAsync(true);
            Check(reopened.Snapshot() is { Entries.Count: 0, Error: null }, "Re-enabling retention resurrected a private or cleared transfer.");
            var path = Path.Combine(directory.FullName, "transfer-history.json");
            await File.WriteAllTextAsync(path, "broken");
            var damaged = new FileTransferHistoryArchive(directory.FullName);
            await damaged.SetEnabledAsync(true);
            damaged.Record(item);
            await damaged.DrainAsync();
            Check(damaged.Snapshot().Error is not null && await File.ReadAllTextAsync(path) == "broken", "Loading or appending masked corrupt history.");
            await damaged.ClearAsync();
            Check(!File.Exists(path) && damaged.Snapshot().Error is null, "Explicit clear could not recover a corrupt history.");
            damaged.Record(item);
            await damaged.DrainAsync();
            Check(damaged.Snapshot().Entries.SequenceEqual([item]), "Clear suppressed a later transfer.");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task FullHistoryAsync()
    {
        var directory = Directory.CreateTempSubdirectory("skybridge-completed-");
        try
        {
            var archive = new FileTransferHistoryArchive(directory.FullName);
            await archive.SetEnabledAsync(true);
            var entries = new List<FileTransferHistoryItem>();
            for (int i = 0; i <= 100; ++i)
            {
                string name = $"received-{i}.bin";
                string path = Path.Combine(directory.FullName, name);
                var bytes = BitConverter.GetBytes(i);
                await File.WriteAllBytesAsync(path, bytes);
                var item = new FileTransferHistoryItem(name, "Received",
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), path, $"transfer-{i}", bytes.Length);
                entries.Add(item);
                archive.Record(item);
                if (i == 99) await archive.DrainAsync();
            }
            await archive.DrainAsync();
            var full = archive.Snapshot();
            Check(full.Error is null && full.Entries.SequenceEqual(entries.Skip(1).Reverse()),
                "Capacity did not evict only the oldest transfer");
            await archive.ClearAsync();
            Check(archive.Snapshot() is { Entries.Count: 0, Error: null }, "Clear left earlier terminal events in the live archive");
            var reopened = new FileTransferHistoryArchive(directory.FullName);
            await reopened.SetEnabledAsync(true);
            Check(reopened.Snapshot() is { Entries.Count: 0, Error: null }, "Reopening resurrected cleared records");
            foreach (var entry in entries)
            {
                var bytes = await File.ReadAllBytesAsync(entry.Detail);
                Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) == entry.FileHash,
                    "Clearing history changed the received file");
            }
            var completed = entries[^1] with { TransferId = "completed-after-clear" };
            reopened.Record(completed);
            await reopened.DrainAsync();
            Check(reopened.Snapshot().Entries.SequenceEqual([completed]), "Late completion invalidated the previous clear");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static Task NotificationsAsync()
    {
        int opened = 0;
        var center = new WorkspaceNotificationCenter(() => opened++);
        for (int i = 0; i < 125; i++) center.Add("Event " + i, "Actual event detail", "\uE73E");
        Check(center.Items.Count == 100 && center.UnreadCount == 100 && center.Items[0].Title == "Event 124", "History must retain only the newest bounded events.");
        center.OpenNotifications();
        Check(opened == 1 && center.UnreadCount == 100, "Opening intent must not claim items were read before the popup is visible.");
        center.SetOpen(true);
        center.Add("Visible event", "Detail", "\uE73E");
        Check(center.UnreadCount == 0, "Visible notifications should be read.");
        center.SetOpen(false);
        center.Add("New event", "Detail", "\uE73E");
        Check(center.UnreadCount == 1, "New event must restore the badge.");
        center.Clear();
        Check(center.IsEmpty && center.UnreadCount == 0, "Clear must update list and badge together.");
        var failure = new WorkspaceNotificationCenter(() => throw new InvalidOperationException("surface failed"));
        try { failure.OpenNotifications(); throw new Exception("A failed popup was reported as opened."); }
        catch (InvalidOperationException error) { Check(error.Message == "surface failed", "Original popup error was lost."); }
        return Task.CompletedTask;
    }

    private static Task DelayedTransferNotificationsAsync()
    {
        foreach (bool delayed in new[] { true, false })
        foreach (bool clearAgain in new[] { false, true })
        for (int repeat = 0; repeat < 3; ++repeat)
        {
            var center = new WorkspaceNotificationCenter(() => { });
            var first = new FileTransferHistoryItem("first.txt", "Received", "hash", "verified");
            var second = new FileTransferHistoryItem("second.txt", "Sent", "hash", "verified");
            var third = new FileTransferHistoryItem("third.txt", "Sent", "hash", "verified");
            int events = 0;
            center.NotificationAdded += _ => events++;
            void Deliver(params FileTransferHistoryItem[] entries) => center.ObserveTransfers(entries, k => k, true);

            Deliver();
            Deliver(first);
            Deliver(first);
            center.Clear();
            if (!delayed) Deliver(first);
            Deliver(second, first);
            if (clearAgain) center.Clear();
            if (delayed) Deliver(first);
            Deliver(third, second, first);
            Check(events == 3 && center.UnreadCount == (clearAgain ? 1 : 2) && center.Items.Count == center.UnreadCount,
                $"Late snapshot replayed an event (delayed={delayed}, cleared={clearAgain}, events={events}, unread={center.UnreadCount}).");
            Check(center.Items[0].Detail.StartsWith("third.txt", StringComparison.Ordinal), "Latest completion lost its position");
            var muted = new FileTransferHistoryItem("muted", "Failed", "", "interrupted");
            center.ObserveTransfers([muted], k => k, false);
            Deliver();
            Deliver(muted, second);
            Check(events == 3, "A stale empty snapshot revived a previously muted event");
            FileTransferHistoryItem sameFileAgain = third with { };
            Deliver(sameFileAgain, sameFileAgain);
            Check(events == 4, "Duplicated references or identical files were counted incorrectly");
        }
        return Task.CompletedTask;
    }

    private static Task TransfersAsync()
    {
        var center = new WorkspaceNotificationCenter(() => { });
        var sent = new FileTransferHistoryItem("same.txt", "Sent", "hash", "verified");
        var sameFileAgain = new FileTransferHistoryItem("same.txt", "Sent", "hash", "verified");
        center.ObserveTransfers([sent], key => key, enabled: true);
        center.ObserveTransfers([sent], key => key, enabled: true);
        Check(center.Items.Count == 1, "Progress snapshots replayed a terminal event.");
        center.Clear();
        center.ObserveTransfers([sent], key => key, enabled: true);
        Check(center.Items.Count == 0, "Cleared history was replayed.");
        center.ObserveTransfers([sameFileAgain, sent], key => key, enabled: true);
        Check(center.Items.Count == 1, "A second real transfer of identical bytes must notify.");
        var failed = new FileTransferHistoryItem("other.txt", "Failed", "", "Connection closed");
        center.ObserveTransfers([failed, sameFileAgain, sent], key => key, enabled: false);
        center.ObserveTransfers([failed, sameFileAgain, sent], key => key, enabled: true);
        Check(center.Items.Count == 1, "Re-enabling notifications must not replay muted events.");
        var nextFailure = new FileTransferHistoryItem("other.txt", "Failed", "", "Connection closed");
        center.ObserveTransfers([nextFailure], key => key, enabled: true);
        Check(center.Items[0].Title == "NotificationsTransferFailed" && center.Items[0].Detail.Contains("Connection closed"), "Real transfer failure was not retained.");
        return Task.CompletedTask;
    }

    private static async Task AppearanceAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "skybridge-shell-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SettingsStore(directory);
            using (var settings = new SettingsService(store))
            {
                int menus = 0;
                var preference = new SettingsThemePreferenceClient(settings);
                var client = new TopBarStatusClient(new WorkspaceNotificationCenter(() => { }), preference, () => menus++);
                settings.AppearanceMode = "system";
                await client.BuildThemeActionAsync();
                Check(menus == 1 && settings.AppearanceMode == "system", "Opening the menu must not cycle or mutate the theme.");
                settings.AppearanceMode = "light";
                settings.BackgroundTheme = "aurora";
                Check(preference.CurrentStatus == TopBarStatusClient.LightThemeStatus, "Top bar and settings disagreed about appearance.");
                Check(store.Save(settings.Snapshot).Succeeded, "Settings were not saved.");
            }
            using var restored = new SettingsService(store);
            Check(restored.AppearanceMode == "light" && restored.BackgroundTheme == "aurora", "Appearance did not survive relaunch.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static Task EffectsAsync()
    {
        var root = Directory.CreateTempSubdirectory("skybridge-effects-");
        try
        {
            var store = new SettingsStore(root.FullName);
            File.WriteAllText(store.FilePath, """{"SchemaVersion":1,"BackgroundTheme":"aurora","EnableAnimations":false,"EnableGlassEffects":true}""");
            using (var settings = new SettingsService(store))
                Check(store.Save(settings.Snapshot).Succeeded, "Could not save appearance choices.");
            using var read = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(store.FilePath));
            Check(read.RootElement.TryGetProperty("EnableAnimations", out var motion) && motion.ValueKind == System.Text.Json.JsonValueKind.False &&
                  read.RootElement.TryGetProperty("EnableGlassEffects", out var glass) && glass.ValueKind == System.Text.Json.JsonValueKind.True,
                "Appearance settings discarded the animation and glass choices.");

            string export = Path.Combine(root.FullName, "preferences.json");
            using (var settings = new SettingsService(store))
            {
                Check(settings.BackgroundTheme == "aurora" && !settings.EnableAnimations && settings.EnableGlassEffects,
                    "Loading a paused scene changed its material.");
                var changed = new List<string?>();
                settings.PropertyChanged += (_, change) => changed.Add(change.PropertyName);
                settings.EnableAnimations = true;
                settings.EnableGlassEffects = false;
                settings.EnableGlassEffects = false;
                Check(changed.SequenceEqual([nameof(settings.EnableAnimations), nameof(settings.EnableGlassEffects)]),
                    "An appearance switch did not send exactly one notification.");
                Check(settings.ExportTo(export), "Could not export the appearance preferences.");
            }
            using var restored = new SettingsService(store);
            Check(restored.EnableAnimations && !restored.EnableGlassEffects && restored.BackgroundTheme == "aurora",
                "Disabling glass changed motion or the wallpaper after restart.");
            Check(restored.Reset() && restored.EnableAnimations && restored.EnableGlassEffects,
                "Reset did not restore the default presentation.");
            Check(restored.ImportFrom(export) && restored.EnableAnimations && !restored.EnableGlassEffects &&
                restored.BackgroundTheme == "aurora", "Import changed the two user preferences.");
            File.WriteAllText(export, """{"SchemaVersion":1,"EnableGlassEffects":"false"}""");
            Check(!restored.ImportFrom(export) && !restored.EnableGlassEffects && restored.BackgroundTheme == "aurora",
                "An invalid switch replaced the active settings.");
            File.WriteAllText(export, """{"SchemaVersion":1,"AppearanceMode":"light","BackgroundTheme":"deepSpace"}""");
            Check(restored.ImportFrom(export) && restored.EnableAnimations && restored.EnableGlassEffects &&
                restored.AppearanceMode == "light" && restored.BackgroundTheme == "deepSpace",
                "A legacy profile lost its appearance choices.");
            foreach (bool app in new[] { true, false })
                foreach (bool system in new[] { true, false })
                {
                    bool allowed = WeatherPresentationPolicy.MotionAllowed(app, system);
                    Check(allowed == (app && system), "The user's or system's motion preference was ignored.");
                    Check(WeatherPresentationPolicy.ShouldAnimateScene(false, 2, true, allowed) == allowed &&
                        !WeatherPresentationPolicy.ShouldAnimateScene(true, 0, false, allowed),
                        "A paused or hidden scene kept its rendering loop.");
                }
        }
        finally { root.Delete(recursive: true); }
        return Task.CompletedTask;
    }

    private static Task PerformanceAndLoggingAsync()
    {
        var root = Directory.CreateTempSubdirectory("skybridge-presentation-");
        var previous = WindowsRuntimeLog.MinimumLevel;
        try
        {
            var store = new SettingsStore(root.FullName);
            var failures = new List<string>();
            foreach (string mode in new[] { "extreme", "balanced", "powerSaving" })
            {
                var written = store.Save(new SkyBridgeSettings { PerformanceMode = mode, EnableGlassEffects = false });
                var read = store.Load();
                if (!written.Succeeded || !read.Succeeded || read.Settings.PerformanceMode != mode || read.Settings.EnableGlassEffects)
                    failures.Add("performance mode " + mode);
            }
            WindowsRuntimeLog.Apply("Warning", verbose: true);
            if (WindowsRuntimeLog.MinimumLevel != WindowsLogLevel.Debug) failures.Add("verbose threshold");
            WindowsRuntimeLog.Apply("Warning", verbose: false);
            if (WindowsRuntimeLog.MinimumLevel != WindowsLogLevel.Warning) failures.Add("restored warning level");
            WindowsRuntimeLog.Apply("Critical", verbose: false);
            if (WindowsRuntimeLog.MinimumLevel != WindowsLogLevel.Critical) failures.Add("critical threshold");
            Check(failures.Count == 0, "Appearance or diagnostics mismatch: " + string.Join(", ", failures));
            foreach (var (mode, fps) in new[] { ("extreme", 60), ("balanced", 30), ("powerSaving", 15) })
            {
                Check(WeatherPresentationPolicy.FrameLimit(mode, false) == fps &&
                    WeatherPresentationPolicy.FrameLimit(mode, true) == 15, "Wrong scene rate or power policy.");
            }
            foreach (var (oldValue, mode) in new[] { ("performance", "extreme"), ("battery", "powerSaving") })
            {
                File.WriteAllText(store.FilePath, $$"""{"SchemaVersion":1,"PerformanceMode":"{{oldValue}}","LogLevel":"Warning"}""");
                using var settings = new SettingsService(store);
                Check(settings.PerformanceMode == mode && settings.LogLevel == "Warning" &&
                      store.Save(settings.Snapshot).Succeeded, "Legacy performance choice was lost.");
            }
            Check(!store.Save(new SkyBridgeSettings { PerformanceMode = "unknown" }).Succeeded, "Invalid mode accepted.");

            using var output = new StringWriter();
            using var listener = new TextWriterTraceListener(output);
            Trace.Listeners.Add(listener);
            try
            {
                foreach (var level in new[] { WindowsLogLevel.Info, WindowsLogLevel.Warning, WindowsLogLevel.Error,
                    WindowsLogLevel.Debug, WindowsLogLevel.Critical, WindowsLogLevel.Trace })
                {
                    foreach (bool verbose in new[] { false, true, false })
                    {
                        output.GetStringBuilder().Clear();
                        WindowsRuntimeLog.Apply(level.ToString(), verbose);
                        var minimum = verbose ? WindowsLogLevel.Debug : level;
                        foreach (var emit in Enum.GetValues<WindowsLogLevel>())
                            WindowsRuntimeLog.Write(emit, "ThresholdProbe", "sample-" + emit);
                        listener.Flush();
                        var events = output.ToString().Split(Environment.NewLine)
                            .Where(line => line.Contains("[ThresholdProbe]", StringComparison.Ordinal)).ToArray();
                        var expected = Enum.GetValues<WindowsLogLevel>().Where(emit => emit >= minimum && emit != WindowsLogLevel.None);
                        Check(events.Select(line => line.Split("sample-")[^1]).SequenceEqual(expected.Select(emit => emit.ToString())),
                            $"Unexpected events at {level} with detailed logging {verbose}.");
                    }
                }
            }
            finally { Trace.Listeners.Remove(listener); }
        }
        finally
        {
            WindowsRuntimeLog.MinimumLevel = previous;
            root.Delete(recursive: true);
        }
        return Task.CompletedTask;
    }

    private static Task MigrationAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "skybridge-shell-migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SettingsStore(directory);
            Check(store.Save(new SkyBridgeSettings { UseDarkMode = false }).Succeeded, "Legacy settings setup failed.");
            using var service = new SettingsService(store);
            Check(service.AppearanceMode == "light" && service.BackgroundTheme == "weather", "Legacy explicit appearance or weather changed on upgrade.");
            Check(!store.Save(new SkyBridgeSettings { AppearanceMode = "unknown" }).Succeeded, "Invalid appearance was accepted.");
            Check(!store.Save(new SkyBridgeSettings { BackgroundTheme = "custom" }).Succeeded, "Custom mode without an image was accepted.");
            Check(!store.Save(new SkyBridgeSettings { BackgroundTheme = "unknown" }).Succeeded, "Invalid background was accepted.");
        }
        finally { Directory.Delete(directory, recursive: true); }
        return Task.CompletedTask;
    }
}
