using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace OiGame.Sdk;

public enum InstallationResult { Installed, RestartRequired, NotInstalled, DownloadRequired }

public static class PawnIoDriver
{
    // Match LibreHardwareMonitor 0.9.6 PawnIo.IsInstalled, but read again after
    // setup or window activation. An orphaned driver service can outlive uninstall.
    public static bool IsInstalled() => OperatingSystem.IsWindows() && HasRegisteredVersion(ReadDisplayVersion);

    [SupportedOSPlatform("windows")]
    internal static bool HasRegisteredVersion(Func<RegistryView, object?> readVersion) =>
        Version.TryParse(readVersion(RegistryView.Default) as string, out _) ||
        Version.TryParse(readVersion(RegistryView.Registry64) as string, out _);

    [SupportedOSPlatform("windows")]
    private static object? ReadDisplayVersion(RegistryView view)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using var uninstall = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
        return uninstall?.GetValue("DisplayVersion");
    }

    public static async Task<InstallationResult> InstallAsync()
    {
        if (IsInstalled()) return InstallationResult.Installed;
        return await InstallFromAsync(AppContext.BaseDirectory).ConfigureAwait(false);
    }

    internal static async Task<InstallationResult> InstallFromAsync(string directory)
    {
        FileStream installer;
        try { installer = SdkCatalog.OpenPawnIoInstaller(directory); }
        catch (FileNotFoundException) { return InstallationResult.DownloadRequired; }
        using var file = installer;
        using var process = Process.Start(new ProcessStartInfo(file.Name, "-install")
        {
            UseShellExecute = false,
            WorkingDirectory = directory
        }) ?? throw new InvalidOperationException("无法启动 PawnIO 安装程序。");
        await process.WaitForExitAsync().ConfigureAwait(false);
        return CheckResult(process.ExitCode, IsInstalled());
    }

    internal static InstallationResult CheckResult(int exitCode, bool installed) => exitCode switch
    {
        3010 or 1641 => InstallationResult.RestartRequired,
        0 when installed => InstallationResult.Installed,
        0 or 1223 or 1602 => InstallationResult.NotInstalled,
        _ => throw new InvalidOperationException($"PawnIO 安装程序返回 {exitCode}。")
    };
}
