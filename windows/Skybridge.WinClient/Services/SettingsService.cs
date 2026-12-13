using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Skybridge.WinClient.Services;

// =====================================================================================
//  SkyBridgeSettings — the persisted Settings model. EVERY key from the build-plan model
//  table (General / Network / Devices / File Transfer / Remote Desktop / System Monitor /
//  Advanced), with the EXACT Mac-faithful defaults. Serialized verbatim by SettingsStore as
//  plaintext JSON. Keys are Windows-local JSON keys (Mac UserDefaults key names do not apply
//  cross-platform; see /tmp/sb-settings/contract.md for the wiring provenance).
//
//  This is a mutable class (not a record) because SettingsService writes individual fields
//  through on every property set. Property names below ARE the JSON keys (System.Text.Json
//  camelCase via [JsonPropertyName] would be redundant — we keep the C# names which serialize
//  as-is, and the model is only ever round-tripped by this app).
// =====================================================================================

public sealed class SkyBridgeSettings
{
    public const int DefaultConcurrentFileTransfers = 3;
    public const int MaximumConcurrentFileTransfers = 5;
    // Schema version stamped into every saved file; SettingsStore rejects mismatches.
    public int SchemaVersion { get; set; } = SettingsStore.CurrentSchemaVersion;

    // ---- General ---------------------------------------------------------------------
    public string Language { get; set; } = "system";
    public bool AutoScanOnStartup { get; set; } = true;
    public bool ShowSystemNotifications { get; set; } = true;
    public bool CloseToTray { get; set; } = false;
    public string? AppearanceMode { get; set; }
    public string BackgroundTheme { get; set; } = "weather";
    public bool EnableAnimations { get; set; } = true;
    public bool EnableGlassEffects { get; set; } = true;
    public string? CustomBackgroundPath { get; set; }
    public bool UseDarkMode { get; set; } = true; // Legacy default; AppearanceMode preserves existing installs and allows system/light/dark.
    public int ScanInterval { get; set; } = 30;
    public bool ShowDeviceDetails { get; set; } = true;
    public bool ShowConnectionStats { get; set; } = true;
    public bool CompactMode { get; set; } = false;
    public string ThemeColorHex { get; set; } = "#3072EF";

    // ---- Network ---------------------------------------------------------------------
    public bool AutoConnectKnownNetworks { get; set; } = true;
    public bool ShowHiddenNetworks { get; set; } = false;
    public bool Prefer5GHz { get; set; } = true;
    public int WifiScanTimeout { get; set; } = 10;
    public bool EnableBonjourDiscovery { get; set; } = true;
    public bool EnableMDNSResolution { get; set; } = true;
    public bool ScanCustomPorts { get; set; } = false;
    public int DiscoveryTimeout { get; set; } = 30;
    public string[] CustomServiceTypes { get; set; } = Array.Empty<string>();
    public bool ShowTopBarIPLocation { get; set; } = true;
    public bool ShowTopBarNetworkSpeed { get; set; } = true;
    public bool ShowTopBarNetworkLatency { get; set; } = true;
    public int ConnectionTimeout { get; set; } = 10;
    public const int MaximumRetryCount = 10;
    public int RetryCount { get; set; } = 3; // single source of truth; shared w/ File Transfer + Advanced

    // ---- Devices ---------------------------------------------------------------------
    public bool AutoDiscoverAppleTv { get; set; } = false;
    public bool ShowHomePodDevices { get; set; } = true;
    public bool ShowThirdPartyAirPlayDevices { get; set; } = true;
    public bool AutoConnectPairedDevices { get; set; } = true;
    public bool ShowDeviceRSSI { get; set; } = true;
    public bool ShowConnectableDevicesOnly { get; set; } = false;
    public bool HideOfflineDevices { get; set; } = false;
    public bool SortBySignalStrength { get; set; } = true;
    public bool ShowDeviceIcons { get; set; } = true;
    public double MinimumSignalStrength { get; set; } = -80.0;

    // ---- File Transfer ---------------------------------------------------------------
    public string DefaultTransferPath { get; set; } = "%USERPROFILE%\\Downloads";
    public int MaxConcurrentConnections { get; set; } = 10;
    public int MaxConcurrentFileTransfers { get; set; } = DefaultConcurrentFileTransfers;
    public int TransferBufferSize { get; set; } = 131072;
    public double TransferSpeedLimitMBps { get; set; } = 0;
    public bool ShowFileTransferNotifications { get; set; } = true;
    public bool AutoRetryFailedTransfers { get; set; } = true;
    public bool KeepTransferHistory { get; set; } = true;
    public bool KeepSystemAwakeDuringTransfer { get; set; } = false;
    public bool ScanTransferFilesForVirus { get; set; } = false;
    public string ScanLevel { get; set; } = "standard";

    // ---- Remote Desktop --------------------------------------------------------------
    public string VideoResolution { get; set; } = "hd1080p";
    public string VideoFrameRate { get; set; } = "fps30";
    public int RdKeyFrameInterval { get; set; } = 60;
    public bool RdLowLatency { get; set; } = false;
    public bool RdPreferAppleEncoder { get; set; } = true;
    public string VideoCompressionQuality { get; set; } = "balanced";
    public bool EnableHardwareAcceleration { get; set; } = true;
    public bool EnableAdaptiveBitrate { get; set; } = true;
    public double RdCompressionLevelDisplay { get; set; } = 50.0;
    public bool RdFullScreenMode { get; set; } = false;
    public bool EnableClipboardSync { get; set; } = true;
    public bool EnableRemoteFileTransfer { get; set; } = true;
    public bool EnableRemoteAudio { get; set; }
    public double MouseSensitivity { get; set; } = 1.0;
    public double RdScrollSensitivity { get; set; } = 1.0;
    public bool RdEnableMouseAcceleration { get; set; } = true;
    public bool RdEnableTrackpadGestures { get; set; } = true;
    public bool RdEnableContextMenu { get; set; } = true;
    public int DoubleClickInterval { get; set; } = 500;
    public bool RdEnableAdaptiveQuality { get; set; } = true;
    public bool RdEnableUDPTransport { get; set; } = true;
    public int RdNetworkCompressionLevel { get; set; } = 6;
    public double RdBandwidthLimit { get; set; } = 0;
    public int RdBufferSize { get; set; } = 1024;

