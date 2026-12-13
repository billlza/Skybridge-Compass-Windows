using System;
using System.IO;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Skybridge.WinClient.Services;

// =====================================================================================
//  SettingsStore — at-rest persistence of the Windows Settings page. Writes the typed
//  SkyBridgeSettings model as plaintext JSON to %LOCALAPPDATA%\SkyBridge\settings.json
//  (the same directory the SessionStore uses for session.bin).
//
//  This is modeled BYTE-FOR-BYTE on SessionStore.cs's defensive style, with ONE difference:
//  settings are NOT secrets, so there is NO DPAPI. ProtectedData would only make the file
//  impossible to inspect/diff and add a crypto failure mode for no security benefit. Plain
//  System.Text.Json (JsonIgnoreCondition.WhenWritingNull) is used, exactly like SessionStore's
//  JsonOptions.
//
//  Missing state is the only first-run default path. Empty files, corrupt JSON, schema
//  mismatch, validation failure, save failure, reset failure, and import/export failure
//  are typed results so settings-runtime truth cannot silently drift.
//
//  Failed reads supply a display model only. They cannot authorize a background write.
//  A null baseline is reserved for a deliberate full replacement, including recovery by import.
// =====================================================================================

public interface ISettingsStore
{
    SettingsStoreLoadResult Load();

    SettingsStoreWriteResult Save(SkyBridgeSettings settings, SettingsStoreLoadResult? baseline = null);

    SettingsStoreWriteResult Reset();

    SettingsStoreWriteResult ExportTo(string path, SkyBridgeSettings settings);

    SettingsStoreLoadResult ImportFrom(string path);
}

public sealed class SettingsStore : ISettingsStore
{
    // The schema version this build writes/expects. Bump when the model changes in a
    // non-backward-compatible way; a mismatch on Load() falls back to defaults.
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    private readonly string _directory;
    private readonly string _filePath;

