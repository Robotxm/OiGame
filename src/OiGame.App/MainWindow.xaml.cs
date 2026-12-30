using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using OiGame.Configuration;
using OiGame.Lighting;
using OiGame.Monitoring;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using Microsoft.Win32;
using WinUIEditor;

namespace OiGame.App;

public sealed partial class MainWindow : Window
{
    private enum LoadState { Loading, Ready, Failed }
    private enum ConnectionStatus { Connecting, Connected, Disconnected, LightingConflict, Failed }

    private readonly ProfileStore _store = new();
    private AppProfile _profile = new();
    private MonitoringService? _monitor;
    private LightingCoordinator? _lighting;
    private MonitoringSnapshot? _snapshot;
    private MonitoringSnapshot? _startupReadings;
    private LoadState _sensorLoadState = LoadState.Loading;
    private readonly MonitoringHistory _history = new();
    private MonitoringView? _monitoringView;
    private double _monitoringOffset;
    private bool _readingsPending;
    // Session changes must wait for both workers. Lighting edits only need the
    // operation lock, which startup yields while waiting for the first sample.
    private readonly SemaphoreSlim _session = new(1, 1);
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly AutoStartAccess _autoStart = new(AutoStart.Read, AutoStart.SetEnabled, AutoStart.UpgradeLegacyTask);
    private Task _initialPreferences = Task.CompletedTask;
    private readonly CancellationTokenSource _shutdown = new();
    private bool _connecting;
    private DeviceStartup.SceneRestore? _startupLighting;
    private bool LightingReady => _lighting != null && (!_connecting || _startupLighting != null);
    private readonly EditQueue _edits = new();
    private static readonly MonitoringOptions MonitorOptions = new() { Interval = TimeSpan.FromSeconds(1) };
    private string? _profileWarning;
    private bool _profileDirty;
    private CancellationTokenSource? _importRead;
    private ContentDialog? _importPreview;
    private string _page = "monitoring";
    private bool _closing, _shutdownComplete, _resumeMonitoring, _resumeLighting;
    private readonly TrayIcon _trayIcon;
    private readonly DispatcherTimer _toastTimer = new();
    private readonly LightingSelection _lightingSelection = new();
    private LightingPreferences _lightingPreferences = new();
    private readonly List<ChannelEditor> _channelEditors = [];
    private ComboBox? _mode, _effect;
    private Slider? _brightness;
    private NumberBox? _speed, _fps, _sensitivity;
    private ColorPicker? _color;
    private TemperatureEditor? _temperatureEditor;
    private bool _temperatureBusy;

    public MainWindow()
    {
        InitializeComponent();
        // The pane footer isn't in the visual tree yet, so TargetName can't resolve the dot.
        Storyboard.SetTarget(ConnectionFade, ConnectionDot);
        SetConnectionStatus(ConnectionStatus.Connecting);
        Navigation.DisplayModeChanged += (_, _) => UpdateNavigationLayout();
        UpdateNavigationLayout();
        ConnectionError.ActionButton = Action("重新连接", ConnectAsync);
        LightingRetry.Content = Action("重新连接", RetryLightingAsync);
        _toastTimer.Tick += (_, _) => DismissToast();
        Title = "OiGame";
        TitleBarIcon.Loaded += OnTitleBarIconLoaded;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        CenterWindow();
        InitializeAppearance();
        AppWindow.Changed += OnWindowChanged;
        Activated += OnPawnIoActivated;
        SystemEvents.PowerModeChanged += OnPowerChanged;
        _trayIcon = new TrayIcon(WinRT.Interop.WindowNative.GetWindowHandle(this),
            () => Root.ActualTheme == ElementTheme.Dark,
            () => DispatcherQueue.TryEnqueue(BringToFront),
            () => DispatcherQueue.TryEnqueue(async () => await ShutdownAsync()),
            () => DispatcherQueue.TryEnqueue(async () => await EnsureTrayIconAsync()));
        Closed += (_, _) => { _trayIcon.Dispose(); _shutdown.Dispose(); };
        AppWindow.Closing += async (_, args) =>
        {
            if (_shutdownComplete) return;
            args.Cancel = true;
            if (_closing) return;
            if (_appearance.MinimizeToTrayOnClose)
            {
                if (_trayIcon.TryShow())
                {
                    DismissImport();
                    AppWindow.Hide();
                    await _edits.FlushAsync();
                    return;
                }
                Log("托盘", "无法创建托盘图标，将正常退出。");
            }
            await ShutdownAsync();
        };
    }

    internal void BringToFront()
    {
        if (_closing) return;
        if (!AppWindow.IsVisible) AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
        SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        // Restoring an already active window need not raise another Activated event.
        _ = CheckPawnIoOnShowAsync();
    }

