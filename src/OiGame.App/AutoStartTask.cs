using System.Xml.Linq;

namespace OiGame.App;

internal enum AutoStartState { Off, On, Legacy, OtherLocation }

// Keep one visible logon task per account, even when upgrading to a new directory.
internal sealed record AutoStartTask(string Sid, string Account, string Executable)
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private const string Source = "OiGame.AutoStart";
    public const string LaunchArgument = "--autostart";
    public string Name => $"OiGame AutoStart - {Sid}";

    public XElement Definition() =>
        new(Ns + "Task", new XAttribute("version", "1.2"),
            new XElement(Ns + "RegistrationInfo",
                new XElement(Ns + "Description", "登录 Windows 时启动 OiGame。"),
                new XElement(Ns + "Source", Source)),
            new XElement(Ns + "Triggers", new XElement(Ns + "LogonTrigger", new XElement(Ns + "UserId", Sid))),
            new XElement(Ns + "Principals", new XElement(Ns + "Principal",
                new XElement(Ns + "UserId", Sid),
                new XElement(Ns + "LogonType", "InteractiveToken"),
                new XElement(Ns + "RunLevel", "HighestAvailable"))),
            new XElement(Ns + "Settings",
                new XElement(Ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(Ns + "DisallowStartIfOnBatteries", false),
                new XElement(Ns + "StopIfGoingOnBatteries", false),
                new XElement(Ns + "AllowStartOnDemand", false),
                new XElement(Ns + "ExecutionTimeLimit", "PT0S")),
            new XElement(Ns + "Actions", new XElement(Ns + "Exec",
                new XElement(Ns + "Command", Executable),
                new XElement(Ns + "Arguments", LaunchArgument),
                new XElement(Ns + "WorkingDirectory", Path.GetDirectoryName(Executable)))));

    public XElement WithLaunchArgument(XElement legacy)
    {
        var updated = new XElement(legacy);
        var action = updated.Element(Ns + "Actions")!.Element(Ns + "Exec")!;
        action.Element(Ns + "Arguments")?.Remove();
        action.Element(Ns + "Command")!.AddAfterSelf(new XElement(Ns + "Arguments", LaunchArgument));
        return updated;
    }

    public AutoStartState Inspect(XElement? task)
    {
        if (task == null) return AutoStartState.Off;
        var principal = task.Element(Ns + "Principals")?.Elements().SingleOrDefault();
        var trigger = task.Element(Ns + "Triggers")?.Elements().SingleOrDefault();
        var action = task.Element(Ns + "Actions")?.Elements().SingleOrDefault();
        var command = action?.Element(Ns + "Command")?.Value;
        var arguments = action?.Elements(Ns + "Arguments").SingleOrDefault()?.Value;
        // Refuse to replace or delete an unrelated task with the same name.
        if (task.Element(Ns + "RegistrationInfo")?.Element(Ns + "Source")?.Value != Source ||
            principal?.Name != Ns + "Principal" || !IsCurrentUser(principal) ||
            trigger?.Name != Ns + "LogonTrigger" || !IsCurrentUser(trigger) ||
            action?.Name != Ns + "Exec" || arguments is not (null or "" or LaunchArgument) ||
            !string.Equals(Path.GetFileName(command), "OiGame.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unexpected task definition for {Name}.");

        if ((bool?)task.Element(Ns + "Settings")?.Element(Ns + "Enabled") == false ||
            (bool?)trigger.Element(Ns + "Enabled") == false ||
            principal.Element(Ns + "LogonType")?.Value != "InteractiveToken" ||
            principal.Element(Ns + "RunLevel")?.Value != "HighestAvailable")
            return AutoStartState.Off;
        if (!string.Equals(command, Executable, StringComparison.OrdinalIgnoreCase)) return AutoStartState.OtherLocation;
        return arguments == LaunchArgument ? AutoStartState.On : AutoStartState.Legacy;
    }

    private bool IsCurrentUser(XElement element)
    {
        var id = element.Element(Ns + "UserId")?.Value;
        return id == Sid || string.Equals(id, Account, StringComparison.OrdinalIgnoreCase);
    }
}