    public SettingsStore(string? directory = null)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _directory = Path.GetFullPath(directory ?? Path.Combine(localAppData, "SkyBridge"));
        _filePath = Path.Combine(_directory, "settings.json");
    }

    /// <summary>Absolute path to the on-disk settings file (for diagnostics / Export defaults).</summary>
    public string FilePath => _filePath;

    // A separate file keeps the lock stable across the atomic rename. Never
    // unlink it while a different process might be acquiring the same lock.
    private FileStream AcquireWriter()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(_filePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException busy) when (attempt < 10 && (busy.HResult & 0xffff) is 11 or 32 or 35)
            {
                // Windows sharing violation or a nonblocking advisory lock in portable tests.
                Thread.Sleep(10);
            }
        }
    }

    public SettingsStoreWriteResult Save(SkyBridgeSettings settings, SettingsStoreLoadResult? baseline = null)
    {
        if (Validate(settings) is { } invalid) return SettingsStoreWriteResult.InvalidSettings(invalid);
        try
        {
            Directory.CreateDirectory(_directory);
            using var writer = AcquireWriter();
            var current = Load();
            if (current.Status == SettingsStoreLoadStatus.IoFailure)
                return SettingsStoreWriteResult.IoFailure("settings_save_io_failure");

            if (baseline is not null)
            {
                if (!baseline.Trusted || !current.Trusted ||
                    (baseline.Status == SettingsStoreLoadStatus.Loaded && current.Status == SettingsStoreLoadStatus.MissingDefaults))
                    return SettingsStoreWriteResult.Conflict();

                // A different security decision invalidates the owner's frozen
                // handshake inventory, even when changing an unrelated preference.
                if (baseline.Settings.PqcMode != current.Settings.PqcMode && settings.PqcMode != current.Settings.PqcMode)
                    return SettingsStoreWriteResult.Conflict();
                var merged = Merge(baseline.Settings, settings, current.Settings);
                if (merged is null) return SettingsStoreWriteResult.Conflict();
                if (Validate(merged) is { } problem) return SettingsStoreWriteResult.InvalidSettings(problem);
                settings = merged;
            }
            WriteAtomically(_filePath, settings);
            return SettingsStoreWriteResult.Saved();
        }
        catch (SettingsCleanupException error)
        {
            System.Diagnostics.Trace.TraceError("Settings save failed with staging cleanup errors ({0}).",
                error.FailureTypes);
            return SettingsStoreWriteResult.IoFailure("settings_save_cleanup_failure");
        }
        catch (Exception ex) when (IsStorageBoundaryException(ex))
        {
            return SettingsStoreWriteResult.IoFailure("settings_save_io_failure");
        }
    }

    // Compare typed snapshots, including nulls and arrays. Unrelated fields
    // retain the other writer's values. Interdependent preferences commit as a unit.
    private static SkyBridgeSettings? Merge(SkyBridgeSettings baseline, SkyBridgeSettings next, SkyBridgeSettings current)
    {
        static JsonObject Fields(SkyBridgeSettings value) =>
            JsonSerializer.SerializeToNode(value)?.AsObject() ?? throw new InvalidDataException("Missing settings model.");

        var before = Fields(baseline);
        var proposed = Fields(next);
        var latest = Fields(current);
        var changed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in proposed)
            if (!JsonNode.DeepEquals(before[field.Key], field.Value)) changed.Add(field.Key);

        void IncludePair(string first, string second)
        {
            if (!changed.Contains(first) && !changed.Contains(second)) return;
            changed.Add(first);
            changed.Add(second);
        }
        IncludePair(nameof(next.AppearanceMode), nameof(next.UseDarkMode));
        IncludePair(nameof(next.BackgroundTheme), nameof(next.CustomBackgroundPath));
        IncludePair(nameof(next.ScanTransferFilesForVirus), nameof(next.ScanLevel));
        IncludePair(nameof(next.AutoRetryFailedTransfers), nameof(next.RetryCount));
        foreach (var key in changed)
        {
            if (!JsonNode.DeepEquals(before[key], latest[key]) && !JsonNode.DeepEquals(proposed[key], latest[key]))
                return null;
            latest[key] = proposed[key]?.DeepClone();
        }
        return latest.Deserialize<SkyBridgeSettings>() ?? throw new InvalidDataException("Missing merged settings model.");
    }

    private static void WriteAtomically(string destination, SkyBridgeSettings settings)
    {
        var directory = Path.GetDirectoryName(destination) ?? throw new IOException("Settings directory is missing.");
        var staging = Path.Combine(directory, $".settings-{Guid.NewGuid():N}.tmp");
        var written = false;
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                written = true;
                JsonSerializer.Serialize(stream, settings, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(destination)) File.Replace(staging, destination, null);
            else File.Move(staging, destination);
        }
        catch (Exception primary) when (written)
        {
            try { File.Delete(staging); }
            catch (Exception cleanup) when (IsStorageBoundaryException(cleanup))
            {
                // Keep the original failure and report the extra cleanup
                // obligation. Do not sweep files owned by other instances.
                throw new SettingsCleanupException(primary, cleanup);
            }
            throw;
        }
    }

    private sealed class SettingsCleanupException(Exception write, Exception cleanup)
        : IOException("Settings staging write and cleanup failed.", new AggregateException(write, cleanup))
    {
        public string FailureTypes { get; } = $"{write.GetType().Name}, {cleanup.GetType().Name}";
    }

    public SettingsStoreLoadResult Load() => Read(_filePath, defaultIfMissing: true);

    public SettingsStoreWriteResult Reset()
    {
        try
        {
            Directory.CreateDirectory(_directory);
            using var writer = AcquireWriter();
            File.Delete(_filePath);
            return SettingsStoreWriteResult.Reset();
        }
        catch (Exception ex) when (IsStorageBoundaryException(ex))
        {
            return SettingsStoreWriteResult.IoFailure("settings_reset_io_failure");
        }
    }

    public SettingsStoreWriteResult ExportTo(string path, SkyBridgeSettings settings)
    {
        if (string.IsNullOrWhiteSpace(path)) return SettingsStoreWriteResult.IoFailure("settings_export_path_missing");
        if (Validate(settings) is { } invalid) return SettingsStoreWriteResult.InvalidSettings(invalid);
        try
        {
            var target = Path.GetFullPath(path);
            if (string.Equals(target, _filePath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(target, _filePath + ".lock", StringComparison.OrdinalIgnoreCase))
                return SettingsStoreWriteResult.IoFailure("settings_export_active_path");
            WriteAtomically(target, settings);
            return SettingsStoreWriteResult.Exported();
        }
        catch (SettingsCleanupException error)
        {
            System.Diagnostics.Trace.TraceError("Settings export failed with staging cleanup errors ({0}).",
                error.FailureTypes);
            return SettingsStoreWriteResult.IoFailure("settings_export_cleanup_failure");
        }
        catch (Exception ex) when (IsStorageBoundaryException(ex))
        {
            return SettingsStoreWriteResult.IoFailure("settings_export_io_failure");
        }
    }

    public SettingsStoreLoadResult ImportFrom(string path) => string.IsNullOrWhiteSpace(path)
        ? SettingsStoreLoadResult.MissingFile(new SkyBridgeSettings())
        : Read(path, defaultIfMissing: false);

    private static SettingsStoreLoadResult Read(string path, bool defaultIfMissing)
    {
        try
        {
            // A reader may finish the previous complete file while a writer publishes the next one.
            // A buffered read may cover an unrelated byte lock beyond EOF.
            // Read just this generation from its original handle, preserving
            // the existing UTF-8 BOM convention and mandatory in-file locks.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 1);
            var length = file.Length;
            if (length == 0) return SettingsStoreLoadResult.EmptyFile(new SkyBridgeSettings());
            if (length > Array.MaxLength) return SettingsStoreLoadResult.InvalidSettings(new SkyBridgeSettings(), "settings_too_large");
            var bytes = new byte[(int)length];
            file.ReadExactly(bytes);
            if (file.Length != length) throw new IOException("The settings length changed during the read.");
            var loaded = DeserializeSettings(bytes.AsMemory(bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0));
            if (loaded is null) return SettingsStoreLoadResult.InvalidSettings(new SkyBridgeSettings(), "settings_json_empty");
            if (loaded.SchemaVersion != CurrentSchemaVersion)
                return SettingsStoreLoadResult.SchemaMismatch(new SkyBridgeSettings());
            return Validate(loaded) is { } code
                ? SettingsStoreLoadResult.InvalidSettings(new SkyBridgeSettings(), code)
                : SettingsStoreLoadResult.Loaded(loaded);
        }
        catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
        {
            return defaultIfMissing ? SettingsStoreLoadResult.MissingDefaults(new SkyBridgeSettings())
                                    : SettingsStoreLoadResult.MissingFile(new SkyBridgeSettings());
        }
        catch (JsonException)
        {
            return SettingsStoreLoadResult.InvalidJson(new SkyBridgeSettings());
        }
        catch (Exception ex) when (IsStorageBoundaryException(ex))
        {
            return SettingsStoreLoadResult.IoFailure(new SkyBridgeSettings());
        }
    }

    private static SkyBridgeSettings? DeserializeSettings(ReadOnlyMemory<byte> file)
    {
        using var document = JsonDocument.Parse(file);
        var settings = document.RootElement.Deserialize<SkyBridgeSettings>(JsonOptions);
        // Earlier validators accepted these spellings. Keep the saved intent
        // while binding to the same tags as the live WinUI selector.
        if (settings is not null)
            settings.PerformanceMode = settings.PerformanceMode switch
            {
                "performance" => "extreme",
                "battery" => "powerSaving",
                _ => settings.PerformanceMode
            };
        // Older clients always requested low-latency video and one key
        // frame per second. Zero retains that frame-rate-relative choice.
        if (settings is not null)
        {
            if (!document.RootElement.TryGetProperty(nameof(SkyBridgeSettings.RdKeyFrameInterval), out _))
                settings.RdKeyFrameInterval = 0;
            if (!document.RootElement.TryGetProperty(nameof(SkyBridgeSettings.RdLowLatency), out _))
                settings.RdLowLatency = true;
        }
        // Old files used the network slider for both purposes. Retain a non-default
        // choice up to the file protocol's limit without changing the network preference.
        if (settings is not null && !document.RootElement.TryGetProperty(nameof(SkyBridgeSettings.MaxConcurrentFileTransfers), out _) &&
            settings.MaxConcurrentConnections is > 0 and not 10)
            settings.MaxConcurrentFileTransfers = Math.Min(settings.MaxConcurrentConnections, SkyBridgeSettings.MaximumConcurrentFileTransfers);
        return settings;
    }

    private static string? Validate(SkyBridgeSettings? settings)
    {
        if (settings is null)
        {
            return "settings_null";
        }

        if (settings.CustomServiceTypes is null) return "settings_service_type_invalid";
        if (!double.IsFinite(settings.MinimumSignalStrength) || !double.IsFinite(settings.TransferSpeedLimitMBps) ||
            !double.IsFinite(settings.RdCompressionLevelDisplay) || !double.IsFinite(settings.MouseSensitivity) ||
            !double.IsFinite(settings.RdScrollSensitivity) ||
            !double.IsFinite(settings.RdBandwidthLimit) || !double.IsFinite(settings.SystemMonitorRefreshInterval) ||
            !double.IsFinite(settings.MaxHistoryPoints) || !double.IsFinite(settings.CpuThreshold) ||
            !double.IsFinite(settings.MemoryThreshold) || !double.IsFinite(settings.TemperatureThreshold) ||
            !double.IsFinite(settings.FanSpeedThreshold) || !double.IsFinite(settings.DiskThreshold) ||
            !double.IsFinite(settings.SignalStrengthAlpha)) return "settings_number_invalid";

        if (settings.SchemaVersion != CurrentSchemaVersion)
        {
            return "settings_schema_mismatch";
        }

        if (!IsOneOf(settings.Language, "system", "en-US", "zh-Hans", "ja"))
        {
            return "settings_language_invalid";
        }

        if (settings.AppearanceMode is not (null or "system" or "dark" or "light")
            || settings.BackgroundTheme is not ("weather" or "starryNight" or "deepSpace" or "aurora" or "classic" or "custom")
            || (settings.BackgroundTheme == "custom" && string.IsNullOrWhiteSpace(settings.CustomBackgroundPath)))
        {
            return "settings_appearance_invalid";
        }

        if (!IsHexColor(settings.ThemeColorHex))
        {
            return "settings_theme_color_invalid";
        }

        if (settings.ScanInterval < 5 || settings.ScanInterval > 3600
            || settings.WifiScanTimeout < 1 || settings.WifiScanTimeout > 120
            || settings.DiscoveryTimeout < 1 || settings.DiscoveryTimeout > 300
            || settings.ConnectionTimeout < 1 || settings.ConnectionTimeout > 300
            || settings.RetryCount < 0 || settings.RetryCount > SkyBridgeSettings.MaximumRetryCount)
        {
            return "settings_network_range_invalid";
        }

        if (settings.MinimumSignalStrength < -120 || settings.MinimumSignalStrength > 0)
        {
            return "settings_signal_strength_invalid";
        }

        if (string.IsNullOrWhiteSpace(settings.DefaultTransferPath)
            || settings.MaxConcurrentConnections < 1
            || settings.MaxConcurrentConnections > 128
            || settings.MaxConcurrentFileTransfers is < 1 or > SkyBridgeSettings.MaximumConcurrentFileTransfers
            || settings.TransferBufferSize < 4096
            || settings.TransferBufferSize > 16 * 1024 * 1024
            || settings.TransferSpeedLimitMBps < 0)
        {
            return "settings_file_transfer_invalid";
        }

        if (!RemoteControl.DesktopStreamPreferences.IsSupported(settings)
            || settings.RdNetworkCompressionLevel < 0
            || settings.RdNetworkCompressionLevel > 9)
        {
            return "settings_remote_desktop_invalid";
        }

        if (settings.SystemMonitorRefreshInterval <= 0
            || settings.SystemMonitorRetentionDays < 1
            || settings.SystemMonitorRetentionDays > 365
            || settings.MaxHistoryPoints < 1
            || settings.CpuThreshold < 0
            || settings.CpuThreshold > 100
            || settings.MemoryThreshold < 0
            || settings.MemoryThreshold > 100
            || settings.TemperatureThreshold < 0
            || settings.TemperatureThreshold > 120
            || settings.FanSpeedThreshold < 0
            || settings.DiskThreshold < 0
            || settings.DiskThreshold > 100)
        {
            return "settings_monitor_invalid";
        }

        if (!IsOneOf(settings.LogLevel, "Trace", "Debug", "Info", "Warning", "Error", "Critical")
            || WeatherPresentationPolicy.FrameTarget(settings.PerformanceMode) is null
            || !DesktopPqcMode.IsValid(settings.PqcMode)
            || !IsOneOf(settings.PqcSignatureAlgorithm, "ML-DSA-65", "Ed25519")
            || settings.SignalStrengthAlpha < 0
            || settings.SignalStrengthAlpha > 1)
        {
            return "settings_advanced_invalid";
        }

        foreach (var serviceType in settings.CustomServiceTypes)
        {
            if (string.IsNullOrWhiteSpace(serviceType)
                || serviceType.Length > 128
                || !serviceType.StartsWith('_'))
            {
                return "settings_service_type_invalid";
            }
        }

        return null;
    }

    private static bool IsOneOf(string? value, params string[] allowed)
    {
        foreach (var candidate in allowed)
        {
            if (string.Equals(value, candidate, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHexColor(string? value)
    {
        if (value is null || value.Length != 7 || value[0] != '#')
        {
            return false;
        }

        for (var i = 1; i < value.Length; i++)
        {
            var c = value[i];
            var hex = c is >= '0' and <= '9'
                || c is >= 'a' and <= 'f'
                || c is >= 'A' and <= 'F';
            if (!hex)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsStorageBoundaryException(Exception ex) =>
        ex is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException;
}

public enum SettingsStoreLoadStatus
{
    Loaded,
    MissingDefaults,
    MissingFile,
    EmptyFile,
    InvalidJson,
    SchemaMismatch,
    InvalidSettings,
    IoFailure
}

public sealed record SettingsStoreLoadResult(
    SettingsStoreLoadStatus Status,
    SkyBridgeSettings Settings,
    bool Trusted,
    string ErrorCode)
{
    public bool Succeeded => Status is SettingsStoreLoadStatus.Loaded or SettingsStoreLoadStatus.MissingDefaults;

    public static SettingsStoreLoadResult Loaded(SkyBridgeSettings settings) =>
        new(SettingsStoreLoadStatus.Loaded, settings, true, string.Empty);

    public static SettingsStoreLoadResult MissingDefaults(SkyBridgeSettings settings) =>
        new(SettingsStoreLoadStatus.MissingDefaults, settings, true, string.Empty);

    public static SettingsStoreLoadResult MissingFile(SkyBridgeSettings defaults) =>
        new(SettingsStoreLoadStatus.MissingFile, defaults, false, "settings_missing_file");

    public static SettingsStoreLoadResult EmptyFile(SkyBridgeSettings defaults) =>
        new(SettingsStoreLoadStatus.EmptyFile, defaults, false, "settings_empty_file");

    public static SettingsStoreLoadResult InvalidJson(SkyBridgeSettings defaults) =>
        new(SettingsStoreLoadStatus.InvalidJson, defaults, false, "settings_invalid_json");

    public static SettingsStoreLoadResult SchemaMismatch(SkyBridgeSettings defaults) =>
        new(SettingsStoreLoadStatus.SchemaMismatch, defaults, false, "settings_schema_mismatch");

    public static SettingsStoreLoadResult InvalidSettings(SkyBridgeSettings defaults, string code) =>
        new(SettingsStoreLoadStatus.InvalidSettings, defaults, false, code);

    public static SettingsStoreLoadResult IoFailure(SkyBridgeSettings defaults) =>
        new(SettingsStoreLoadStatus.IoFailure, defaults, false, "settings_io_failure");
}

public enum SettingsStoreWriteStatus
{
    Saved,
    Reset,
    Exported,
    InvalidSettings,
    IoFailure,
    Conflict
}

public sealed record SettingsStoreWriteResult(SettingsStoreWriteStatus Status, string ErrorCode)
{
    public bool Succeeded =>
        Status is SettingsStoreWriteStatus.Saved
            or SettingsStoreWriteStatus.Reset
            or SettingsStoreWriteStatus.Exported;

    public static SettingsStoreWriteResult Saved() => new(SettingsStoreWriteStatus.Saved, string.Empty);

    public static SettingsStoreWriteResult Reset() => new(SettingsStoreWriteStatus.Reset, string.Empty);

    public static SettingsStoreWriteResult Exported() => new(SettingsStoreWriteStatus.Exported, string.Empty);

    public static SettingsStoreWriteResult InvalidSettings(string code) =>
        new(SettingsStoreWriteStatus.InvalidSettings, code);

    public static SettingsStoreWriteResult Conflict() => new(SettingsStoreWriteStatus.Conflict, "settings_write_conflict");

    public static SettingsStoreWriteResult IoFailure(string code) =>
        new(SettingsStoreWriteStatus.IoFailure, code);
}