    // ---- System Monitor --------------------------------------------------------------
    public double SystemMonitorRefreshInterval { get; set; } = 1.0;
    public bool EnableAutoRefresh { get; set; } = true;
    public bool ShowTrendIndicators { get; set; } = true;
    public bool EnablePerformanceAlerts { get; set; } = true;
    public int SystemMonitorRetentionDays { get; set; } = 7;
    public double MaxHistoryPoints { get; set; } = 300.0;
    public bool ShowMonitorCPU { get; set; } = true;
    public bool ShowMonitorMemory { get; set; } = true;
    public bool ShowMonitorDisk { get; set; } = true;
    public bool ShowMonitorNetwork { get; set; } = true;
    public bool ShowMonitorTemperature { get; set; } = true;
    public bool ShowMonitorFanSpeed { get; set; } = true;
    public string SystemMonitorChartType { get; set; } = "line";
    public double CpuThreshold { get; set; } = 80.0;
    public double MemoryThreshold { get; set; } = 80.0;
    public bool EnableTemperatureMonitoring { get; set; } = true;
    public double TemperatureThreshold { get; set; } = 80.0;
    public bool EnableFanSpeedMonitoring { get; set; } = true;
    public double FanSpeedThreshold { get; set; } = 4000.0;
    public double DiskThreshold { get; set; } = 90.0;
    public bool EnableSoundAlerts { get; set; } = false;
    public bool EnableSystemNotifications { get; set; } = true;
    public bool EnableThermalThrottlingAlert { get; set; } = true;
    public bool EnableRemoteMonitoring { get; set; } = false;
    public string SystemMonitorSamplingPrecision { get; set; } = "normal";

    // ---- Advanced --------------------------------------------------------------------
    public bool EnableVerboseLogging { get; set; } = false;
    public bool ShowDebugInfo { get; set; } = false;
    public bool SaveNetworkLogs { get; set; } = false;
    public string LogLevel { get; set; } = "Info";
    public string PerformanceMode { get; set; } = "balanced";
    public bool EnableRealTimeWeather { get; set; } = false;
    public bool ShowRealtimeFPS { get; set; } = false;
    public bool EnableHardwareAccelerationGlobal { get; set; } = true;
    public bool OptimizeMemoryUsage { get; set; } = true;
    public bool EnableBackgroundScanning { get; set; } = false;
    public bool EnableIPv6Support { get; set; } = false;
    public bool UseNewDiscoveryAlgorithm { get; set; } = false;
    public bool EnableP2PDirectConnection { get; set; } = false;
    public string PqcMode { get; set; } = DesktopPqcMode.Automatic;
    public string PqcSignatureAlgorithm { get; set; } = "ML-DSA-65";
    public bool PreferXWingHybrid { get; set; } = false;
    public double SignalStrengthAlpha { get; set; } = 0.6;

    /// <summary>Produce a deep-ish copy (CustomServiceTypes is cloned) so callers can swap models atomically.</summary>
    public SkyBridgeSettings Clone()
    {
        var copy = (SkyBridgeSettings)MemberwiseClone();
        copy.CustomServiceTypes = (string[])CustomServiceTypes.Clone();
        return copy;
    }
}

// =====================================================================================
//  SettingsService — the typed, change-notifying facade over SettingsStore. It owns the live
//  SkyBridgeSettings model, hydrated from disk at construction. EVERY typed property is a
//  write-through: the setter mutates the model, raises PropertyChanged (so any direct
//  INotifyPropertyChanged binding updates), fires the single SettingsChanged event (so live-
//  effect subscribers — theme, discovery, top-bar pills — react), and schedules a debounced
//  (~300 ms) Save so a slider drag coalesces into ONE disk write.
//
//  This class self-provisions its SettingsStore (it is constructed inside SettingsCoordinator,
//  which is itself self-provisioned in the SessionViewModel ctor — the sanctioned escape hatch,
//  never the DI root).
// =====================================================================================

public sealed class SettingsService : INotifyPropertyChanged, IDisposable
{
    private static readonly TimeSpan SaveDebounce = TimeSpan.FromMilliseconds(300);

    private readonly ISettingsStore _store;
    private readonly object _sync = new();
    private SkyBridgeSettings _model;
    // Last local snapshot submitted to disk, kept separate from live mutations.
    private SettingsStoreLoadResult _baseline;
    private bool _dirty;
    private enum Permission { Files, Audio, RoomScreen }
    private readonly Dictionary<Permission, CancellationTokenSource> _grants = [];
    internal event Action<string>? PersistenceFailed;
    private Timer? _saveTimer;
    private bool _disposed;
    private SettingsRuntimeTruth _runtimeTruth;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised on ANY settings mutation (the property name is in the args). Live-effect
    /// subscribers (theme/discovery/top-bar) bind to this instead of N individual handlers.</summary>
    public event EventHandler<SettingsChangedEventArgs>? SettingsChanged;

    public SettingsService(ISettingsStore? store = null)
    {
        _store = store ?? new SettingsStore();
        var loadResult = _store.Load();
        _baseline = loadResult;
        _model = loadResult.Settings.Clone();
        _runtimeTruth = SettingsRuntimeTruth.FromLoad(loadResult);
    }

    /// <summary>Read-only snapshot of the current model (for Export and bulk reads).</summary>
    public SkyBridgeSettings Snapshot { get { lock (_sync) return _model.Clone(); } }

    public SettingsRuntimeTruth RuntimeTruth { get { lock (_sync) return _runtimeTruth; } }
    internal void RequireTrustedTransferSettings()
    {
        var truth = RuntimeTruth;
        if (!truth.Trusted) throw new InvalidDataException("Restore or import valid file-transfer settings before transferring files. " + truth.LastErrorCode);
    }

