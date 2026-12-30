using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml.Linq;

namespace OiGame.App;

internal static class AutoStart
{
    private enum Operation { Read, Enable, Disable, UpgradeLegacy }

    public static AutoStartState Read() => Access(Operation.Read);
    public static void SetEnabled(bool enabled) => Access(enabled ? Operation.Enable : Operation.Disable);
    public static void UpgradeLegacyTask() => Access(Operation.UpgradeLegacy);

    private static AutoStartState Access(Operation operation)
    {
        using var identity = WindowsIdentity.GetCurrent();
        // UAC can launch the app with credentials other than the desktop user's.
        const int wtsUserName = 5, wtsDomainName = 7;
        var session = new NTAccount(SessionInfo(wtsDomainName), SessionInfo(wtsUserName));
        if (identity.User == null || !identity.User.Equals(session.Translate(typeof(SecurityIdentifier))))
            throw new ActionRequiredException("请用当前登录的 Windows 管理员账户打开 OiGame，再设置自动启动。");

        var path = Environment.ProcessPath;
        if (path == null || !Path.IsPathFullyQualified(path) ||
            !Path.GetFileName(path).Equals("OiGame.exe", StringComparison.OrdinalIgnoreCase))
            throw new ActionRequiredException("请从 OiGame.exe 启动应用，再设置自动启动。");

        var task = new AutoStartTask(identity.User.Value, identity.Name, path);
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        service.Connect();
        dynamic folder = service.GetFolder(@"\");
        XElement? existing;
        try { existing = XElement.Parse((string)folder.GetTask(task.Name).Xml); }
        catch (FileNotFoundException) { existing = null; }
        var state = task.Inspect(existing);
        if (operation == Operation.Read) return state;
        if (operation == Operation.Disable)
        {
            if (existing != null) folder.DeleteTask(task.Name, 0);
            return AutoStartState.Off;
        }

        // Only upgrade an enabled, previously opted-in task for this exact executable.
        if (operation == Operation.UpgradeLegacy && state != AutoStartState.Legacy) return state;

        // Task Scheduler expands environment variables in both execution paths.
        if (path.Contains('%') || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ActionRequiredException("请将 OiGame 放在路径不含 % 的本地目录，再开启自动启动。");

        var definition = operation == Operation.UpgradeLegacy ? task.WithLaunchArgument(existing!) : task.Definition();
        const int create = 2, update = 4, interactiveToken = 3;
        var registered = folder.RegisterTask(task.Name, definition.ToString(), existing == null ? create : update,
            task.Sid, null, interactiveToken, null);
        if (task.Inspect(XElement.Parse((string)registered.Xml)) != AutoStartState.On)
            throw new InvalidDataException("Windows did not enable the requested OiGame logon task.");
        return AutoStartState.On;
    }

    private static string SessionInfo(int field)
    {
        const uint currentSession = uint.MaxValue;
        if (!WTSQuerySessionInformationW(0, currentSession, field, out var buffer, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try { return Marshal.PtrToStringUni(buffer) ?? ""; }
        finally { WTSFreeMemory(buffer); }
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(nint server, uint sessionId, int field, out nint buffer, out uint bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint buffer);
}
