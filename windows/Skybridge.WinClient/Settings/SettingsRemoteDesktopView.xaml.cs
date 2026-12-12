using System;
using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Skybridge.WinClient.ViewModels;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.Settings;

// =====================================================================================
// Presets update all linked settings before notifying the live summary.
public sealed partial class SettingsRemoteDesktopView : UserControl
{
    private readonly SettingsStatusText _status = new();
    private SettingsCoordinator? _coordinator;
    private bool _applyingPreset;

    public SettingsRemoteDesktopView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    // Resolve the SettingsCoordinator from the inherited DataContext (the SessionViewModel).
    private SettingsCoordinator? Settings => (DataContext as SessionViewModel)?.Settings;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var coordinator = Settings;
        if (coordinator is null)
        {
            return;
        }

        // Subscribe once (defensive against a re-Loaded without an intervening Unloaded).
        if (!ReferenceEquals(_coordinator, coordinator))
        {
            if (_coordinator is not null)
            {
                _coordinator.PropertyChanged -= OnCoordinatorPropertyChanged;
            }

            _coordinator = coordinator;
            _coordinator.PropertyChanged += OnCoordinatorPropertyChanged;
        }

        SyncPresetSelectionToCurrentConfig();
        UpdateStatusHeader();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_coordinator is not null)
        {
            _coordinator.PropertyChanged -= OnCoordinatorPropertyChanged;
            _coordinator = null;
        }
    }

    private void OnCoordinatorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A null/empty name is a bulk change (Import / Reset) — refresh everything. Otherwise only
        // the five keys that feed the status header / preset reflection matter here.
        var name = e.PropertyName;
        if (string.IsNullOrEmpty(name)
            || name == nameof(SettingsCoordinator.VideoResolution)
            || name == nameof(SettingsCoordinator.VideoFrameRate)
            || name == nameof(SettingsCoordinator.VideoCompressionQuality)
            || name == nameof(SettingsCoordinator.EnableHardwareAcceleration)
            || name == nameof(SettingsCoordinator.EnableAdaptiveBitrate))
        {
            // Re-marshal in case the change was raised off the UI thread (bulk import path).
            if (DispatcherQueue is { } queue && !queue.HasThreadAccess)
            {
                queue.TryEnqueue(() =>
                {
                    SyncPresetSelectionToCurrentConfig();
                    UpdateStatusHeader();
                });
                return;
            }

            SyncPresetSelectionToCurrentConfig();
            UpdateStatusHeader();
        }
    }

    // =================================================================================
    //  预设方案 — apply the real Mac preset combo to the EXISTING coordinator props.
    // =================================================================================
    private void OnPresetSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Ignore the programmatic re-selection done by SyncPresetSelectionToCurrentConfig.
        if (_applyingPreset)
        {
            return;
        }

        var coordinator = Settings;
        if (coordinator is null || PresetGroup?.SelectedItem is not RadioButton { Tag: string presetTag })
        {
            return;
        }

        coordinator.ApplyDesktopPreset(presetTag);
    }

    private void SyncPresetSelectionToCurrentConfig()
    {
        if (PresetGroup is null)
        {
            return;
        }

        var coordinator = Settings;
        var matched = coordinator is null ? null : MatchPreset(coordinator);

        _applyingPreset = true;
        try
        {
            if (matched is null)
            {
                PresetGroup.SelectedIndex = -1;
                return;
            }

            for (var i = 0; i < PresetGroup.Items.Count; i++)
            {
                if (PresetGroup.Items[i] is RadioButton { Tag: string tag } && tag == matched)
                {
                    PresetGroup.SelectedIndex = i;
                    return;
                }
            }

            PresetGroup.SelectedIndex = -1;
        }
        finally
        {
            _applyingPreset = false;
        }
    }

    private static string? MatchPreset(SettingsCoordinator c) =>
        DesktopVideoPreset.Match(c.VideoResolution, c.VideoFrameRate, c.VideoCompressionQuality,
            c.EnableAdaptiveBitrate, c.EnableHardwareAcceleration);

    private void UpdateStatusHeader()
    {
        var coordinator = Settings;
        if (coordinator is null
            || ConfigSummaryText is null
            || StatusBadge is null
            || StatusBadgeText is null
            || EstimatedRateText is null
            || LoadTierText is null)
        {
            return;
        }

        var res = coordinator.VideoResolution;
        var fps = coordinator.VideoFrameRate;
        var comp = coordinator.VideoCompressionQuality;
        var hwOn = coordinator.EnableHardwareAcceleration;
        var adaptive = coordinator.EnableAdaptiveBitrate;

        // 当前配置 summary: "1080P (Full HD) · 30 fps · 平衡压缩 [· 硬件加速 · 自适应比特率]".
        var summary = $"{ResolutionDisplayName(res)} · {FrameRateDisplayName(fps)} · {CompressionDisplayName(comp)}";
        if (hwOn)
        {
            summary += " · " + _status["SettingsRemoteHardware"];
        }

        if (adaptive)
        {
            summary += " · " + _status["SettingsRemoteDesktopAdaptiveBitrateLabel/Text"];
        }

        ConfigSummaryText.Text = summary;

        // 预估传输率 — exact Mac formula: base-rate(res) × (fps/30) × compression-ratio, → MB/s.
        var baseRateBytesPerSec = ResolutionBaseRate(res);
        var rateBytesPerSec = baseRateBytesPerSec * FrameRateMultiplier(fps) * CompressionRatio(comp);
        var rateMbps = rateBytesPerSec / (1024.0 * 1024.0);
        EstimatedRateText.Text = string.Format(CultureInfo.InvariantCulture, "{0:0.0} MB/s", rateMbps);

        // 负载 tier (Mac status.load.*): >10 高, >5 中, else 低.
        string loadLabel;
        Brush loadBrush;
        if (rateMbps > 10.0)
        {
            loadLabel = _status["SettingsRemoteLoadHigh"];
            loadBrush = WarningBrush;
        }
        else if (rateMbps > 5.0)
        {
            loadLabel = _status["SettingsRemoteLoadMedium"];
            loadBrush = AccentBrush;
        }
        else
        {
            loadLabel = _status["SettingsRemoteDesktopLoadTierLow/Text"];
            loadBrush = SuccessBrush;
        }

        LoadTierText.Text = loadLabel;
        LoadTierText.Foreground = loadBrush;

        // 已优化 / 需调整 — mirrors the Mac updateOptimalStatus thresholds: not optimal if the rate
        // is too high, hardware-accel is off, 4K@60 with no compression, or adaptive-bitrate off.
        var isOptimal = true;
        if (rateMbps > 10.0)
        {
            isOptimal = false;
        }

        if (!hwOn)
        {
            isOptimal = false;
        }

        if (res == "uhd4k" && fps == "fps60" && comp == "none")
        {
            isOptimal = false;
        }

        if (!adaptive)
        {
            isOptimal = false;
        }

        if (isOptimal)
        {
            StatusBadgeText.Text = _status["SettingsRemoteDesktopStatusBadgeOptimized/Text"];
            StatusBadgeText.Foreground = SuccessBrush;
            StatusBadge.BorderBrush = SuccessBrush;
        }
        else
        {
            StatusBadgeText.Text = _status["SettingsRemoteReview"];
            StatusBadgeText.Foreground = WarningBrush;
            StatusBadge.BorderBrush = WarningBrush;
        }
    }

    // ---- Mac-faithful value maps (FileTransferModels.swift) --------------------------

    private static string ResolutionDisplayName(string tag) => tag switch
    {
        "hd720p" => "720P (HD)",
        "hd1080p" => "1080P (Full HD)",
        "qhd2k" => "2K (QHD)",
        "uhd4k" => "4K (Ultra HD)",
        "apple5k" => "5K (Apple Retina)",
        _ => "1080P (Full HD)",
    };

    // Base data rate in bytes/sec (VideoTransferConfiguration.estimatedDataRate baseRate switch).
    private static double ResolutionBaseRate(string tag) => tag switch
    {
        "hd720p" => 5_000_000d * 720 * 1280 / (1080 * 1920),
        "hd1080p" => 5_000_000d,
        "qhd2k" => 12_000_000d,
        "uhd4k" => 25_000_000d,
        "apple5k" => 40_000_000d,
        _ => 5_000_000d,
    };

    private static string FrameRateDisplayName(string tag) => tag switch
    {
        "fps15" => "15 fps",
        "fps30" => "30 fps",
        "fps60" => "60 fps",
        "fps120" => "120 fps",
        _ => "30 fps",
    };

    // VideoFrameRate.dataRateMultiplier = rawValue / 30.
    private static double FrameRateMultiplier(string tag) => tag switch
    {
        "fps15" => 15d / 30d,
        "fps30" => 30d / 30d,
        "fps60" => 60d / 30d,
        "fps120" => 120d / 30d,
        _ => 1d,
    };

    private string CompressionDisplayName(string tag) => tag switch
    {
        "none" => _status["SettingsRemoteDesktopCompressionNone/Content"],
        "fast" => _status["SettingsRemoteDesktopCompressionFast/Content"],
        "balanced" => _status["SettingsRemoteDesktopCompressionBalanced/Content"],
        "maximum" => _status["SettingsRemoteDesktopCompressionMaximum/Content"],
        _ => _status["SettingsRemoteDesktopCompressionBalanced/Content"],
    };

    // VideoCompressionQuality.compressionRatio (1.0 = no compression).
    private static double CompressionRatio(string tag) => tag switch
    {
        "none" => 1.0,
        "fast" => 0.8,
        "balanced" => 0.6,
        "maximum" => 0.4,
        _ => 0.6,
    };

    // ---- Brush helpers (resolved from the app resources, like SettingsDevicesView) --
    private static Brush SuccessBrush => (Brush)Application.Current.Resources["SkyBridgeSuccessBrush"];
    private static Brush WarningBrush => (Brush)Application.Current.Resources["SkyBridgeWarningBrush"];
    private static Brush AccentBrush => (Brush)Application.Current.Resources["SkyBridgeAccentBrush"];
}