    // A new grant can never reactivate an older operation. View-only
    // sessions, the file channel and the system-audio path have independent
    // lifetimes. Audio and WebRTC screen publishing both require UDP.
    internal CancellationToken RemoteFilePermission => ReadPermission(Permission.Files);
    internal CancellationToken RemoteAudioPermission => ReadPermission(Permission.Audio);
    internal CancellationToken RoomScreenPermission => ReadPermission(Permission.RoomScreen);

    private CancellationToken ReadPermission(Permission feature)
    {
        lock (_sync)
        {
            var enabled = feature switch
            {
                Permission.Files => _model.EnableRemoteFileTransfer,
                Permission.Audio => _model.EnableRemoteAudio && _model.RdEnableUDPTransport,
                Permission.RoomScreen => _model.RdEnableUDPTransport,
                _ => throw new ArgumentOutOfRangeException(nameof(feature))
            };
            if (_disposed || !_runtimeTruth.Trusted || !enabled) return new CancellationToken(canceled: true);
            if (!_grants.TryGetValue(feature, out var lifetime)) _grants.Add(feature, lifetime = new());
            return lifetime.Token;
        }
    }

    internal void AuthorizeRemoteFile(CancellationToken permission, Action publish)
    {
        lock (_sync)
        {
            if (_disposed || !_runtimeTruth.Trusted || !_model.EnableRemoteFileTransfer ||
                !_grants.TryGetValue(Permission.Files, out var current) ||
                current.Token != permission || permission.IsCancellationRequested)
                throw new InvalidOperationException("WebRTC file transfer permission expired.");
            // The final rename and a settings change must be serialized.
            publish();
        }
    }

    private List<CancellationTokenSource> DetachPermissionsLocked(Permission? changed = null)
    {
        var previous = new List<CancellationTokenSource>();
        foreach (var feature in _grants.Keys.ToArray())
        {
            if (changed is null || changed == feature || (changed == Permission.RoomScreen && feature == Permission.Audio))
            {
                previous.Add(_grants[feature]);
                _grants.Remove(feature);
            }
        }
        return previous;
    }

    private static void RevokePermissions(List<CancellationTokenSource>? previous)
    {
        if (previous is null) return;
        // Approval dialogs and linked operations can re-enter the service.
        List<Exception>? failures = null;
        foreach (var lifetime in previous)
        {
            try { using (lifetime) lifetime.Cancel(); }
            catch (AggregateException failure) { (failures ??= []).Add(failure); }
        }
        if (failures is not null) throw new AggregateException("Desktop permission withdrawal failed.", failures);
    }