    private async Task ShutdownAsync()
    {
        if (_closing) return;
        _closing = true;
        AppWindow.Changed -= OnWindowChanged;
        _shutdown.Cancel();
        DismissToast();
        Root.IsHitTestVisible = false;
        DismissImport();
        _pawnIoDialog?.Hide();
        SystemEvents.PowerModeChanged -= OnPowerChanged;
        // A queued edit also takes _operations. Drain it before acquiring the shutdown lock.
        await _edits.FlushAsync();
        await Run(async () =>
        {
            try { if (_profileDirty) await AutoSaveProfileAsync(_profile); }
            finally { await DisconnectAsync(); }
        }, allowClosing: true);
        await _autoStart.DrainAsync();
        ReleaseLightingEditors();
        _shutdownComplete = true;
        Close();
    }

    private async Task EnsureTrayIconAsync()
    {
        // Explorer may still be starting at logon or after a taskbar restart.
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (attempt > 0) await Task.Delay(1000);
            if (_closing || _trayIcon.TryShow()) return;
        }
        Log("托盘", "无法创建托盘图标，已显示主窗口。");
        if (!AppWindow.IsVisible) BringToFront();
    }

    internal async Task LaunchAsync(bool autoStart)
    {
        var upgrade = autoStart ? Task.CompletedTask : UpgradeAutoStartAsync();
        Render();
        if (!autoStart || !_appearance.MinimizeToTrayOnAutoStart) Activate();
        var showTrayIcon = EnsureTrayIconAsync();
        await Run(async () =>
        {
            _initialPreferences = LoadStartupPreferencesAsync();
            await _initialPreferences;
            _pawnIoInstalled = ReadPawnIoStatus();
            _pawnIoPromptPending = _pawnIoInstalled == false;
            await PromptForPawnIoAsync();
            if (!_closing) await ConnectAsync();
        }, failure: "无法启动，请重启 OiGame。");
        await Task.WhenAll(showTrayIcon, upgrade);
    }

    private async Task UpgradeAutoStartAsync()
    {
        try { await _autoStart.UpgradeLegacyTaskAsync(); }
        catch (Exception ex) { Log("开机自启动", ex.Message); }
    }

    private async Task LoadStartupPreferencesAsync()
    {
        await LoadProfileAsync();
        try { _lightingPreferences = LightingPreferences.Load(_store.DataDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // An unreadable preference must not silently re-enable a conflicting SDK.
            _lightingPreferences = new() { LoadDramLighting = false };
            Log("灯效设置", $"无法读取设置，已跳过内存灯光。{ex.Message}");
        }
        try { _lightingSelection.Load(_store.DataDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { Log("灯效设备选择", ex.Message); }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    private void CenterWindow()
    {
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var work = display.WorkArea;
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d;
        var width = (int)Math.Min(1440 * scale, work.Width * .92);
        var height = (int)Math.Min(960 * scale, work.Height * .92);
        AppWindow.MoveAndResize(new RectInt32(work.X + (work.Width - width) / 2,
            work.Y + (work.Height - height) / 2, width, height), display);
    }

    private async Task Run(Func<Task> operation, string? failure = "请稍后重试。", bool allowClosing = false,
        bool allowDuringStartup = false)
    {
        if (!allowDuringStartup) await _session.WaitAsync();
        await _operations.WaitAsync();
        try { await RunWithFeedbackAsync(operation, failure, allowClosing); }
        finally
        {
            _operations.Release();
            if (!allowDuringStartup) _session.Release();
        }
    }

    private async Task RunWithFeedbackAsync(Func<Task> operation, string? failure, bool allowClosing = false)
    {
        if (_closing && !allowClosing) return;
        try { await operation(); }
        catch (Exception ex)
        {
            Log("错误", ex.ToString());
            if (!_closing && failure != null) Show("", UserFeedback.Failure(ex, failure), InfoBarSeverity.Error);
        }
    }

    private static void Log(string category, string text) => DiagnosticsLog.Write(category, text);

    private void Show(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Informational, bool blueInfo = false)
    {
        if (_closing) return;
        _toastTimer.Stop();
        ToastTitle.Text = title;
        ToastTitle.Visibility = title.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ToastMessage.Text = message;
        ToastMessage.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var (glyph, style) = severity switch
        {
            InfoBarSeverity.Success => ("\uE930", "SuccessIconStyle"),
            InfoBarSeverity.Warning => ("\uE7BA", "WarningIconStyle"),
            InfoBarSeverity.Error => ("\uE783", "ErrorIconStyle"),
            _ => ("\uE946", blueInfo ? "BlueInfoIconStyle" : "InfoIconStyle")
        };
        ToastIcon.Glyph = glyph;
        ToastIcon.Style = (Style)Toast.Resources[style];
        Toast.Visibility = Visibility.Visible;
        UpdateToastBackdrop();
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(title.Length == 0 ? ToastMessage : ToastTitle);
        peer?.RaiseNotificationEvent(AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent,
            $"{title} {message}".Trim(), "OiGame.Notification");
        _toastTimer.Interval = TimeSpan.FromSeconds(severity is InfoBarSeverity.Warning or InfoBarSeverity.Error ? 9 : 2.5);
        _toastTimer.Start();
    }

    private void OnDismissToast(object sender, RoutedEventArgs args) => DismissToast();

    private void DismissToast()
    {
        _toastTimer.Stop();
        Toast.Visibility = Visibility.Collapsed;
        UpdateToastBackdrop();
    }

    private void SetConnectionStatus(ConnectionStatus status)
    {
        var (text, style) = status switch
        {
            ConnectionStatus.Connecting => ("正在连接", "Neutral"),
            ConnectionStatus.Connected => ("设备已连接", "Connected"),
            ConnectionStatus.Disconnected => ("设备已断开", "Neutral"),
            ConnectionStatus.LightingConflict => ("灯效冲突", "LightingConflict"),
            ConnectionStatus.Failed => ("连接失败", "Failed"),
            _ => throw new ArgumentOutOfRangeException(nameof(status))
        };
        SourceBadge.Text = text;
        ConnectionDot.Style = (Style)ConnectionDot.Resources[style];
        var animate = status == ConnectionStatus.Connecting && new UISettings().AnimationsEnabled;
        if (!animate) ConnectionPulse.Stop();
        else if (ConnectionPulse.GetCurrentState() != ClockState.Active) ConnectionPulse.Begin();
    }

    private async Task DisconnectAsync(ConnectionStatus finalStatus = ConnectionStatus.Disconnected)
    {
        var monitor = _monitor; var lighting = _lighting;
        _monitor = null; _lighting = null;
        _lightingConflict = null;
        _restoreLightingOnRetry = false;
        var errors = new List<Exception>();
        if (monitor != null)
        {
            monitor.StartupReadingsAvailable -= OnStartupReadings;
            monitor.SnapshotAvailable -= OnSnapshot;
            try { await monitor.DisposeAsync(); } catch (Exception ex) { errors.Add(ex); }
        }
        if (lighting != null) { try { await lighting.DisposeAsync(); } catch (Exception ex) { errors.Add(ex); } }
        _snapshot = _snapshot?.AsStale();
        SetConnectionStatus(finalStatus);
        if (errors.Count > 0) throw new AggregateException("硬件会话清理失败，请查看诊断日志。", errors);
    }

    private void OnPowerChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.StatusChange) return;
        DispatcherQueue.TryEnqueue(async () => await Run(async () =>
        {
            if (args.Mode == PowerModes.Suspend)
            {
                _resumeMonitoring = _monitor?.State == MonitoringState.Running;
                _resumeLighting = _lighting != null;
                var failures = new List<Exception>();
                if (_monitor != null) { try { await _monitor.SuspendAsync(); } catch (Exception ex) { failures.Add(ex); } }
                if (_lighting != null) { try { await _lighting.SuspendAsync(); } catch (Exception ex) { failures.Add(ex); } }
                _snapshot = _snapshot?.AsStale(); UpdateReadings();
                if (failures.Count > 0) throw new AggregateException(failures);
            }
            else if (args.Mode == PowerModes.Resume)
            {
                var monitoring = _resumeMonitoring && _monitor != null ? _monitor.ResumeAsync() : Task.CompletedTask;
                var lighting = _resumeLighting && _lighting != null
                    ? UpdateLightingConnectionAsync(() => _lighting.InitializeAsync(_shutdown.Token)) : Task.CompletedTask;
                try { await Task.WhenAll(monitoring, lighting); }
                finally { _resumeMonitoring = _resumeLighting = false; }
                if (_closing) return;
                Render();
                if (_lightingConflict == null) Show("已从休眠恢复", "设备信息已刷新，可重新应用灯效场景。");
            }
        }, failure: args.Mode == PowerModes.Resume ? "唤醒后无法连接设备，请重启 OiGame。" : null));
    }

    private void BeginSensorLoad()
    {
        _startupReadings = null;
        _snapshot = null;
        _history.Clear();
        _sensorLoadState = LoadState.Loading;
        UpdateReadings();
    }

    private void FailSensorLoad()
    {
        _startupReadings = null;
        _sensorLoadState = LoadState.Failed;
        UpdateReadings();
    }

    private async Task WhileWaitingForSensorsAsync(DeviceStartup.SceneRestore restore, Task firstSample)
    {
        _startupLighting = restore;
        if (_page is "lighting-basic" or "lighting-advanced" or "diagnostics") Render();
        _operations.Release();
        try { await firstSample; }
        finally
        {
            // Rejoin outstanding edits before delayed restore, cleanup or shutdown.
            await _operations.WaitAsync();
        }
    }

    private async Task ConnectAsync()
    {
        _connecting = true;
        ConnectionError.IsOpen = false;
        SetConnectionStatus(ConnectionStatus.Connecting);
        try
        {
            BeginSensorLoad();
            if (_profile.Monitoring.Provider == "notebook") throw new ActionRequiredException("不支持当前监控方式，请将配置文件中的 provider 改为 auto。");
            var provider = new LibreMonitoringProvider(message => Log("LibreHardwareMonitor", message));
            _monitor = new MonitoringService(provider, MonitorOptions);
            _monitor.StartupReadingsAvailable += OnStartupReadings;
            _monitor.SnapshotAvailable += OnSnapshot;
            var restore = _profile.Lighting.RestoreOnLaunch && _profile.Lighting.Devices.Count > 0;
            var (sample, restoreError, conflict) = await DeviceStartup.ConnectAsync(_monitor, RestartLightingAsync,
                restore ? PrepareProfileRequests : null, ApplyProfileRequestsAsync, _shutdown.Token, WhileWaitingForSensorsAsync);
            if (_closing) return;
            if (conflict != null)
            {
                _restoreLightingOnRetry = restore;
                await HandleLightingConflictAsync(conflict);
            }
            else if (_lightingConflict == null) SetConnectionStatus(ConnectionStatus.Connected);
            Log("连接", $"{provider.SourceName}，原始读数 {sample.RawSensorCount}，有效指标 {sample.ValidMetricCount}，灯效设备 {_lighting?.Devices.Count ?? 0}。");
            if (restoreError != null) ReportRestoreError(restoreError);
        }
        catch (OperationCanceledException) when (_closing) { return; }
        catch (Exception ex)
        {
            try { await DisconnectAsync(ConnectionStatus.Failed); }
            catch (Exception cleanup) { Log("会话清理", cleanup.ToString()); }
            Log("连接", ex.ToString());
            ConnectionError.Message = UserFeedback.Connection(ex);
            ConnectionError.IsOpen = true;
            FailSensorLoad();
        }
        finally { _connecting = false; _startupLighting = null; }

        if (_closing) return;
        if (_page == "diagnostics") Render();
        if (_page is "lighting-basic" or "lighting-advanced")
        {
            // Keep the current controls and unsaved edits if the page opened early.
            if (LightingReady && _temperatureEditor != null) RefreshTemperatureSources();
            else Render();
        }
    }

    // Keep provisional readings out of the chart history, connection test and
    // temperature effects. Navigation can still restore the latest preview.
    private void OnStartupReadings(object? sender, MonitoringSnapshot snapshot) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closing || !ReferenceEquals(sender, _monitor) || _sensorLoadState != LoadState.Loading) return;
        _startupReadings = snapshot;
        UpdateReadings();
    });

    private void OnSnapshot(object? sender, MonitoringSnapshot snapshot) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closing || !ReferenceEquals(sender, _monitor)) return;
        var previous = _snapshot;
        // Retain the last display on a missed read, without inventing a chart point or
        // treating a retained temperature as a fresh input to the lighting controller.
        var received = _history.TryAdd(snapshot);
        _snapshot = received || previous == null ? snapshot : previous.AsStale(snapshot.Error);
        if (received)
        {
            _startupReadings = null;
            _sensorLoadState = LoadState.Ready;
            UpdateReadings();
            RefreshTemperatureSources();
        }
        if (previous == null || previous.Error != snapshot.Error)
            Log("采样", $"groups={snapshot.RawGroupCount?.ToString() ?? "unknown"}; raw={snapshot.RawSensorCount?.ToString() ?? "unknown"}; valid={snapshot.ValidMetricCount}; retained={snapshot.IsStale}; error={snapshot.Error ?? "none"}");
        _ = UpdateTemperatureAsync();
    });

    private async Task UpdateTemperatureAsync()
    {
        if (_temperatureBusy || _lighting?.ActiveTemperature is not { } binding || _snapshot == null) return;
        _temperatureBusy = true;
        try
        {
            var sensor = _snapshot.Sensors.FirstOrDefault(s => $"{s.DeviceId}|{s.Metric}" == binding.SensorKey);
            await _lighting.UpdateTemperatureAsync(new TemperatureInput(binding.SensorKey, sensor?.Value ?? 0, sensor?.ObservedAtUtc ?? DateTimeOffset.MinValue, sensor?.Quality == SampleQuality.Valid));
        }
        catch (Exception ex) { Log("温度联动", ex.Message); }
        finally { _temperatureBusy = false; }
    }

    private void UpdateNavigationLayout()
    {
        var minimal = Navigation.DisplayMode == NavigationViewDisplayMode.Minimal;
        var inset = minimal ? 16 : 32;
        Navigation.IsPaneToggleButtonVisible = minimal;
        // Reopen the fixed sidebar even if the user dismissed the overlay while narrow.
        Navigation.IsPaneOpen = !minimal;
        PageTitle.Margin = new Thickness(minimal ? 56 : inset, minimal ? 4 : 18, inset, 16);
        ConnectionBanners.Margin = new Thickness(inset, 0, inset, 12);
        PageBody.Margin = new Thickness(inset, 4, inset, 16);
    }

    private async void OnNavigationChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_closing || PageContent == null || args.SelectedItem is not NavigationViewItem item) return;
        if (item == LightingMenu)
        {
            // NavigationView toggles the parent after raising SelectionChanged.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closing && ReferenceEquals(sender.SelectedItem, LightingMenu))
                    Navigate("lighting-basic");
            });
            return;
        }
        var page = (string)item.Tag;
        if (_page == page) return;
        DismissImport();
        DismissToast();
        await _edits.FlushAsync();
        async Task ShowPageAsync()
        {
            if (_closing || !ReferenceEquals(sender.SelectedItem, item)) return;
            string? editorText = null;
            if (page == "profiles")
            {
                var profile = _profile;
                editorText = await Task.Run(() => ProfileJson.Serialize(profile, forEditor: true));
                if (_closing || !ReferenceEquals(sender.SelectedItem, item)) return;
            }
            if (_page == "monitoring") _monitoringOffset = PageScroll.VerticalOffset;
            _page = page;
            Render(editorText);
            if (page != "monitoring") PageScroll.ChangeView(null, 0, null, true);
        }
        // A click during the initial disk read must not queue behind the entire device session.
        if (!_initialPreferences.IsCompleted)
        {
            try { await _initialPreferences; }
            catch { return; } // LaunchAsync reports the startup error.
            if (_closing || !ReferenceEquals(sender.SelectedItem, item)) return;
        }
        if (_connecting && (!LightingReady || page is "settings" or "diagnostics"))
        {
            await RunWithFeedbackAsync(ShowPageAsync, "无法打开页面，请重试。");
            return;
        }
        await Run(async () =>
        {
            if (page == "profiles" && ReferenceEquals(sender.SelectedItem, item)) await LoadProfileAsync();
            await ShowPageAsync();
        }, allowDuringStartup: true);
    }

    private void Render(string? editorText = null)
    {
        DismissImport();
        ReleaseLightingEditors();
        if (_page != "monitoring" || _monitoringView == null || !PageContent.Children.Contains(_monitoringView))
            PageContent.Children.Clear();
        var lightingPage = _page is "lighting-basic" or "lighting-advanced";
        LightingConflictMessage.Text = _lightingConflict ?? "";
        LightingConflictBar.IsOpen = _lightingConflict != null && (lightingPage || _page == "diagnostics");
        PageTitle.Text = _page switch
        {
            "monitoring" => "硬件监控",
            "lighting-basic" => "基础灯效",
            "lighting-advanced" => "高级灯效",
            "profiles" => "配置文件",
            "diagnostics" => "诊断",
            "settings" => "设置",
            _ => throw new InvalidOperationException(_page)
        };
        if (_page != "monitoring")
            SetPageLoading(lightingPage && _connecting && !LightingReady && _lightingConflict == null
                ? LoadState.Loading : LoadState.Ready, "正在加载灯效");
        if (lightingPage)
        {
            if (!LightingReady) return;
            ShowLightingConflictTip();
        }
        switch (_page)
        {
            case "monitoring": UpdateReadings(); break;
            case "lighting-basic": RenderBasicLighting(); break;
            case "lighting-advanced": RenderAdvancedLighting(); break;
            case "profiles": RenderProfiles(editorText ?? ProfileJson.Serialize(_profile, forEditor: true)); break;
            case "diagnostics": RenderDiagnostics(); break;
            case "settings": RenderSettings(); break;
        }
    }

    private static TextBlock Text(string text, double size = 14, bool muted = false) => new()
    { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Style = muted ? App.SecondaryTextStyle : null };
    private static StackPanel Stack(params UIElement[] items)
    { var stack = new StackPanel { Spacing = 12 }; foreach (var item in items) stack.Children.Add(item); return stack; }
    private Button Action(string text, Func<Task> action, bool accent = false, bool allowDuringStartup = false) =>
        CreateActionButton(text, async () =>
        {
            await _edits.FlushAsync();
            await Run(action, $"无法{text}，请重试。", allowDuringStartup: allowDuringStartup);
        }, accent);

    // Read-only page actions have no dependency on pending edits or hardware workers.
    private Button PageAction(string text, Func<Task> action) =>
        CreateActionButton(text, () => RunWithFeedbackAsync(action, $"无法{text}，请重试。"));

    private Button CreateActionButton(string text, Func<Task> click, bool accent = false)
    {
        var button = new Button { Content = text };
        if (accent) button.Style = (Style)Application.Current.Resources["AppAccentButtonStyle"];
        button.Click += async (_, _) =>
        {
            if (_closing || !button.IsEnabled) return;
            button.IsEnabled = false;
            try { await click(); }
            finally { if (!_closing) button.IsEnabled = true; }
        };
        return button;
    }

    private void Navigate(string tag)
    {
        var item = Navigation.MenuItems.Concat(Navigation.FooterMenuItems).Concat(LightingMenu.MenuItems)
            .OfType<NavigationViewItem>().First(i => (string)i.Tag == tag);
        if (LightingMenu.MenuItems.Contains(item)) LightingMenu.IsExpanded = true;
        Navigation.SelectedItem = item;
    }

    private bool CanShowReadings => AppWindow.IsVisible &&
        AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    private void OnWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_closing || _page != "monitoring") return;
        if (!CanShowReadings)
        {
            _readingsPending = true;
            _monitoringView?.PauseFilter();
        }
        else if (_readingsPending) UpdateReadings();
    }

    private void UpdateReadings()
    {
        // Keep receiving history and temperature updates while hidden. A tray-only
        // startup need not construct the monitoring page until it is first shown.
        if (_page != "monitoring" || _closing) return;
        _readingsPending = !CanShowReadings;
        if (_readingsPending) return;
        if (_monitoringView == null)
        {
            _monitoringView = new MonitoringView(_history);
            PageScroll.AnchorRequested += _monitoringView.OnAnchorRequested;
            _monitoringView.Loaded += (_, _) =>
            {
                if (_page == "monitoring") PageScroll.ChangeView(null, _monitoringOffset, null, true);
            };
        }
        // Parent may still be null before the window's first layout pass.
        if (!PageContent.Children.Contains(_monitoringView)) PageContent.Children.Add(_monitoringView);
        var preview = _startupReadings != null;
        _monitoringView.UpdateReadings(_sensorLoadState == LoadState.Ready ? _snapshot : _startupReadings, preview);
        SetPageLoading(preview ? LoadState.Ready : _sensorLoadState, "正在加载传感器");
    }

    private void SetPageLoading(LoadState state, string label)
    {
        var loading = state == LoadState.Loading;
        PageLoading.IsActive = loading;
        PageLoading.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        PageLoadFailure.Visibility = state == LoadState.Failed ? Visibility.Visible : Visibility.Collapsed;
        if (loading) AutomationProperties.SetName(PageLoading, label);
    }

    private void RenderSettings()
    {
        var version = typeof(App).Assembly.GetName().Version!.ToString(3);
        AddSettingsGroups(
            SettingsGroup("常规", ThemeRow(), AutoStartRow(), MinimizeToTrayRow()),
            SettingsGroup("硬件与灯效", PawnIoRow(), DramLightingRow(), GpuPerformanceModeRow()),
            SettingsGroup("应用信息",
                DirectoryRow("配置目录", _store.DataDirectory),
                new SettingsRow("\uE946", "关于 OiGame", "iGame Center 灯效控制的开源实现。", Text($"版本 {version}", 14, true))));
    }

    private SettingsRow DirectoryRow(string label, string path, string? displayPath = null)
    {
        var openFolder = PageAction("打开文件夹", () => Task.Run(() =>
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }));
        AutomationProperties.SetName(openFolder, $"打开{label}");
        return new SettingsRow("\uE8B7", label, displayPath ?? path, openFolder, selectable: true);
    }

    private SettingsRow AutoStartRow()
    {
        const string label = "开机自启动";
        const string trayLabel = "自启动时最小化到托盘";
        var toggle = new ToggleSwitch { IsEnabled = false, OnContent = "开", OffContent = "关", MinWidth = 0 };
        AutomationProperties.SetName(toggle, label);
        var row = new SettingsRow("\uE7E8", label, null, toggle);
        var tray = new ToggleSwitch { IsOn = _appearance.MinimizeToTrayOnAutoStart, OnContent = "开", OffContent = "关", MinWidth = 0 };
        AutomationProperties.SetName(tray, trayLabel);
        tray.Toggled += (_, _) =>
        {
            _appearance = _appearance with { MinimizeToTrayOnAutoStart = tray.IsOn };
            SaveAppearance(trayLabel);
        };
        row.AddSubItem(trayLabel, tray);
        toggle.Loaded += async (_, _) => await RunWithFeedbackAsync(async () =>
        {
            toggle.IsEnabled = false;
            var state = await _autoStart.ReadAsync();
            if (_closing || !toggle.IsLoaded) return;
            toggle.IsOn = state != AutoStartState.Off;
            row.ShowSubItems(toggle.IsOn);
            toggle.IsEnabled = true;
            if (state == AutoStartState.OtherLocation)
                Show("自动启动指向其他位置的 OiGame", "关闭后重新开启即可改用当前版本。", InfoBarSeverity.Warning);
            else if (state == AutoStartState.Legacy)
                Show("开机自启动任务需要更新", "请关闭再开启「开机自启动」，使托盘设置生效。", InfoBarSeverity.Warning);
        }, "无法读取自动启动状态，请检查 Windows 任务计划程序。");
        toggle.Toggled += async (_, _) =>
        {
            // Loading the task or reverting a failed change also raises Toggled.
            if (_closing || !toggle.IsEnabled) return;
            var enabled = toggle.IsOn;
            toggle.IsEnabled = false;
            if (!enabled) row.ShowSubItems(false);
            await RunWithFeedbackAsync(async () =>
            {
                try { await _autoStart.SetEnabledAsync(enabled); }
                catch
                {
                    if (!_closing && toggle.IsLoaded) toggle.IsOn = !enabled;
                    throw;
                }
            }, "无法更改自动启动，请检查 Windows 任务计划程序和账户权限。");
            if (_closing || !toggle.IsLoaded) return;
            row.ShowSubItems(toggle.IsOn);
            toggle.IsEnabled = true;
        };
        return row;
    }

    private StackPanel AddSettingsGroups(params FrameworkElement[] groups)
    {
        var panel = new StackPanel { Style = (Style)Application.Current.Resources["SettingsPageStyle"] };
        foreach (var group in groups) panel.Children.Add(group);
        PageContent.Children.Add(panel);
        return panel;
    }

    private static StackPanel SettingsGroup(string title, params FrameworkElement[] rows)
    {
        var group = new StackPanel { Style = (Style)Application.Current.Resources["SettingsGroupStyle"] };
        group.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.Resources["SettingsHeadingStyle"] });
        foreach (var row in rows) group.Children.Add(row);
        return group;
    }

    private void RenderDiagnostics()
    {
        var state = (_monitor?.State ?? MonitoringState.Stopped) switch
        {
            MonitoringState.Stopped => "已停止",
            MonitoringState.Starting => "正在启动",
            MonitoringState.Running => "正在运行",
            MonitoringState.Stopping => "正在停止",
            MonitoringState.Suspended => "已暂停",
            MonitoringState.Faulted => "遇到错误",
            _ => "已停止"
        };
        AddSettingsGroups(
            SettingsGroup("连接与能力",
                new SettingsRow("\uE9D9", "硬件监控", "LibreHardwareMonitor", Text(state, 14, true)),
                new SettingsRow("\uEA80", "灯效设备数量", null, Text(_lighting?.Devices.Count.ToString() ?? "—", 14, true))),
            SettingsGroup("文件位置",
                DirectoryRow("应用目录", AppContext.BaseDirectory),
                DirectoryRow("日志目录", DiagnosticsLog.DirectoryPath)));
    }

    private async Task LoadProfileAsync()
    {
        // A failed write leaves the latest scene in memory. Never reload older data over it.
        if (_profileDirty) { await AutoSaveProfileAsync(_profile); return; }
        var loaded = await Task.Run(() => _store.LoadAsync());
        LogProfile(loaded.Diagnostics);
        if (loaded is ProfileLoadResult.Available available) _profile = available.Value;
        _profileWarning = loaded switch
        {
            ProfileLoadResult.RecoveredBackup => "已载入备份。若原配置已损坏，请先备份并移走原文件。",
            ProfileLoadResult.UnsupportedVersion => "当前版本无法读取原配置，已暂停自动保存。请升级 OiGame。",
            ProfileLoadResult.Invalid => "原配置损坏，已暂停自动保存。请先备份并移走损坏的文件。",
            ProfileLoadResult.Unavailable => UserFeedback.Profile(loaded.Diagnostics),
            ProfileLoadResult.CreatedDefaults or ProfileLoadResult.Loaded or ProfileLoadResult.Migrated => null
        };
    }

    private async Task<bool> AutoSaveProfileAsync(AppProfile profile)
    {
        _profile = profile;
        _profileDirty = true;
        return FinishSave(await Task.Run(() => _store.AutoSaveAsync(profile)));
    }

    private bool FinishSave(ProfileSaveResult result)
    {
        LogProfile(result.Diagnostics);
        _profileWarning = result switch
        {
            ProfileSaveResult.Saved => null,
            ProfileSaveResult.Failed failure => UserFeedback.Profile(failure.Diagnostics)
        };
        _profileDirty = !result.Success;
        return result.Success;
    }

    private static CodeEditorControl JsonEditor(string label, string json, bool readOnly = false)
    {
        var control = new CodeEditorControl
        {
            HighlightingLanguage = "json",
            Height = readOnly ? 360 : 420,
            Style = (Style)Application.Current.Resources["JsonEditorStyle"]
        };
        AutomationProperties.SetName(control, label);
        var document = control.Editor;
        document.TabWidth = document.Indent = 2;
        document.UseTabs = false;
        document.ScrollWidth = 1;
        document.ScrollWidthTracking = true;
        document.EndAtLastLine = true;
        document.SetText(json);
        document.EmptyUndoBuffer();
        document.SetSavePoint();
        document.ReadOnly = readOnly;
        return control;
    }

    private void DismissImport()
    {
        _importRead?.Cancel();
        _importPreview?.Hide();
    }

    private void RenderProfiles(string savedText)
    {
        const string editorLabel = "配置内容";
        var editor = JsonEditor(editorLabel, savedText);
        var document = editor.Editor;
        var importRoot = new TextBox { PlaceholderText = @"iGame Center 安装目录下的 CCData\Configs" };
        AutomationProperties.SetName(importRoot, "iGame Center 配置路径");
        const string help = "启动时自动载入。修改通过校验后自动保存，点击「应用到勾选设备」可立即切换灯效。";
        var status = Text(_profileWarning ?? help, 12, true);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var revision = 0;

        // Scintilla measures UTF-8 bytes and GetText needs room for the terminator.
        string ReadText() => document.GetText(document.Length + 1);

        async Task SaveEdit()
        {
            var savingRevision = revision;
            var text = ReadText();
            if (text == savedText && !_profileDirty) { status.Text = _profileWarning ?? help; return; }
            // Only immutable text crosses the thread boundary. EditQueue and Run
            // keep saves ordered even when navigation drains the debounce timer.
            var (profile, result) = await Task.Run(() => _store.AutoSaveEditorAsync(text));
            if (profile == null)
            {
                if (savingRevision == revision) status.Text = "未保存。" + UserFeedback.Profile(result.Diagnostics);
                return;
            }
            _startupLighting?.CancelTemperature();
            _profile = profile;
            var saved = FinishSave(result);
            if (saved) savedText = text;
            if (savingRevision != revision) return;
            if (saved) document.SetSavePoint();
            status.Text = saved ? "已自动保存。下次启动时将载入这份配置。" : "未保存。" + _profileWarning;
        }

        void OnModified(Editor sender, ModifiedEventArgs args)
        {
            const ModificationFlags edits = ModificationFlags.InsertText | ModificationFlags.DeleteText;
            if (((ModificationFlags)args.ModificationType & edits) == 0) return;
            revision++;
            status.Text = "等待自动保存…";
            _edits.Schedule(() => Run(SaveEdit, "无法自动保存配置。", allowClosing: true, allowDuringStartup: true));
        }

        editor.Loaded += (_, _) => document.Modified += OnModified;
        editor.Unloaded += (_, _) => document.Modified -= OnModified;

        async Task Apply()
        {
            if (_profileDirty) await SaveEdit();
            if (_profileDirty || ReadText() != savedText)
                throw new ActionRequiredException(status.Text);
            await ApplyProfileAsync();
        }

        async Task Import()
        {
            if (_importPreview != null || _pawnIoDialog != null) return;
            if (string.IsNullOrWhiteSpace(importRoot.Text)) throw new ActionRequiredException("请选择 iGame Center 安装目录下的 CCData\\Configs 文件夹。");
            var directory = importRoot.Text;
            var originalRevision = revision;
            using var read = new CancellationTokenSource();
            _importRead = read;
            bool Current() => !read.IsCancellationRequested && !_closing && _page == "profiles" &&
                editor.IsLoaded && AppWindow.IsVisible && revision == originalRevision && importRoot.Text == directory;
            string json;
            try
            {
                var result = await Task.Run(() => new LegacyProfileImporter().ImportAsync(directory, cancellationToken: read.Token), read.Token);
                if (!Current()) return;
                LogProfile(result.Diagnostics);
                if (result.Profile == null) throw new ActionRequiredException(UserFeedback.Profile(result.Diagnostics));
                json = await Task.Run(() => ProfileJson.Serialize(result.Profile, forEditor: true), read.Token);
            }
            catch (OperationCanceledException) when (read.IsCancellationRequested) { return; }
            finally { if (ReferenceEquals(_importRead, read)) _importRead = null; }
            if (!Current() || _pawnIoDialog != null || _importPreview != null) return;
            var preview = JsonEditor("导入预览", json, readOnly: true);
            _importPreview = new ContentDialog
            {
                XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme, Title = "预览导入的配置",
                Content = Stack(Text("使用后将替换并自动保存当前配置。请在灯效页重新绑定设备。"), preview),
                PrimaryButtonText = "使用此配置", CloseButtonText = "取消"
            };
            try
            {
                if (await _importPreview.ShowAsync() == ContentDialogResult.Primary && Current())
                {
                    // This is an ordinary undoable edit. OnModified queues validation and saving.
                    document.BeginUndoAction();
                    try { document.SetText(json); }
                    finally { document.EndUndoAction(); }
                }
            }
            finally
            {
                _importPreview = null;
                if (_pawnIoPromptPending && !_closing && AppWindow.IsVisible) _ = CheckPawnIoOnShowAsync();
            }
        }

        var editorRow = new SettingsRow("\uE943", editorLabel, null, Action("应用到勾选设备", Apply, true, allowDuringStartup: true), body: editor);
        editorRow.AddDetail(status);
        var importRow = new SettingsRow("\uE8B7", null, null, PageAction("导入并预览", Import));
        importRow.AddDetail(importRoot);
        AddSettingsGroups(
            SettingsGroup("当前配置",
                DirectoryRow("文件位置", _store.DataDirectory, _store.ProfilePath),
                editorRow),
            SettingsGroup("从 iGame Center 导入灯效配置", importRow));
    }

    private static void LogProfile(IEnumerable<ConfigurationDiagnostic> diagnostics)
    {
        foreach (var d in diagnostics) Log("配置", $"{d.Code} {d.Path}: {d.Message}");
    }

    private static void CheckProfile(IReadOnlyList<ConfigurationDiagnostic> diagnostics)
    {
        LogProfile(diagnostics);
        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            throw new ActionRequiredException(UserFeedback.Profile(diagnostics));
    }
}
