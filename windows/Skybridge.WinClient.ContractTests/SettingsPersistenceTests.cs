using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.RemoteControl;

internal static class SettingsPersistenceTests
{
    internal static readonly (string Name, Func<Task> Run)[] Cases =
    [
        ("AirPlay listings hide hardware identifiers, filter names and retain no SkyBridge connection authority", AirPlayListings),
        ("AirPlay preferences persist without changing receiver trust or starting discovery", AirPlayPreferences),
        ("desktop UDP and sound settings revoke only the corresponding resource owners", AudioPermission),
        ("WebRTC file permission cannot survive a disable, restore, untrusted write or disposal", RemoteFilePermission),
        ("desktop presets publish complete settings and the active profile stays isolated", DesktopPresets),
        ("all Mac desktop frame targets are saved and requested without rounding to a preset", DesktopFrameTargets),
        ("the full pointer gain range survives startup with the chosen scroll and context controls", DesktopInteraction),
        ("invalid desktop budgets, sizes and gains cannot start a session", InvalidDesktopChoices),
        ("every selectable desktop size, frame rate and compression profile survives a restart", DesktopChoices),
        ("unreadable or newer settings survive debounce and shutdown until explicit recovery", PreserveUntrusted),
        ("an idle or export-only instance cannot overwrite settings from another instance", IdleAndExport),
        ("settings import commits before publishing changes and fails if the target is locked", DurableImport),
        ("settings writers merge distinct preferences and reject competing edits", StaleWriters),
        ("independent processes preserve disjoint settings edits and report conflicts", ConcurrentProcesses),
        ("settings observers always see the complete appearance decision", CoherentAppearance),
        ("cache storage counts nested files and restricts clearing to the cache", CacheContents),
        ("busy storage returns an explicit bounded failure and can retry after release", WriterContention),
        ("invalid retry limits never block persistence of an unrelated preference", BoundedRetries),
        ("settings replacement preserves a byte order mark and all complete bytes", ReplaceWithBom),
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

    private static async Task AirPlayListings()
    {
        static WindowsDnsSdResolvedTxtRecord Ad(string service, string name, string text = "") =>
            new(service, text, $"{name}.{service}.local.", "test.invalid.", 7000);
        WindowsDnsSdResolvedTxtRecord[] rows =
        [
            Ad("_airplay._tcp", "Office", "model=AppleTV14,1"),
            Ad("_raop._tcp", "112233445566@Office"),
            Ad("_raop._tcp", "334455667788@Study", "am=AudioAccessory5,1"),
            Ad("_companion-link._tcp", "Dining HomePod"),
            Ad("_homekit._tcp", "Unknown accessory"),
            Ad("_airplay._tcp", "Other\nReceiver\u202E"),
            Ad("_homekit._tcp", "Living room Apple TV")
        ];
        var display = AirPlayCatalog.Project(new(rows, []));
        Require(display.Select(r => r.Name).SequenceEqual(["Dining HomePod", "Living room Apple TV", "Office", "OtherReceiver", "Study"]),
            "Expected five distinct labels without RAOP hardware identifiers or layout controls.");
        Require(display.Count(r => r.Visible(false, false)) == 2 &&
            display.Count(r => r.Visible(true, false)) == 4 && display.Count(r => r.Visible(false, true)) == 3,
            "Receiver category switches did not operate on the actual announcements.");
        Require(!AirPlayCatalog.Supports(SkyBridgeProtocolConstants.TcpControlDnsSdService) &&
            !AirPlayCatalog.Matches("_airplay._tcp", "A._raop._tcp.local") &&
            !AirPlayCatalog.Matches("_airplay._tcp", "B._airplay._tcp.local.invalid") &&
            AirPlayCatalog.Matches("_airplay._tcp", "C._AirPlay._TCP.LoCaL"),
            "Unrelated registrations were treated as AirPlay devices.");
        foreach (var bad in new WindowsDnsSdBrowseSnapshot[]
        {
            new([Ad("_skybridge._tcp", "Not a receiver")], []),
            new(Enumerable.Repeat(rows[0], AirPlayCatalog.Limit + 1).ToArray(), []),
            new([], [new("Native browse", "unavailable", "missing")])
        })
        {
            try { _ = AirPlayCatalog.Project(bad); }
            catch (Exception e) when (e is InvalidOperationException or InvalidDataException) { continue; }
            throw new InvalidOperationException("A failed or oversized catalog was presented as a completed scan.");
        }
        var cancelled = false;
        try { await AirPlayCatalog.BrowseAsync(new NativeWindowsDnsSdBrowseClient(), 1, new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        Require(cancelled, "An already cancelled request started service discovery.");
    }

    private static Task AirPlayPreferences()
    {
        var root = Directory.CreateTempSubdirectory("airplay-settings-");
        try
        {
            var store = NewStore(root);
            using (var settings = new SettingsService(store))
            {
                Require(!settings.AutoDiscoverAppleTv && settings.ShowHomePodDevices && settings.ShowThirdPartyAirPlayDevices,
                    "Automatic searching must be opt-in.");
                settings.AutoDiscoverAppleTv = true;
                settings.ShowHomePodDevices = false;
                settings.ShowThirdPartyAirPlayDevices = false;
            }
            var profile = store.Load();
            Require(profile.Trusted && profile.Settings is { AutoDiscoverAppleTv: true, ShowHomePodDevices: false,
                ShowThirdPartyAirPlayDevices: false, EnableRemoteAudio: false } && profile.Settings.CustomServiceTypes.Length == 0,
                "Receiver search settings were lost or changed audio or service settings.");
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
    }

    private static Task AudioPermission()
    {
        var root = Directory.CreateTempSubdirectory("desktop-sound-");
        try
        {
            var store = NewStore(root);
            using (var service = new SettingsService(store))
            {
                var room = service.RoomScreenPermission;
                var files = service.RemoteFilePermission;
                Require(service.RemoteAudioPermission.IsCancellationRequested && !room.IsCancellationRequested,
                    "A new profile allowed audio without a positive decision.");
                service.EnableRemoteAudio = true;
                var audio = service.RemoteAudioPermission;
                Require(audio.CanBeCanceled && !audio.IsCancellationRequested, "No live audio permission.");
                service.EnableRemoteFileTransfer = false;
                Require(files.IsCancellationRequested && !room.IsCancellationRequested && !audio.IsCancellationRequested,
                    "A file preference stopped standalone media.");
                service.EnableRemoteFileTransfer = true;
                var next = service.RemoteFilePermission;
                service.RdEnableUDPTransport = false;
                Require(!next.IsCancellationRequested && room.IsCancellationRequested && audio.IsCancellationRequested &&
                    service.EnableRemoteAudio && service.RemoteAudioPermission.IsCancellationRequested,
                    "Disabling UDP retained a media route, lost the sound preference or revoked files.");
                service.RdEnableUDPTransport = true;
                Require(service.RemoteAudioPermission != audio && !service.RemoteAudioPermission.IsCancellationRequested,
                    "Re-enabling UDP restored the prior media permission.");
            }
            using var saved = new SettingsService(store);
            Require(saved.RuntimeTruth.Trusted && saved.EnableRemoteAudio, "Desktop audio choice was not durable.");
            var accepted = saved.RemoteAudioPermission;
            var activeRoom = saved.RoomScreenPermission;
            saved.EnableRemoteAudio = false;
            Require(accepted.IsCancellationRequested && !activeRoom.IsCancellationRequested,
                "Withdrawing system sound stopped an unrelated video-only grant.");
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
    }

    private static async Task RemoteFilePermission()
    {
        var root = Directory.CreateTempSubdirectory("room-file-permission-");
        try
        {
            var store = NewStore(root);
            var backup = Path.Combine(root.FullName, "original.json");
            using var settings = new SettingsService(store);
            Require(settings.ExportTo(backup), "Could not retain the test profile.");
            var first = settings.RemoteFilePermission;
            settings.VideoFrameRate = "fps60";
            Require(first.CanBeCanceled && !first.IsCancellationRequested && settings.RemoteFilePermission == first,
                "An unrelated change disturbed a permitted file.");
            settings.EnableRemoteFileTransfer = false;
            Require(first.IsCancellationRequested && settings.RemoteFilePermission.IsCancellationRequested,
                "A disabled preference left an active grant.");
            Require(settings.ImportFrom(backup), "Profile import failed.");
            var second = settings.RemoteFilePermission;
            Require(!second.IsCancellationRequested && first != second, "A profile revived an old offer.");
            bool published = false;
            try { settings.AuthorizeRemoteFile(first, () => published = true); }
            catch (InvalidOperationException) when (!published) { }
            Require(!published && settings.Reset() && second.IsCancellationRequested, "Reset retained a file lifetime.");
            var current = settings.RemoteFilePermission;
            settings.AuthorizeRemoteFile(current, () => published = true);
            Require(published, "Current file grant could not authorize publication.");
            using (var competing = new SettingsService(store)) competing.Language = "zh-Hans";
            var conflict = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            settings.PersistenceFailed += reason => conflict.TrySetResult(reason);
            settings.Language = "ja";
            Require(await conflict.Task.WaitAsync(TimeSpan.FromSeconds(5)) == "settings_write_conflict" &&
                !settings.RuntimeTruth.Trusted && current.IsCancellationRequested &&
                settings.RemoteFilePermission.IsCancellationRequested, "A conflicting settings file kept its WebRTC grant.");
            Require(settings.ImportFrom(backup), "Explicit conflict recovery failed.");
            var restored = settings.RemoteFilePermission;
            settings.Dispose();
            Require(restored.IsCancellationRequested && settings.RemoteFilePermission.IsCancellationRequested,
                "Disposal left an enabled recipient.");
        }
        finally { root.Delete(true); }
    }

    private static Task DesktopPresets()
    {
        var root = Directory.CreateTempSubdirectory("video-presets-");
        try
        {
            var store = NewStore(root);
            using (var service = new SettingsService(store))
            {
                service.EnableHardwareAcceleration = false;
                var before = service.RequireDesktopPreferences();
                var updates = new List<DesktopStreamPreferences>();
                service.SettingsChanged += (_, _) => updates.Add(service.RequireDesktopPreferences());
                foreach (var (name, width, height, rate, quality, adaptive) in new[]
                {
                    ("highPerformance", 5120, 2880, 120, "low", true),
                    ("balanced", 1920, 1080, 30, "medium", true),
                    ("lowLatency", 1920, 1080, 60, "low", true),
                    ("highQuality", 3840, 2160, 60, "high", false)
                })
                {
                    updates.Clear();
                    service.ApplyDesktopPreset(name);
                    Require(updates.Count > 0 && updates.All(item => item.Width == width && item.Height == height &&
                        item.FramesPerSecond == rate && item.Quality == quality && item.HardwareScaling &&
                        item.AdaptiveBitrate == adaptive), "A subscriber saw an intermediate desktop preset.");
                    Require(DesktopVideoPreset.Match(service.VideoResolution, service.VideoFrameRate, service.VideoCompressionQuality,
                        service.EnableAdaptiveBitrate, service.EnableHardwareAcceleration, service.RdLowLatency) == name, "Picker and preset disagree.");
                    updates.Clear();
                    service.ApplyDesktopPreset(name);
                    Require(updates.Count == 0, "An unchanged preset notified observers.");
                }
                Require(!before.HardwareScaling && before.Width == 1920 && before.FramesPerSecond == 30,
                    "A running desktop inherited a later preference change.");
            }
            var persisted = store.Load();
            Require(persisted.Trusted && persisted.Settings.VideoResolution == "uhd4k" &&
                !persisted.Settings.EnableAdaptiveBitrate && persisted.Settings.Language == "ja", "Preset was not durable.");
            Require(DesktopStreamPreferences.ResolutionTag("qhd1440p") == "qhd2k" &&
                DesktopStreamPreferences.CompressionTag("quality") == "maximum" &&
                DesktopStreamPreferences.CompressionTag("speed") == "fast", "Legacy selections became invisible.");
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
    }

    private static Task DesktopFrameTargets()
    {
        var root = Directory.CreateTempSubdirectory("desktop-fps-");
        try
        {
            var store = NewStore(root);
            for (int fps = 15; fps <= 120; fps += 5)
            {
                int keyFrames = (fps / 5 % 8 + 1) * 30;
                bool fast = fps % 10 == 0;
                var model = new SkyBridgeSettings
                {
                    VideoFrameRate = $"fps{fps}", RdKeyFrameInterval = keyFrames, RdLowLatency = fast, RdPreferAppleEncoder = !fast
                };
                Require(store.Save(model).Succeeded, $"Desktop frame target {fps} was rejected.");
                var loaded = store.Load();
                var requested = DesktopStreamPreferences.From(loaded.Settings).VideoRequest();
                Require(loaded.Trusted && requested.TargetFrameRate == fps && requested.KeyFrameInterval == keyFrames &&
                    requested.LowLatencyMode == fast && requested.EnableAppleSiliconOptimization == !fast &&
                    requested.RefreshStrategy == (fast ? "instant" : "balanced") &&
                    requested.LossRecoveryMode == (fast ? "fast-retransmit" : "balanced") &&
                    requested.JitterBufferFrames == (fast ? 1 : 2) && requested.AudioRedirectionEnabled == false,
                    $"Desktop frame target {fps} or its refresh policy was replaced.");
            }
            var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(store.FilePath))?.AsObject()
                ?? throw new InvalidDataException("A saved desktop profile was empty.");
            Require(legacy.Remove("RdLowLatency") && legacy.Remove("RdKeyFrameInterval"), "Could not create a legacy video profile.");
            File.WriteAllText(store.FilePath, legacy.ToJsonString());
            var old = store.Load();
            var oldRequest = DesktopStreamPreferences.From(old.Settings).VideoRequest();
            Require(old.Trusted && oldRequest is { TargetFrameRate: 120, KeyFrameInterval: 120, LowLatencyMode: true },
                "An old one-second key frame period changed on upgrade.");
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
    }

    private static Task DesktopInteraction()
    {
        var root = Directory.CreateTempSubdirectory("desktop-input-");
        try
        {
            var store = NewStore(root);
            foreach (var gain in new[] { 5d, 3.1, .1 })
            {
                using (var service = new SettingsService(store))
                {
                    service.MouseSensitivity = gain;
                    service.RdScrollSensitivity = gain;
                    service.RdEnableMouseAcceleration = gain != 5;
                    service.RdEnableContextMenu = gain != 3.1;
                    service.RdEnableTrackpadGestures = gain != .1;
                    var snapshot = service.RequireDesktopPreferences();
                    Require(snapshot.MouseSensitivity == gain && snapshot.Pointer == service.RequirePointerPreferences(),
                        "The session rejected a supported mouse sensitivity.");
                    service.RdScrollSensitivity = gain == 5 ? 2 : 5;
                    Require(snapshot.Pointer.ScrollSensitivity == gain &&
                        service.RequirePointerPreferences().ScrollSensitivity == service.RdScrollSensitivity,
                        "Live input settings changed the original negotiated profile.");
                    service.RdScrollSensitivity = gain;
                }
                using var current = new SettingsService(store);
                var p = current.RequirePointerPreferences();
                Require(p == new DesktopPointerPreferences(gain, gain, gain != 5, gain != .1, gain != 3.1, 500) &&
                    current.RequireDesktopPreferences().Pointer == p, "Restart lost the chosen input settings.");
            }
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
    }

    private static Task InvalidDesktopChoices()
    {
        foreach (var invalid in new SkyBridgeSettings[]
        {
            new() { MouseSensitivity = double.NaN }, new() { MouseSensitivity = 5.1 }, new() { MouseSensitivity = .09 },
            new() { RdScrollSensitivity = double.NaN }, new() { RdScrollSensitivity = double.PositiveInfinity },
            new() { RdScrollSensitivity = 5.1 }, new() { RdScrollSensitivity = 0.05 },
            new() { DoubleClickInterval = 99 }, new() { DoubleClickInterval = 2001 },
            new() { RdBandwidthLimit = double.PositiveInfinity }, new() { RdBandwidthLimit = 0.001 },
            new() { RdCompressionLevelDisplay = -0.1 }, new() { RdCompressionLevelDisplay = 101 },
            new() { RdBufferSize = 65537 }, new() { ConnectionTimeout = 0 }, new() { VideoResolution = "8k" },
            new() { VideoCompressionQuality = "auto" }, new() { VideoFrameRate = "fps240" },
            new() { VideoFrameRate = "fps16" }, new() { VideoFrameRate = "fps015" },
            new() { VideoFrameRate = "fps30 " }, new() { VideoFrameRate = "fps-30" },
            new() { RdKeyFrameInterval = -1 }, new() { RdKeyFrameInterval = 270 }, new() { RdKeyFrameInterval = 59 }
        })
        {
            try { _ = DesktopStreamPreferences.From(invalid); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("Invalid preferences selected a usable desktop.");
        }
        return Task.CompletedTask;
    }

    private static Task DesktopChoices()
    {
        var root = Directory.CreateTempSubdirectory("video-choices-");
        try
        {
            var store = NewStore(root);
            foreach (var resolution in new[] { "qhd2k", "apple5k", "hd1080p", "uhd4k", "hd720p", "qhd1440p" })
            foreach (var rate in new[] { "fps30", "fps60", "fps120", "fps15" })
            foreach (var compression in new[] { "balanced", "none", "fast", "maximum", "speed", "quality" })
            {
                var model = new SkyBridgeSettings { VideoResolution = resolution, VideoFrameRate = rate,
                    VideoCompressionQuality = compression, Language = "ja" };
                Require(store.Save(model).Succeeded, $"Desktop selection was refused: {resolution}, {rate}, {compression}.");
                var next = store.Load().Settings;
                Require(next.Language == "ja" && next.VideoResolution == resolution && next.VideoFrameRate == rate &&
                    next.VideoCompressionQuality == compression, "A desktop setting was dropped or changed during reload.");
            }
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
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
                    Require(!untrusted.RuntimeTruth.Trusted && untrusted.RemoteFilePermission.IsCancellationRequested,
                        "Bad profile allowed a remote file or was trusted.");
                    bool refused = false;
                    try { _ = untrusted.RequireDesktopPreferences(); }
                    catch (InvalidDataException) { refused = true; }
                    Require(refused, "A damaged profile must never select desktop defaults.");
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

    private static Task BoundedRetries()
    {
        var root = Directory.CreateTempSubdirectory("desktop-settings-");
        try
        {
            var store = NewStore(root);
            using (var service = new SettingsService(store))
            {
                foreach (var legal in new[] { 0, 10, 6 })
                {
                    service.RetryCount = legal;
                    Require(service.RetryCount == legal, "Valid retry preference was not accepted.");
                }
                foreach (var invalid in new[] { -1, 11, 99, int.MaxValue })
                {
                    try { service.RetryCount = invalid; }
                    catch (ArgumentOutOfRangeException)
                    {
                        Require(service.RetryCount == 6, "Invalid retry escaped into the pending snapshot.");
                        continue;
                    }
                    throw new InvalidOperationException("Invalid retry count reached the live settings.");
                }
                service.Language = "en-US";
            }
            var value = new SettingsStore(root.FullName).Load();
            Require(value.Trusted && value.Settings.Language == "en-US" && value.Settings.RetryCount == 6,
                "The invalid retry blocked a valid language edit.");
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
    }

    private static Task ReplaceWithBom()
    {
        var root = Directory.CreateTempSubdirectory("desktop-settings-");
        try
        {
            var store = NewStore(root);
            var data = File.ReadAllBytes(store.FilePath);
            File.WriteAllBytes(store.FilePath, [0xef, 0xbb, 0xbf, .. data]);
            var baseline = store.Load();
            Require(baseline.Trusted && baseline.Settings.Language == "ja", "An existing UTF-8 BOM was rejected.");
            using var held = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var changed = baseline.Settings.Clone(); changed.Language = "en-US";
            Require(store.Save(changed, baseline).Succeeded, "An independent reader prevented atomic replacement.");
            byte[] bytes = new byte[held.Length];
            held.ReadExactly(bytes);
            Require(bytes.Length == data.Length + 3 && bytes.AsSpan(3).SequenceEqual(data) && held.ReadByte() == -1,
                "A reader saw a truncated or mixed generation.");
            var reopened = new SettingsStore(root.FullName).Load();
            Require(reopened.Trusted && reopened.Settings.Language == "en-US" && !root.GetFiles("*.tmp").Any(),
                "New reader did not see a complete committed generation.");
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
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
        if (operation == "replace")
        {
            Console.WriteLine(store.Save(Replacement()).Status);
            return;
        }
        if (operation == "appearance") next.AppearanceMode = "system";
        else if (operation == "competing") next.Language = "zh-Hans";
        else throw new InvalidDataException("Unexpected test operation.");
        Console.WriteLine(store.Save(next, baseline).Status);
    }

    private static System.Diagnostics.Process StartChild(DirectoryInfo root)
    {
        var child = new System.Diagnostics.Process();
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
        return child;
    }

    private static SkyBridgeSettings Replacement() => new()
    {
        Language = "en-US", AppearanceMode = "dark", UseDarkMode = true, CompactMode = false, RetryCount = 4
    };

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static async Task WindowsByteRangeLocks()
    {
        var root = Directory.CreateTempSubdirectory("desktop-concurrent-settings-");
        try
        {
            var store = new SettingsStore(root.FullName);
            var original = new SkyBridgeSettings
            {
                Language = "ja", AppearanceMode = "light", UseDarkMode = false, CompactMode = true, RetryCount = 6
            };
            Require(store.Save(original).Succeeded, "Cannot prepare profile A.");
            var a = File.ReadAllBytes(store.FilePath);
            Require(store.Save(Replacement()).Succeeded, "Cannot prepare profile B.");
            var b = File.ReadAllBytes(store.FilePath);
            Require(a.Length > 0 && b.Length > a.Length, "The lock matrix needs B longer than A.");
            for (int run = 0; run < 2; run++)
            foreach (long offset in new long[] { 0, b.Length / 2, a.Length - 1, b.Length - 1, b.Length + 1024 })
            {
                Require(store.Save(original).Succeeded, "Cannot restore A.");
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                using var child = StartChild(root);
                var error = child.StandardError.ReadToEndAsync();
                try
                {
                    Require(await child.StandardOutput.ReadLineAsync(limit.Token) == "ready", "Writer did not load A.");
                    string? result;
                    using (var held = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        held.Lock(offset, 1);
                        try
                        {
                            await child.StandardInput.WriteLineAsync("replace");
                            result = await child.StandardOutput.ReadLineAsync(limit.Token);
                            await child.WaitForExitAsync(limit.Token);
                        }
                        finally { held.Unlock(offset, 1); }
                    }
                    Require(child.ExitCode == 0 && (await error).Length == 0, "The native writer failed.");
                    bool blocked = offset < a.Length;
                    var expected = blocked ? a : b;
                    var next = new SettingsStore(root.FullName).Load();
                    Require(result == (blocked ? "IoFailure" : "Saved") && next.Trusted &&
                        File.ReadAllBytes(store.FilePath).SequenceEqual(expected) && !root.GetFiles("*.tmp").Any(),
                        $"Locked byte {offset} of {a.Length} -> {b.Length}: result {result}, reopened {next.Status}.");
                    Require(store.Save(Replacement()).Succeeded && File.ReadAllBytes(store.FilePath).SequenceEqual(b),
                        "Recovery failed after removing an independent byte-range lock.");
                }
                finally
                {
                    if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
                }
            }
            Console.WriteLine("PASS Windows settings preserve the exact previous bytes under 6 independent locks and accept 4 beyond EOF");
        }
        finally { root.Delete(true); }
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
                using var child = StartChild(root);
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
