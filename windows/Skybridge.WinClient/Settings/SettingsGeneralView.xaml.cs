using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Skybridge.WinClient.Services;

namespace Skybridge.WinClient.Settings;

// =====================================================================================
//  SettingsGeneralView — Tab 1 (通用 / General) code-behind.
//
//  Most controls (语言 / 扫描间隔 dropdowns, the toggles, the 主题颜色 swatch picker) two-way
//  bind straight to Settings.<Prop> on the SettingsCoordinator (DataContext = the SessionViewModel
//  inherited from SettingsView), so they need no code-behind.
//
//  The 数据管理 section's 清除缓存 affordance DOES need code-behind: it is a tappable frosted
//  Border (NOT a <Button>, to keep the frozen SettingsToolbar / SettingsMaintenance push-button
//  surfaces intact — see Scripts/verify-windows-ui-action-order.ps1:170-172). On tap it deletes
//  the REAL application cache directory (%LOCALAPPDATA%\SkyBridge\cache*) and refreshes the adjacent
//  live 当前缓存：<size> status. The size readout is computed from the actual on-disk byte count —
//  never a fabricated number — on Loaded and after every clear.
//
//  This mirrors the SettingsFileTransferView folder-picker pattern (a Border + Tapped handler doing
//  real work in code-behind), and touches no coordinator/service/DI-root file.
// =====================================================================================
public sealed partial class SettingsGeneralView : UserControl
{
    internal AccountDevicesEntry AccountEntry => GeneralAccountDevices;

    // Suppresses the restart-note + override re-apply for the FIRST SelectionChanged, which fires when
    // the two-way SelectedValue binding seeds the ComboBox from the persisted Settings.Language on
    // load (that is not a user edit). Flips true after the first SelectionChanged so every subsequent
    // change is treated as a genuine user choice.
    private bool _languageSelectionInitialized;
    private readonly SettingsStatusText _status = new();
    private bool _cacheOperationPending;

    public SettingsGeneralView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await RefreshCacheSizeAsync(clear: false);
    }

    // ---- 界面语言 (UI Language) -----------------------------------------------------------
    //
    // The ComboBox.SelectedValue two-way binds Settings.Language, so the persistence (→
    // SettingsService → %LOCALAPPDATA%\SkyBridge\settings.json) is already handled by the binding —
    // exactly like every other dropdown on this tab. This handler adds the two language-specific
    // behaviors on a genuine user change:
    //   1. Apply PrimaryLanguageOverride IMMEDIATELY (mapped from the chosen stored value via
    //      LanguageSettings) so a relaunch reflects the choice without waiting for the debounced save.
    //   2. Reveal the localized "需要重启生效 / Restart to apply / 再起動して適用" note (x:Uid strings
    //      re-resolve to the new language only on the next launch, the Mac-acceptable behavior).
    //
    // The FIRST SelectionChanged (the binding seeding the control from persisted state on load) is
    // suppressed so the note does not appear before any user interaction.
    private void OnLanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_languageSelectionInitialized)
        {
            _languageSelectionInitialized = true;
            return;
        }

        try
        {
            // The selected Tag is the stored value ("system" / "zh-Hans" / "ja" / "en-US"). Map it to
            // a BCP-47 override (null == follow the system display language).
            var storedValue = LanguageComboBox?.SelectedValue as string;
            var bcp47 = LanguageSettings.MapStoredValueToBcp47(storedValue);

            Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride =
                string.IsNullOrWhiteSpace(bcp47) ? string.Empty : bcp47.Trim();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // Startup also reads the persisted language before constructing the window.
            WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "settings", "Language override unavailable in the current process.");
        }

        if (LanguageRestartNote is not null)
        {
            LanguageRestartNote.Visibility = Visibility.Visible;
        }
    }

    // ---- 清除缓存 -------------------------------------------------------------------------
    //
    // The application cache lives under %LOCALAPPDATA%\SkyBridge in directories/files whose name
    // starts with "cache" (case-insensitive) — matching the Mac contract's "%LOCALAPPDATA%\SkyBridge
    // \cache*" glob. We compute the total size by walking those entries, and clear by deleting them.
    private static string CacheRoot =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkyBridge");

    private async void OnClearCacheTapped(object sender, TappedRoutedEventArgs e) =>
        await RefreshCacheSizeAsync(clear: true);

    private async Task RefreshCacheSizeAsync(bool clear)
    {
        if (_cacheOperationPending) return;
        _cacheOperationPending = true;
        ClearCacheAffordance.IsHitTestVisible = false;
        try
        {
            var bytes = await Task.Run(() => SettingsCache.Measure(CacheRoot, clear));
            CacheSizeStatus.Text = string.Format(CultureInfo.CurrentCulture,
                _status["SettingsCacheMeasured"], FormatBytes(bytes));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            CacheSizeStatus.Text = _status[clear ? "SettingsCacheClearFailed" : "SettingsCacheReadFailed"];
        }
        finally
        {
            _cacheOperationPending = false;
            ClearCacheAffordance.IsHitTestVisible = true;
        }
    }

    // Human-readable byte formatter (B / KB / MB / GB), invariant culture.
    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = bytes;
        int unit = 0;
        while (size >= 1024d && unit < units.Length - 1)
        {
            size /= 1024d;
            unit++;
        }

        var format = unit == 0 ? "0" : "0.0";
        return size.ToString(format, CultureInfo.InvariantCulture) + " " + units[unit];
    }
}
