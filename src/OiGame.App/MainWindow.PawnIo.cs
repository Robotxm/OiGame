using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OiGame.Monitoring;
using OiGame.Sdk;

namespace OiGame.App;

public sealed partial class MainWindow
{
    private ContentDialog? _pawnIoDialog;
    private bool? _pawnIoInstalled;
    private bool _pawnIoPromptPending;

    private static bool ReadPawnIoStatus()
    {
        try { return PawnIoDriver.IsInstalled(); }
        catch (Exception ex)
        {
            Log("PawnIO", ex.Message);
            return false;
        }
    }

    private SettingsRow PawnIoRow() =>
        new("\uE9D9", "PawnIO 驱动", "硬件监控需要 PawnIO 驱动才能读取完整数据。",
            ReadPawnIoStatus() ? Text("已安装", 14, true) : Action("安装", InstallPawnIoAsync));

    private void OnPawnIoActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
            _ = CheckPawnIoOnShowAsync();
    }

    // The user may have installed the driver independently after a browser download.
    private Task CheckPawnIoOnShowAsync()
    {
        if (_closing || _pawnIoInstalled == null || _pawnIoDialog != null) return Task.CompletedTask;
        return Run(async () =>
        {
            var installed = ReadPawnIoStatus();
            if (_pawnIoInstalled != installed) await RefreshPawnIoAsync(installed);
            await PromptForPawnIoAsync();
        });
    }

    private async Task PromptForPawnIoAsync()
    {
        // An automatic launch in the tray must not steal focus or block monitoring.
        if (!_pawnIoPromptPending || !AppWindow.IsVisible || _closing || _importPreview != null) return;
        if (Root.XamlRoot == null)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Loaded(object sender, RoutedEventArgs args) => ready.TrySetResult();
            Root.Loaded += Loaded;
            try { await ready.Task.WaitAsync(_shutdown.Token); }
            finally { Root.Loaded -= Loaded; }
            if (!AppWindow.IsVisible || _closing || _importPreview != null) return;
        }
        _pawnIoPromptPending = false;
        var explanation = Stack(
            Text("OiGame 需要 PawnIO 驱动来读取 CPU 温度、功耗、主板风扇转速和内存温度等信息。"),
            Text("跳过安装仍可使用基础硬件监控和灯效功能。"));
        explanation.MaxWidth = 336;
        _pawnIoDialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
            Title = "安装硬件监控驱动？",
            Content = explanation,
            PrimaryButtonText = "安装 PawnIO",
            CloseButtonText = "暂时跳过",
            DefaultButton = ContentDialogButton.Primary
        };
        try
        {
            var choice = await _pawnIoDialog.ShowAsync();
            if (_closing) return;
            if (choice == ContentDialogResult.Primary) await InstallPawnIoAsync();
            else Show("", "可以在设置页面安装 PawnIO 驱动", blueInfo: true);
        }
        catch (Exception ex)
        {
            Log("PawnIO", ex.ToString());
            Show("", "可以在设置页面安装 PawnIO 驱动", blueInfo: true);
        }
        finally { _pawnIoDialog = null; }
    }

    private async Task InstallPawnIoAsync()
    {
        try
        {
            var result = await Task.Run(PawnIoDriver.InstallAsync);
            if (_closing) return;
            switch (result)
            {
                case InstallationResult.DownloadRequired:
                    if (await Windows.System.Launcher.LaunchUriAsync(new Uri(SdkCatalog.InstallerUrl)))
                        Show("", "已打开 PawnIO 官方下载链接，请运行下载的安装程序。", blueInfo: true);
                    else
                        Show("无法打开下载链接", SdkCatalog.InstallerUrl, InfoBarSeverity.Error);
                    return;
                case InstallationResult.RestartRequired:
                    _pawnIoInstalled = ReadPawnIoStatus();
                    if (_page == "settings") Render();
                    Show("", "请重启 Windows 以完成 PawnIO 安装。", blueInfo: true);
                    return;
                case InstallationResult.NotInstalled:
                    Show("", "可以在设置页面安装 PawnIO 驱动", blueInfo: true);
                    return;
                case InstallationResult.Installed:
                    if (await RefreshPawnIoAsync(true))
                        Show("", "PawnIO 驱动已安装", InfoBarSeverity.Success);
                    return;
            }
        }
        catch (Exception ex)
        {
            Log("PawnIO", ex.ToString());
            Show("未能安装 PawnIO", ex is InvalidDataException
                ? "安装程序签名无效，请重新下载完整发布包。" : "请在设置页重试。", InfoBarSeverity.Error);
        }
    }

    private async Task<bool> RefreshPawnIoAsync(bool installed)
    {
        _pawnIoInstalled = installed;
        if (installed) _pawnIoPromptPending = false;
        if (_page == "settings") Render();
        if (_monitor is not { State: MonitoringState.Running } monitor) return true;
        try
        {
            await monitor.StopAsync();
            BeginSensorLoad();
            if (_closing) return false;
            await monitor.StartAsync();
            await monitor.WaitForValidSnapshotAsync(TimeSpan.FromSeconds(20), _shutdown.Token);
            if (!_closing && _page is "lighting-basic" or "lighting-advanced") Render();
            return true;
        }
        catch (Exception ex)
        {
            if (_sensorLoadState == LoadState.Loading) FailSensorLoad();
            Log("PawnIO", ex.ToString());
            Show("硬件监控未能刷新", "请重新启动 OiGame。", InfoBarSeverity.Warning);
            return false;
        }
    }
}
