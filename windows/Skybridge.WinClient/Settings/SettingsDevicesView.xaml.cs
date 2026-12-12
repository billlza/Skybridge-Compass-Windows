using System;
using System.Collections.Generic;
using System.Globalization;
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
        Unloaded += OnUnloaded;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopScan();
        BluetoothScanToggle.IsOn = false;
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