    private void SetPermission(Permission feature, bool value, [CallerMemberName] string? propertyName = null)
    {
        List<CancellationTokenSource> previous;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            switch (feature)
            {
                case Permission.Files:
                    if (_model.EnableRemoteFileTransfer == value) return;
                    _model.EnableRemoteFileTransfer = value;
                    break;
                case Permission.Audio:
                    if (_model.EnableRemoteAudio == value) return;
                    _model.EnableRemoteAudio = value;
                    break;
                case Permission.RoomScreen:
                    if (_model.RdEnableUDPTransport == value) return;
                    _model.RdEnableUDPTransport = value;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(feature));
            }
            previous = DetachPermissionsLocked(feature);
            ScheduleSaveLocked();
        }
        RevokePermissions(previous);
        RaiseChanged(propertyName);
    }

    // ---- Write-through plumbing ------------------------------------------------------

    // Generic value setter: compares, mutates the field via the supplied assign action, then
    // notifies + debounces a save. The propertyName is the public property name (== JSON key).
    private bool Set<T>(T current, T value, Action<T> assign, [CallerMemberName] string? propertyName = null)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Equals(current, value)) return false;
            assign(value);
            ScheduleSaveLocked();
        }
        RaiseChanged(propertyName);
        return true;
    }

    private void RaiseChanged(string? propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        SettingsChanged?.Invoke(this, new SettingsChangedEventArgs(propertyName ?? string.Empty));
    }

    private void ScheduleSaveLocked()
    {
        // A display fallback cannot replace a profile the user could not read.
        if (!_runtimeTruth.Trusted) return;
        _dirty = true;
        _saveTimer ??= new Timer(_ => FlushPending(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _saveTimer.Change(SaveDebounce, Timeout.InfiniteTimeSpan);
    }

    private void FlushPending()
    {
        string? failure;
        List<CancellationTokenSource>? previous;
        lock (_sync)
        {
            if (_disposed || !_dirty) return;
            failure = SaveLocked();
            previous = !_runtimeTruth.Trusted ? DetachPermissionsLocked() : null;
        }
        RevokePermissions(previous);
        if (failure is not null) PersistenceFailed?.Invoke(failure);
    }

    private string? SaveLocked()
    {
        if (!_runtimeTruth.Trusted) return _runtimeTruth.LastErrorCode;
        var next = _model.Clone();
        var result = _store.Save(next, _baseline);
        _runtimeTruth = _runtimeTruth with
        {
            LastWriteStatus = result.Status,
            LastErrorCode = result.ErrorCode,
            Trusted = result.Status != SettingsStoreWriteStatus.Conflict
        };
        if (!result.Succeeded) return result.ErrorCode;
        // A disjoint edit by another instance remains on disk. Only future
        // local deltas, never this entire snapshot, can change those fields.
        _baseline = SettingsStoreLoadResult.Loaded(next);
        _dirty = false;
        return null;
    }

    // The CLI must distinguish the UI value, durable state and a successful write echo.
    // Serialize with the existing debounce writer so an older timer snapshot cannot
    // overwrite the explicitly confirmed value after this method returns.
    internal string PersistAndReadBackAppearanceMode()
    {
        List<CancellationTokenSource>? previous;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_runtimeTruth.Trusted)
                throw new IOException("Untrusted stored settings require explicit recovery in the application.");
            _saveTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (SaveLocked() is null) return ReadPersistedAppearanceMode();
            previous = !_runtimeTruth.Trusted ? DetachPermissionsLocked() : null;
        }
        RevokePermissions(previous);
        throw new IOException("The application setting could not be persisted.");
    }

    internal string ReadPersistedAppearanceMode()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var read = _store.Load();
            if (read.Status != SettingsStoreLoadStatus.Loaded)
                throw new IOException("The persisted application setting is unavailable.");
            return read.Settings.AppearanceMode ?? (read.Settings.UseDarkMode ? "dark" : "light");
        }
    }

    // ---- General ---------------------------------------------------------------------
    public string Language { get => _model.Language; set => Set(_model.Language, value, v => _model.Language = v); }
    public bool CloseToTray { get => _model.CloseToTray; set => Set(_model.CloseToTray, value, v => _model.CloseToTray = v); }
    public bool AutoScanOnStartup { get => _model.AutoScanOnStartup; set => Set(_model.AutoScanOnStartup, value, v => _model.AutoScanOnStartup = v); }
    public bool ShowSystemNotifications { get => _model.ShowSystemNotifications; set => Set(_model.ShowSystemNotifications, value, v => _model.ShowSystemNotifications = v); }
    public string AppearanceMode
    {
        get => _model.AppearanceMode ?? (_model.UseDarkMode ? "dark" : "light");
        set
        {
            if (value is not ("system" or "dark" or "light")) throw new ArgumentOutOfRangeException(nameof(value));
            bool modeChanged;
            bool darkChanged;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                modeChanged = _model.AppearanceMode != value;
                darkChanged = value != "system" && _model.UseDarkMode != (value == "dark");
                if (!modeChanged && !darkChanged) return;
                _model.AppearanceMode = value;
                if (darkChanged) _model.UseDarkMode = value == "dark";
                ScheduleSaveLocked();
            }
            // Effects can synchronously read or persist the model on either event.
            if (modeChanged) RaiseChanged(nameof(AppearanceMode));
            if (darkChanged) RaiseChanged(nameof(UseDarkMode));
        }
    }
    public bool EnableAnimations { get => _model.EnableAnimations; set => Set(_model.EnableAnimations, value, v => _model.EnableAnimations = v); }
    public bool EnableGlassEffects { get => _model.EnableGlassEffects; set => Set(_model.EnableGlassEffects, value, v => _model.EnableGlassEffects = v); }
    public string BackgroundTheme
    {
        get => _model.BackgroundTheme;
        set
        {
            if (value is not ("weather" or "starryNight" or "deepSpace" or "aurora" or "classic" or "custom")) throw new ArgumentOutOfRangeException(nameof(value));
            Set(_model.BackgroundTheme, value, v => _model.BackgroundTheme = v);
        }
    }
    public string? CustomBackgroundPath { get => _model.CustomBackgroundPath; set => Set(_model.CustomBackgroundPath, value, v => _model.CustomBackgroundPath = v); }
    public bool UseDarkMode
    {
        get => _model.UseDarkMode;
        set => AppearanceMode = value ? "dark" : "light";
    }
    public int ScanInterval { get => _model.ScanInterval; set => Set(_model.ScanInterval, value, v => _model.ScanInterval = v); }
    public bool ShowDeviceDetails { get => _model.ShowDeviceDetails; set => Set(_model.ShowDeviceDetails, value, v => _model.ShowDeviceDetails = v); }
    public bool ShowConnectionStats { get => _model.ShowConnectionStats; set => Set(_model.ShowConnectionStats, value, v => _model.ShowConnectionStats = v); }
    public bool CompactMode { get => _model.CompactMode; set => Set(_model.CompactMode, value, v => _model.CompactMode = v); }
    public string ThemeColorHex { get => _model.ThemeColorHex; set => Set(_model.ThemeColorHex, value, v => _model.ThemeColorHex = v); }

    // ---- Network ---------------------------------------------------------------------
    public bool AutoConnectKnownNetworks { get => _model.AutoConnectKnownNetworks; set => Set(_model.AutoConnectKnownNetworks, value, v => _model.AutoConnectKnownNetworks = v); }
    public bool ShowHiddenNetworks { get => _model.ShowHiddenNetworks; set => Set(_model.ShowHiddenNetworks, value, v => _model.ShowHiddenNetworks = v); }
    public bool Prefer5GHz { get => _model.Prefer5GHz; set => Set(_model.Prefer5GHz, value, v => _model.Prefer5GHz = v); }
    public int WifiScanTimeout { get => _model.WifiScanTimeout; set => Set(_model.WifiScanTimeout, value, v => _model.WifiScanTimeout = v); }
    public bool EnableBonjourDiscovery { get => _model.EnableBonjourDiscovery; set => Set(_model.EnableBonjourDiscovery, value, v => _model.EnableBonjourDiscovery = v); }
    public bool EnableMDNSResolution { get => _model.EnableMDNSResolution; set => Set(_model.EnableMDNSResolution, value, v => _model.EnableMDNSResolution = v); }
    public bool ScanCustomPorts { get => _model.ScanCustomPorts; set => Set(_model.ScanCustomPorts, value, v => _model.ScanCustomPorts = v); }
    public int DiscoveryTimeout { get => _model.DiscoveryTimeout; set => Set(_model.DiscoveryTimeout, value, v => _model.DiscoveryTimeout = v); }
    public string[] CustomServiceTypes
    {
        get => (string[])_model.CustomServiceTypes.Clone();
        set
        {
            var next = value ?? Array.Empty<string>();
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (ArrayEquals(_model.CustomServiceTypes, next)) return;
                _model.CustomServiceTypes = (string[])next.Clone();
                ScheduleSaveLocked();
            }
            RaiseChanged(nameof(CustomServiceTypes));
        }
    }
    public bool ShowTopBarIPLocation { get => _model.ShowTopBarIPLocation; set => Set(_model.ShowTopBarIPLocation, value, v => _model.ShowTopBarIPLocation = v); }
    public bool ShowTopBarNetworkSpeed { get => _model.ShowTopBarNetworkSpeed; set => Set(_model.ShowTopBarNetworkSpeed, value, v => _model.ShowTopBarNetworkSpeed = v); }
    public bool ShowTopBarNetworkLatency { get => _model.ShowTopBarNetworkLatency; set => Set(_model.ShowTopBarNetworkLatency, value, v => _model.ShowTopBarNetworkLatency = v); }
    public int ConnectionTimeout { get => _model.ConnectionTimeout; set => Set(_model.ConnectionTimeout, value, v => _model.ConnectionTimeout = v); }
    public int RetryCount
    {
        get => _model.RetryCount;
        set
        {
            if (value is < 0 or > SkyBridgeSettings.MaximumRetryCount) throw new ArgumentOutOfRangeException(nameof(value));
            Set(_model.RetryCount, value, v => _model.RetryCount = v);
        }
    }

    // ---- Devices ---------------------------------------------------------------------
    public bool AutoDiscoverAppleTv { get => _model.AutoDiscoverAppleTv; set => Set(_model.AutoDiscoverAppleTv, value, v => _model.AutoDiscoverAppleTv = v); }
    public bool ShowHomePodDevices { get => _model.ShowHomePodDevices; set => Set(_model.ShowHomePodDevices, value, v => _model.ShowHomePodDevices = v); }
    public bool ShowThirdPartyAirPlayDevices { get => _model.ShowThirdPartyAirPlayDevices; set => Set(_model.ShowThirdPartyAirPlayDevices, value, v => _model.ShowThirdPartyAirPlayDevices = v); }
    public bool AutoConnectPairedDevices { get => _model.AutoConnectPairedDevices; set => Set(_model.AutoConnectPairedDevices, value, v => _model.AutoConnectPairedDevices = v); }
    public bool ShowDeviceRSSI { get => _model.ShowDeviceRSSI; set => Set(_model.ShowDeviceRSSI, value, v => _model.ShowDeviceRSSI = v); }
    public bool ShowConnectableDevicesOnly { get => _model.ShowConnectableDevicesOnly; set => Set(_model.ShowConnectableDevicesOnly, value, v => _model.ShowConnectableDevicesOnly = v); }
    public bool HideOfflineDevices { get => _model.HideOfflineDevices; set => Set(_model.HideOfflineDevices, value, v => _model.HideOfflineDevices = v); }
    public bool SortBySignalStrength { get => _model.SortBySignalStrength; set => Set(_model.SortBySignalStrength, value, v => _model.SortBySignalStrength = v); }
    public bool ShowDeviceIcons { get => _model.ShowDeviceIcons; set => Set(_model.ShowDeviceIcons, value, v => _model.ShowDeviceIcons = v); }
    public double MinimumSignalStrength { get => _model.MinimumSignalStrength; set => Set(_model.MinimumSignalStrength, value, v => _model.MinimumSignalStrength = v); }

    // ---- File Transfer ---------------------------------------------------------------
    public string DefaultTransferPath { get => _model.DefaultTransferPath; set => Set(_model.DefaultTransferPath, value, v => _model.DefaultTransferPath = v); }
    public int MaxConcurrentConnections { get => _model.MaxConcurrentConnections; set => Set(_model.MaxConcurrentConnections, value, v => _model.MaxConcurrentConnections = v); }
    public int MaxConcurrentFileTransfers
    {
        get => _model.MaxConcurrentFileTransfers;
        set
        {
            if (value is < 1 or > SkyBridgeSettings.MaximumConcurrentFileTransfers) throw new ArgumentOutOfRangeException(nameof(value));
            Set(_model.MaxConcurrentFileTransfers, value, v => _model.MaxConcurrentFileTransfers = v);
        }
    }
    public int TransferBufferSize { get => _model.TransferBufferSize; set => Set(_model.TransferBufferSize, value, v => _model.TransferBufferSize = v); }
    public double TransferSpeedLimitMBps { get => _model.TransferSpeedLimitMBps; set => Set(_model.TransferSpeedLimitMBps, value, v => _model.TransferSpeedLimitMBps = v); }
    public bool ShowFileTransferNotifications { get => _model.ShowFileTransferNotifications; set => Set(_model.ShowFileTransferNotifications, value, v => _model.ShowFileTransferNotifications = v); }
    public bool AutoRetryFailedTransfers { get => _model.AutoRetryFailedTransfers; set => Set(_model.AutoRetryFailedTransfers, value, v => _model.AutoRetryFailedTransfers = v); }
    public bool KeepTransferHistory { get => _model.KeepTransferHistory; set => Set(_model.KeepTransferHistory, value, v => _model.KeepTransferHistory = v); }
    public bool KeepSystemAwakeDuringTransfer { get => _model.KeepSystemAwakeDuringTransfer; set => Set(_model.KeepSystemAwakeDuringTransfer, value, v => _model.KeepSystemAwakeDuringTransfer = v); }
    public bool ScanTransferFilesForVirus { get => _model.ScanTransferFilesForVirus; set => Set(_model.ScanTransferFilesForVirus, value, v => _model.ScanTransferFilesForVirus = v); }
    public string ScanLevel { get => _model.ScanLevel; set => Set(_model.ScanLevel, value, v => _model.ScanLevel = v); }

    // ---- Remote Desktop --------------------------------------------------------------
    private void RequireTrustedDesktopSettings()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_runtimeTruth.Trusted)
            throw new InvalidDataException("Restore or import valid settings before starting remote desktop.");
    }

    internal RemoteControl.DesktopStreamPreferences RequireDesktopPreferences()
    {
        lock (_sync)
        {
            RequireTrustedDesktopSettings();
            return RemoteControl.DesktopStreamPreferences.From(_model);
        }
    }

    // Read only local pointer settings while viewing. A change must never
    // change the negotiated video profile or grant input to an observer.
    internal RemoteControl.DesktopPointerPreferences RequirePointerPreferences()
    {
        lock (_sync)
        {
            RequireTrustedDesktopSettings();
            return RemoteControl.DesktopPointerPreferences.From(_model);
        }
    }

    // All subscribers, including a session starting on a worker thread, see one complete selection.
    internal void ApplyDesktopPreset(string key)
    {
        var preset = RemoteControl.DesktopVideoPreset.Resolve(key);
        var changes = new List<string>(6);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            bool lowLatency = preset.Key == "lowLatency";
            if (_model.RdLowLatency != lowLatency) changes.Add(nameof(RdLowLatency));
            if (_model.VideoResolution != preset.Resolution) changes.Add(nameof(VideoResolution));
            if (_model.VideoFrameRate != preset.Rate) changes.Add(nameof(VideoFrameRate));
            if (_model.VideoCompressionQuality != preset.Compression) changes.Add(nameof(VideoCompressionQuality));
            if (_model.EnableAdaptiveBitrate != preset.Adaptive) changes.Add(nameof(EnableAdaptiveBitrate));
            if (!_model.EnableHardwareAcceleration) changes.Add(nameof(EnableHardwareAcceleration));
            if (changes.Count == 0) return;
            _model.RdLowLatency = lowLatency;
            _model.VideoResolution = preset.Resolution;
            _model.VideoFrameRate = preset.Rate;
            _model.VideoCompressionQuality = preset.Compression;
            _model.EnableAdaptiveBitrate = preset.Adaptive;
            _model.EnableHardwareAcceleration = true;
            ScheduleSaveLocked();
        }
        foreach (var change in changes) RaiseChanged(change);
    }

    public string VideoResolution { get => _model.VideoResolution; set => Set(_model.VideoResolution, value, v => _model.VideoResolution = v); }
    public int RdKeyFrameInterval { get => _model.RdKeyFrameInterval; set => Set(_model.RdKeyFrameInterval, value, v => _model.RdKeyFrameInterval = v); }
    public bool RdLowLatency { get => _model.RdLowLatency; set => Set(_model.RdLowLatency, value, v => _model.RdLowLatency = v); }
    public bool RdPreferAppleEncoder { get => _model.RdPreferAppleEncoder; set => Set(_model.RdPreferAppleEncoder, value, v => _model.RdPreferAppleEncoder = v); }
    public string VideoFrameRate { get => _model.VideoFrameRate; set => Set(_model.VideoFrameRate, value, v => _model.VideoFrameRate = v); }
    public string VideoCompressionQuality { get => _model.VideoCompressionQuality; set => Set(_model.VideoCompressionQuality, value, v => _model.VideoCompressionQuality = v); }
    public bool EnableHardwareAcceleration { get => _model.EnableHardwareAcceleration; set => Set(_model.EnableHardwareAcceleration, value, v => _model.EnableHardwareAcceleration = v); }
    public bool EnableAdaptiveBitrate { get => _model.EnableAdaptiveBitrate; set => Set(_model.EnableAdaptiveBitrate, value, v => _model.EnableAdaptiveBitrate = v); }
    public double RdCompressionLevelDisplay { get => _model.RdCompressionLevelDisplay; set => Set(_model.RdCompressionLevelDisplay, value, v => _model.RdCompressionLevelDisplay = v); }
    public bool RdFullScreenMode { get => _model.RdFullScreenMode; set => Set(_model.RdFullScreenMode, value, v => _model.RdFullScreenMode = v); }
    public bool EnableClipboardSync { get => _model.EnableClipboardSync; set => Set(_model.EnableClipboardSync, value, v => _model.EnableClipboardSync = v); }
    public bool EnableRemoteFileTransfer { get { lock (_sync) return _model.EnableRemoteFileTransfer; } set => SetPermission(Permission.Files, value); }
    public bool EnableRemoteAudio { get { lock (_sync) return _model.EnableRemoteAudio; } set => SetPermission(Permission.Audio, value); }
    public double MouseSensitivity { get => _model.MouseSensitivity; set => Set(_model.MouseSensitivity, value, v => _model.MouseSensitivity = v); }
    public double RdScrollSensitivity { get => _model.RdScrollSensitivity; set => Set(_model.RdScrollSensitivity, value, v => _model.RdScrollSensitivity = v); }
    public bool RdEnableMouseAcceleration { get => _model.RdEnableMouseAcceleration; set => Set(_model.RdEnableMouseAcceleration, value, v => _model.RdEnableMouseAcceleration = v); }
    public bool RdEnableTrackpadGestures { get => _model.RdEnableTrackpadGestures; set => Set(_model.RdEnableTrackpadGestures, value, v => _model.RdEnableTrackpadGestures = v); }
    public bool RdEnableContextMenu { get => _model.RdEnableContextMenu; set => Set(_model.RdEnableContextMenu, value, v => _model.RdEnableContextMenu = v); }
    public int DoubleClickInterval { get => _model.DoubleClickInterval; set => Set(_model.DoubleClickInterval, value, v => _model.DoubleClickInterval = v); }
    public bool RdEnableAdaptiveQuality { get => _model.RdEnableAdaptiveQuality; set => Set(_model.RdEnableAdaptiveQuality, value, v => _model.RdEnableAdaptiveQuality = v); }
    public bool RdEnableUDPTransport { get { lock (_sync) return _model.RdEnableUDPTransport; } set => SetPermission(Permission.RoomScreen, value); }
    public int RdNetworkCompressionLevel { get => _model.RdNetworkCompressionLevel; set => Set(_model.RdNetworkCompressionLevel, value, v => _model.RdNetworkCompressionLevel = v); }
    public double RdBandwidthLimit { get => _model.RdBandwidthLimit; set => Set(_model.RdBandwidthLimit, value, v => _model.RdBandwidthLimit = v); }
    public int RdBufferSize { get => _model.RdBufferSize; set => Set(_model.RdBufferSize, value, v => _model.RdBufferSize = v); }

    // ---- System Monitor --------------------------------------------------------------
    public double SystemMonitorRefreshInterval { get => _model.SystemMonitorRefreshInterval; set => Set(_model.SystemMonitorRefreshInterval, value, v => _model.SystemMonitorRefreshInterval = v); }
    public bool EnableAutoRefresh { get => _model.EnableAutoRefresh; set => Set(_model.EnableAutoRefresh, value, v => _model.EnableAutoRefresh = v); }
    public bool ShowTrendIndicators { get => _model.ShowTrendIndicators; set => Set(_model.ShowTrendIndicators, value, v => _model.ShowTrendIndicators = v); }
    public bool EnablePerformanceAlerts { get => _model.EnablePerformanceAlerts; set => Set(_model.EnablePerformanceAlerts, value, v => _model.EnablePerformanceAlerts = v); }
    public int SystemMonitorRetentionDays { get => _model.SystemMonitorRetentionDays; set => Set(_model.SystemMonitorRetentionDays, value, v => _model.SystemMonitorRetentionDays = v); }
    public double MaxHistoryPoints { get => _model.MaxHistoryPoints; set => Set(_model.MaxHistoryPoints, value, v => _model.MaxHistoryPoints = v); }
    public bool ShowMonitorCPU { get => _model.ShowMonitorCPU; set => Set(_model.ShowMonitorCPU, value, v => _model.ShowMonitorCPU = v); }
    public bool ShowMonitorMemory { get => _model.ShowMonitorMemory; set => Set(_model.ShowMonitorMemory, value, v => _model.ShowMonitorMemory = v); }
    public bool ShowMonitorDisk { get => _model.ShowMonitorDisk; set => Set(_model.ShowMonitorDisk, value, v => _model.ShowMonitorDisk = v); }
    public bool ShowMonitorNetwork { get => _model.ShowMonitorNetwork; set => Set(_model.ShowMonitorNetwork, value, v => _model.ShowMonitorNetwork = v); }
    public bool ShowMonitorTemperature { get => _model.ShowMonitorTemperature; set => Set(_model.ShowMonitorTemperature, value, v => _model.ShowMonitorTemperature = v); }
    public bool ShowMonitorFanSpeed { get => _model.ShowMonitorFanSpeed; set => Set(_model.ShowMonitorFanSpeed, value, v => _model.ShowMonitorFanSpeed = v); }
    public string SystemMonitorChartType { get => _model.SystemMonitorChartType; set => Set(_model.SystemMonitorChartType, value, v => _model.SystemMonitorChartType = v); }
    public double CpuThreshold { get => _model.CpuThreshold; set => Set(_model.CpuThreshold, value, v => _model.CpuThreshold = v); }
    public double MemoryThreshold { get => _model.MemoryThreshold; set => Set(_model.MemoryThreshold, value, v => _model.MemoryThreshold = v); }
    public bool EnableTemperatureMonitoring { get => _model.EnableTemperatureMonitoring; set => Set(_model.EnableTemperatureMonitoring, value, v => _model.EnableTemperatureMonitoring = v); }
    public double TemperatureThreshold { get => _model.TemperatureThreshold; set => Set(_model.TemperatureThreshold, value, v => _model.TemperatureThreshold = v); }
    public bool EnableFanSpeedMonitoring { get => _model.EnableFanSpeedMonitoring; set => Set(_model.EnableFanSpeedMonitoring, value, v => _model.EnableFanSpeedMonitoring = v); }
    public double FanSpeedThreshold { get => _model.FanSpeedThreshold; set => Set(_model.FanSpeedThreshold, value, v => _model.FanSpeedThreshold = v); }
    public double DiskThreshold { get => _model.DiskThreshold; set => Set(_model.DiskThreshold, value, v => _model.DiskThreshold = v); }
    public bool EnableSoundAlerts { get => _model.EnableSoundAlerts; set => Set(_model.EnableSoundAlerts, value, v => _model.EnableSoundAlerts = v); }
    public bool EnableSystemNotifications { get => _model.EnableSystemNotifications; set => Set(_model.EnableSystemNotifications, value, v => _model.EnableSystemNotifications = v); }
    public bool EnableThermalThrottlingAlert { get => _model.EnableThermalThrottlingAlert; set => Set(_model.EnableThermalThrottlingAlert, value, v => _model.EnableThermalThrottlingAlert = v); }
    public bool EnableRemoteMonitoring { get => _model.EnableRemoteMonitoring; set => Set(_model.EnableRemoteMonitoring, value, v => _model.EnableRemoteMonitoring = v); }
    public string SystemMonitorSamplingPrecision { get => _model.SystemMonitorSamplingPrecision; set => Set(_model.SystemMonitorSamplingPrecision, value, v => _model.SystemMonitorSamplingPrecision = v); }

    // ---- Advanced --------------------------------------------------------------------
    public bool EnableVerboseLogging { get => _model.EnableVerboseLogging; set => Set(_model.EnableVerboseLogging, value, v => _model.EnableVerboseLogging = v); }
    public bool ShowDebugInfo { get => _model.ShowDebugInfo; set => Set(_model.ShowDebugInfo, value, v => _model.ShowDebugInfo = v); }
    public bool SaveNetworkLogs { get => _model.SaveNetworkLogs; set => Set(_model.SaveNetworkLogs, value, v => _model.SaveNetworkLogs = v); }
    public string LogLevel { get => _model.LogLevel; set => Set(_model.LogLevel, value, v => _model.LogLevel = v); }
    public string PerformanceMode
    {
        get => _model.PerformanceMode;
        set
        {
            if (WeatherPresentationPolicy.FrameTarget(value) is null) throw new ArgumentOutOfRangeException(nameof(value));
            Set(_model.PerformanceMode, value, v => _model.PerformanceMode = v);
        }
    }
    public bool EnableRealTimeWeather { get => _model.EnableRealTimeWeather; set => Set(_model.EnableRealTimeWeather, value, v => _model.EnableRealTimeWeather = v); }
    public bool ShowRealtimeFPS { get => _model.ShowRealtimeFPS; set => Set(_model.ShowRealtimeFPS, value, v => _model.ShowRealtimeFPS = v); }
    public bool EnableHardwareAccelerationGlobal { get => _model.EnableHardwareAccelerationGlobal; set => Set(_model.EnableHardwareAccelerationGlobal, value, v => _model.EnableHardwareAccelerationGlobal = v); }
    public bool OptimizeMemoryUsage { get => _model.OptimizeMemoryUsage; set => Set(_model.OptimizeMemoryUsage, value, v => _model.OptimizeMemoryUsage = v); }
    public bool EnableBackgroundScanning { get => _model.EnableBackgroundScanning; set => Set(_model.EnableBackgroundScanning, value, v => _model.EnableBackgroundScanning = v); }
    public bool EnableIPv6Support { get => _model.EnableIPv6Support; set => Set(_model.EnableIPv6Support, value, v => _model.EnableIPv6Support = v); }
    public bool UseNewDiscoveryAlgorithm { get => _model.UseNewDiscoveryAlgorithm; set => Set(_model.UseNewDiscoveryAlgorithm, value, v => _model.UseNewDiscoveryAlgorithm = v); }
    public bool EnableP2PDirectConnection { get => _model.EnableP2PDirectConnection; set => Set(_model.EnableP2PDirectConnection, value, v => _model.EnableP2PDirectConnection = v); }
    // A mode edit must be durable before a new identity owner can use it.
    // Notify the binding on failure too, so the previous selection is restored.
    public string PqcMode
    {
        get { lock (_sync) return _model.PqcMode; }
        set
        {
            if (!DesktopPqcMode.IsValid(value)) throw new ArgumentOutOfRangeException(nameof(value));
            string? failure;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var original = _model.PqcMode;
                if (value == original) return;
                _model.PqcMode = value;
                failure = SaveLocked();
                if (failure is not null) _model.PqcMode = original;
            }
            if (failure is not null) PersistenceFailed?.Invoke(failure);
            RaiseChanged(nameof(PqcMode));
        }
    }

    internal string RequirePqcMode()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_runtimeTruth.Trusted || !DesktopPqcMode.IsValid(_model.PqcMode))
                throw new InvalidDataException("Restore or import valid settings before starting a handshake.");
            return _model.PqcMode;
        }
    }

    public string PqcSignatureAlgorithm { get => _model.PqcSignatureAlgorithm; set => Set(_model.PqcSignatureAlgorithm, value, v => _model.PqcSignatureAlgorithm = v); }
    public bool PreferXWingHybrid { get => _model.PreferXWingHybrid; set => Set(_model.PreferXWingHybrid, value, v => _model.PreferXWingHybrid = v); }
    public double SignalStrengthAlpha { get => _model.SignalStrengthAlpha; set => Set(_model.SignalStrengthAlpha, value, v => _model.SignalStrengthAlpha = v); }

    // ---- Bulk operations -------------------------------------------------------------

    /// <summary>Export this instance's live snapshot without writing the active profile.</summary>
    public bool ExportTo(string path)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_runtimeTruth.Trusted) return false;
            var result = _store.ExportTo(path, _model.Clone());
            _runtimeTruth = _runtimeTruth with
            {
                LastWriteStatus = result.Status,
                LastErrorCode = result.Succeeded ? _runtimeTruth.LastErrorCode : result.ErrorCode
            };
            return result.Succeeded;
        }
    }

    /// <summary>A valid backup replaces live settings only after the durable commit.</summary>
    public bool ImportFrom(string path)
    {
        List<CancellationTokenSource>? previous;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var imported = _store.ImportFrom(path);
            if (!imported.Succeeded || !imported.Trusted)
            {
                _runtimeTruth = _runtimeTruth with { LastWriteStatus = null, LastErrorCode = imported.ErrorCode };
                return false;
            }
            if (!ReplaceLocked(imported, _store.Save(imported.Settings))) return false;
            previous = DetachPermissionsLocked();
        }
        RevokePermissions(previous);
        RaiseChanged(null);
        return true;
    }

    public bool Reset()
    {
        List<CancellationTokenSource>? previous;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!ReplaceLocked(SettingsStoreLoadResult.MissingDefaults(new SkyBridgeSettings()), _store.Reset()))
                return false;
            previous = DetachPermissionsLocked();
        }
        RevokePermissions(previous);
        RaiseChanged(null);
        return true;
    }

    private bool ReplaceLocked(SettingsStoreLoadResult next, SettingsStoreWriteResult result)
    {
        if (!result.Succeeded)
        {
            _runtimeTruth = _runtimeTruth with { LastWriteStatus = result.Status, LastErrorCode = result.ErrorCode };
            return false;
        }
        _saveTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _dirty = false;
        _baseline = next;
        _model = next.Settings.Clone();
        _runtimeTruth = SettingsRuntimeTruth.FromLoad(next) with { LastWriteStatus = result.Status };
        return true;
    }

    private static bool ArrayEquals(string[] a, string[] b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a.Length != b.Length)
        {
            return false;
        }

        for (var i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        string? failure;
        List<CancellationTokenSource>? previous;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            previous = DetachPermissionsLocked();
            _saveTimer?.Dispose();
            _saveTimer = null;
            failure = _dirty && _runtimeTruth.Trusted ? SaveLocked() : null;
        }
        RevokePermissions(previous);
        if (failure is not null) PersistenceFailed?.Invoke(failure);
    }
}

public sealed record SettingsRuntimeTruth(
    SettingsStoreLoadStatus LoadStatus,
    SettingsStoreWriteStatus? LastWriteStatus,
    bool Trusted,
    string LastErrorCode)
{
    public static SettingsRuntimeTruth FromLoad(SettingsStoreLoadResult result) =>
        new(result.Status, null, result.Trusted, result.ErrorCode);
}

/// <summary>Carries the name of the settings property that changed (empty == bulk/all).</summary>
public sealed class SettingsChangedEventArgs : EventArgs
{
    public SettingsChangedEventArgs(string propertyName)
    {
        PropertyName = propertyName;
    }

    public string PropertyName { get; }
}
