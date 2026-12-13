using System;
using System.Collections.Generic;
using System.Globalization;
using System.ComponentModel;
using Skybridge.WinClient.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Devices.Bluetooth.Advertisement;
using Skybridge.WinClient.Services;

namespace Skybridge.WinClient.Settings;

// =====================================================================================
//  SettingsDevicesView — Tab 3 (设备 / Devices) code-behind.
//
//  The toggles / slider are declarative two-way bindings to the SettingsCoordinator. The one
//  imperative piece is the HARDWARE-REAL Bluetooth section: the 扫描蓝牙设备 ToggleSwitch starts /
//  stops a real Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher, and the
//  蓝牙状态 / 已发现设备数 rows reflect its live state + the distinct advertisers seen. This replaces
//  the static "未扫描" placeholder with a genuine BLE scan. Fully defensive: when the radio/stack is
//  absent the watcher reports an honest "蓝牙不可用" and the toggle reverts (never a fabricated scan).
//
//  DataContext inherits the SessionViewModel from SettingsView. The scan is torn down on Unloaded
//  so a watcher never outlives the view.
// =====================================================================================
public sealed partial class SettingsDevicesView : UserControl
{
    private readonly SettingsStatusText _status = new();
    private BluetoothLEAdvertisementWatcher? _watcher;
    private readonly HashSet<ulong> _seenAddresses = new();

    public SettingsDevicesView()
    {
        InitializeComponent();
        Loaded += (_, _) => BindAirPlay(DataContext as SessionViewModel);
        DataContextChanged += (_, e) => { if (IsLoaded) BindAirPlay(e.NewValue as SessionViewModel); };
        Unloaded += OnUnloaded;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        BindAirPlay(null);
        StopScan();
        BluetoothScanToggle.IsOn = false;
    }

    private SessionViewModel? _context;
    private CancellationTokenSource? _airPlayOperation;
    private IReadOnlyList<ReceiverLabel>? _receivers;
    private bool _pageActive, _searchOnReturn;

    private void BindAirPlay(SessionViewModel? context)
    {
        if (ReferenceEquals(_context, context)) return;
        if (_context is { } previous)
        {
            previous.PropertyChanged -= OnDeviceSettingsChanged;
            previous.Settings.PropertyChanged -= OnDeviceSettingsChanged;
        }
        _context = context;
        if (context is not null)
        {
            context.PropertyChanged += OnDeviceSettingsChanged;
            context.Settings.PropertyChanged += OnDeviceSettingsChanged;
        }
        _airPlayOperation?.Cancel();
        _receivers = null;
        _pageActive = false;
        UpdateReceiverPage();
    }

