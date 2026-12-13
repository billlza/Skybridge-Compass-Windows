using System;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Skybridge.WinClient.Services;
using Windows.UI.ViewManagement;
using Windows.System.Power;

namespace Skybridge.WinClient;

public sealed partial class MainWindow
{
    private WindowsTrayIcon? _trayIcon;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _fpsTimer;
    private long _fpsSampleTimestamp, _fpsSampleFrames;
    private readonly WindowLifetimeController _windowLifetime;
    private readonly UISettings _uiSettings = new();

    private void ConfigureWindowLifetime()
    {
        ViewModel.Settings.PropertyChanged += OnLifetimeSettingsChanged;
        AppWindow.Changed += OnLifetimeWindowChanged;
        RootShell.Loaded += OnLifetimeLoaded;
        _uiSettings.AnimationsEnabledChanged += OnSystemAnimationChanged;
        PowerManager.EnergySaverStatusChanged += OnEnergySaverChanged;
        UpdateWeatherAnimationEnvironment();
        QueueLifetimeAction(UpdateTrayPreference);
    }

    private bool EnsureTrayIcon()
    {
        _trayIcon ??= new WindowsTrayIcon(WinRT.Interop.WindowNative.GetWindowHandle(this),
            System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "SkyBridgeCompass.ico"),
            Title, RemoteControlText("TrayOpen"), RemoteControlText("TrayExit"),
            () => QueueLifetimeAction(RestoreMainWindow),
            () => QueueLifetimeAction(RequestApplicationExit),
            error => QueueLifetimeAction(() => ReportTrayFailure(error)),
            ending => _windowLifetime.SessionEnding = ending);
        return _trayIcon.EnsureVisible();
    }

    private void QueueLifetimeAction(Action action)
    {
        if (!DispatcherQueue.TryEnqueue(() => { if (!_hostShutdownComplete) action(); }))
            WindowsRuntimeLog.Write(WindowsLogLevel.Error, "tray", "The window dispatcher rejected a notification area action.");
    }

    private void RestoreMainWindow()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
        UpdateWeatherAnimationEnvironment();
    }

    private async void RequestApplicationExit()
    {
        _windowLifetime.RequestExit();
        await ShutdownAsync();
    }

    private void ReportTrayFailure(Exception error)
    {
        WindowsRuntimeLog.Write(WindowsLogLevel.Error, "tray", error.ToString());
        RestoreMainWindow();
        _notifications.Add(RemoteControlText("TrayUnavailableTitle"), RemoteControlText("TrayUnavailableDetail"), "\uE7BA");
        if (RootShell.IsLoaded) ShowNotifications();
    }

    private void UpdateTrayPreference()
    {
        if (ViewModel.Settings.CloseToTray)
        {
            try
            {
                if (!EnsureTrayIcon()) throw new InvalidOperationException("The notification area icon could not be registered.");
            }
            catch (Exception error) { ReportTrayFailure(error); }
        }
        else
        {
            if (_trayIcon is not null && !AppWindow.IsVisible) RestoreMainWindow();
            _trayIcon?.Remove();
        }
    }

    private void OnLifetimeSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ViewModel.Settings.EnableAutoRefresh) or nameof(ViewModel.Settings.SystemMonitorRefreshInterval))
            ViewModel.MonitorPreferencesChanged(args.PropertyName == nameof(ViewModel.Settings.EnableAutoRefresh));
        if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(ViewModel.Settings.CloseToTray))
            UpdateTrayPreference();
        if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(ViewModel.Settings.EnableAnimations))
            RefreshMotionPreference();
        else if (args.PropertyName is nameof(ViewModel.Settings.PerformanceMode) or nameof(ViewModel.Settings.ShowRealtimeFPS))
            UpdateWeatherAnimationEnvironment();
    }

    private void OnLifetimeLoaded(object sender, RoutedEventArgs args) => UpdateWeatherAnimationEnvironment();
    private void OnLifetimeWindowChanged(AppWindow sender, AppWindowChangedEventArgs args) => UpdateWeatherAnimationEnvironment();
    private void OnSystemAnimationChanged(UISettings sender, object args) => QueueLifetimeAction(RefreshMotionPreference);
    private void OnEnergySaverChanged(object? sender, object args) => QueueLifetimeAction(UpdateWeatherAnimationEnvironment);

    private void UpdateWeatherAnimationEnvironment()
    {
        bool visible = AppWindow.IsVisible &&
            AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        int framesPerSecond = PowerManager.EnergySaverStatus == EnergySaverStatus.On || ViewModel.Settings.PerformanceMode == "powerSaving"
            ? 24 : ViewModel.Settings.PerformanceMode == "extreme" ? 60 : 30;
        ViewModel.SetMonitorVisible(visible && !_hostShutdownInProgress);
        WeatherBackdrop.SetAnimationEnvironment(visible, MotionAllowed, framesPerSecond);
        if (visible && !_hostShutdownInProgress && ViewModel.Settings.ShowRealtimeFPS)
        {
            if (_fpsTimer is null)
            {
                _fpsTimer = DispatcherQueue.CreateTimer();
                _fpsTimer.Interval = TimeSpan.FromSeconds(1);
                _fpsTimer.Tick += OnFpsSample;
            }
            if (!_fpsTimer.IsRunning)
            {
                _fpsSampleFrames = WeatherBackdrop.PresentedFrames;
                _fpsSampleTimestamp = Stopwatch.GetTimestamp();
                _fpsTimer.Start();
            }
        }
        else if (_fpsTimer?.IsRunning == true)
        {
            _fpsTimer.Stop();
            TopBarPresentedFps.Text = "—";
        }
    }

    private void OnFpsSample(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        long now = Stopwatch.GetTimestamp(), frames = WeatherBackdrop.PresentedFrames;
        var elapsed = Stopwatch.GetElapsedTime(_fpsSampleTimestamp, now);
        TopBarPresentedFps.Text = ((frames - _fpsSampleFrames) / elapsed.TotalSeconds).ToString("F0");
        _fpsSampleTimestamp = now;
        _fpsSampleFrames = frames;
    }

    private void DisposeWindowLifetime()
    {
        ViewModel.Settings.PropertyChanged -= OnLifetimeSettingsChanged;
        AppWindow.Changed -= OnLifetimeWindowChanged;
        RootShell.Loaded -= OnLifetimeLoaded;
        _uiSettings.AnimationsEnabledChanged -= OnSystemAnimationChanged;
        PowerManager.EnergySaverStatusChanged -= OnEnergySaverChanged;
        if (_fpsTimer is not null)
        {
            _fpsTimer.Stop();
            _fpsTimer.Tick -= OnFpsSample;
        }
        _trayIcon?.Dispose();
        _trayIcon = null;
    }
}