    private void OnDeviceSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName) && e.PropertyName is not (
            nameof(SessionViewModel.IsSettingsSelected) or nameof(SessionViewModel.SelectedSettingsTab) or
            nameof(SettingsCoordinator.AutoDiscoverAppleTv) or nameof(SettingsCoordinator.ShowHomePodDevices) or
            nameof(SettingsCoordinator.ShowThirdPartyAirPlayDevices) or nameof(SettingsCoordinator.EnableBonjourDiscovery) or
            nameof(SettingsCoordinator.EnableMDNSResolution))) return;
        void Update()
        {
            if (_context is not null && (ReferenceEquals(_context, sender) || ReferenceEquals(_context.Settings, sender)))
                UpdateReceiverPage(e.PropertyName == nameof(SettingsCoordinator.AutoDiscoverAppleTv));
        }
        if (DispatcherQueue.HasThreadAccess) Update();
        else if (!DispatcherQueue.TryEnqueue(Update))
            WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "settings", "Receiver preferences could not update during shutdown.");
    }

    private void UpdateReceiverPage(bool automaticChanged = false)
    {
        var settings = _context?.Settings;
        var active = _context is { IsSettingsSelected: true, SelectedSettingsTab.Title: "Devices" } &&
            settings is { EnableBonjourDiscovery: true, EnableMDNSResolution: true, Service.RuntimeTruth.Trusted: true };
        bool entered = active && !_pageActive;
        _pageActive = active;
        if (!active)
        {
            _searchOnReturn = false;
            _receivers = null;
            _airPlayOperation?.Cancel();
            AirPlayScan.IsOn = AirPlayScan.IsEnabled = false;
            AirPlayNames.Text = "";
            AirPlayNames.Visibility = Visibility.Collapsed;
            AirPlayStatus.Text = _status[settings?.Service.RuntimeTruth.Trusted == false
                ? "SettingsReceiversInvalidSettings" : "SettingsReceiversEnableBonjour"];
            return;
        }
        AirPlayScan.IsEnabled = _airPlayOperation is null || !_airPlayOperation.IsCancellationRequested;
        if (entered) AirPlayStatus.Text = _status["SettingsReceiversIdle"];
        if (settings?.AutoDiscoverAppleTv == true && (entered || automaticChanged))
        {
            _searchOnReturn = _airPlayOperation?.IsCancellationRequested == true;
            if (_airPlayOperation is null) AirPlayScan.IsOn = true;
        }
        else if (automaticChanged) _searchOnReturn = false;
        RenderReceivers();
    }

    private async void OnAirPlayToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle) return;
        if (!toggle.IsOn)
        {
            if (_airPlayOperation is { } active)
            {
                toggle.IsEnabled = false;
                AirPlayStatus.Text = _status["SettingsReceiversStopping"];
                active.Cancel();
            }
            return;
        }
        if (!_pageActive || _context is not { } owner || !owner.Settings.Service.RuntimeTruth.Trusted)
        {
            toggle.IsOn = false;
            return;
        }
        if (_airPlayOperation is not null) return;
        using var scan = new CancellationTokenSource();
        _airPlayOperation = scan;
        _receivers = null;
        AirPlayNames.Text = "";
        AirPlayNames.Visibility = Visibility.Collapsed;
        AirPlayStatus.Text = _status["SettingsReceiversBusy"];
        try
        {
            var rows = await AirPlayCatalog.BrowseAsync(new NativeWindowsDnsSdBrowseClient(),
                owner.Settings.DiscoveryTimeout, scan.Token);
            scan.Token.ThrowIfCancellationRequested();
            if (ReferenceEquals(owner, _context) && _pageActive && owner.Settings.Service.RuntimeTruth.Trusted)
            {
                _receivers = rows;
                RenderReceivers();
            }
        }
        catch (OperationCanceledException) when (scan.IsCancellationRequested)
        {
            if (_pageActive) AirPlayStatus.Text = _status["SettingsReceiversStopped"];
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "settings",
                $"Receiver discovery failed ({error.GetType().Name}, {error.HResult:X8}).");
            if (_pageActive && ReferenceEquals(owner, _context))
                AirPlayStatus.Text = _status["SettingsReceiversError"];
        }
        finally
        {
            _airPlayOperation = null;
            toggle.IsOn = false;
            toggle.IsEnabled = _pageActive;
            bool restart = _searchOnReturn && _pageActive && _context?.Settings.AutoDiscoverAppleTv == true;
            _searchOnReturn = false;
            if (restart) toggle.IsOn = true;
        }
    }

    private void RenderReceivers()
    {
        if (!_pageActive || _receivers is null || _context?.Settings is not { } settings) return;
        var names = _receivers.Where(item => item.Visible(settings.ShowHomePodDevices,
            settings.ShowThirdPartyAirPlayDevices)).Select(item => item.Name).ToArray();
        AirPlayStatus.Text = string.Format(CultureInfo.CurrentCulture, _status["SettingsReceiversCount"], names.Length);
        AirPlayNames.Text = string.Join(Environment.NewLine, names);
        AirPlayNames.Visibility = names.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // 扫描蓝牙设备 ToggleSwitch — start (on) or stop (off) the real BLE advertisement watcher.
    private void OnBluetoothScanToggled(object sender, RoutedEventArgs e)
    {
        if (BluetoothScanToggle is null)
        {
            return;
        }

        if (BluetoothScanToggle.IsOn)
        {
            StartScan();
        }
        else
        {
            StopScan();
        }
    }

    private void StartScan()
    {
        if (_watcher is not null)
        {
            return;
        }

        try
        {
            lock (_seenAddresses) _seenAddresses.Clear();
            SetDiscoveredCount(0);

            _watcher = new BluetoothLEAdvertisementWatcher
            {
                ScanningMode = BluetoothLEScanningMode.Active,
            };
            _watcher.Received += OnAdvertisementReceived;
            _watcher.Stopped += OnWatcherStopped;
            _watcher.Start();
            SetStatus(_status["SettingsBleScanning"], isWarning: false);
        }
        catch (Exception error) when (IsRadioError(error))
        {
            WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "settings", $"Bluetooth scan failed ({error.HResult:X8}).");
            StopScan();
            SetStatus(_status["SettingsBleUnavailable"], isWarning: true);
            if (BluetoothScanToggle is { IsOn: true } toggle)
            {
                toggle.IsOn = false;
            }
        }
    }

    private static bool IsRadioError(Exception error) =>
        error is InvalidOperationException or UnauthorizedAccessException or NotSupportedException
            or System.Runtime.InteropServices.COMException;

    private void StopScan()
    {
        var watcher = _watcher;
        lock (_seenAddresses) _watcher = null;
        if (watcher is null)
        {
            return;
        }

        try
        {
            watcher.Received -= OnAdvertisementReceived;
            watcher.Stopped -= OnWatcherStopped;
            if (watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started) watcher.Stop();
            SetStatus(_status["SettingsDevicesBluetoothStatusValue/Text"], isWarning: true);
        }
        catch (Exception error) when (IsRadioError(error))
        {
            WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "settings", $"Bluetooth scan shutdown failed ({error.HResult:X8}).");
            SetStatus(_status["SettingsBleUnavailable"], isWarning: true);
        }
    }

    private void OnAdvertisementReceived(
        BluetoothLEAdvertisementWatcher sender,
        BluetoothLEAdvertisementReceivedEventArgs args)
    {
        lock (_seenAddresses)
        {
            if (!ReferenceEquals(_watcher, sender) || !_seenAddresses.Add(args.BluetoothAddress)) return;
        }
        if (DispatcherQueue?.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_watcher, sender)) return;
            int count;
            lock (_seenAddresses) count = _seenAddresses.Count;
            SetDiscoveredCount(count);
        }) != true) WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "settings", "Bluetooth count update declined during shutdown.");
    }

    private void OnWatcherStopped(
        BluetoothLEAdvertisementWatcher sender,
        BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        var result = args.Error;
        if (DispatcherQueue?.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_watcher, sender)) return;
            StopScan();
            SetStatus(_status[result == Windows.Devices.Bluetooth.BluetoothError.Success
                ? "SettingsBleStopped" : "SettingsBleUnavailable"], isWarning: true);
            BluetoothScanToggle.IsOn = false;
        }) != true) WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "settings", "Bluetooth shutdown update declined.");
    }

    private void SetStatus(string text, bool isWarning)
    {
        if (BluetoothStatusValue is null)
        {
            return;
        }

        BluetoothStatusValue.Text = text;
        BluetoothStatusValue.Foreground = isWarning
            ? (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SkyBridgeWarningBrush"]
            : (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SkyBridgeSuccessBrush"];
    }

    private void SetDiscoveredCount(int count)
    {
        if (BluetoothDiscoveredCount is not null)
        {
            // Mac-faithful format: settings.devices.bluetooth.discoveredCount = "已发现: %d 设备".
            BluetoothDiscoveredCount.Text = string.Format(
                CultureInfo.CurrentCulture,
                _status["SettingsBleCount"],
                count);
        }
    }
}
