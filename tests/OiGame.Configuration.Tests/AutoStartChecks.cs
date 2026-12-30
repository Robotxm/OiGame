using System.Xml.Linq;
using OiGame.App;

internal static class AutoStartChecks
{
    public static async Task CheckAccessAsync(Action<bool, string> check)
    {
        var timeout = TimeSpan.FromSeconds(5);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = AutoStartState.Legacy;
        var access = new AutoStartAccess(() => state,
            enabled => state = enabled ? AutoStartState.On : AutoStartState.Off,
            () =>
            {
                started.SetResult();
                release.Task.WaitAsync(timeout).GetAwaiter().GetResult();
                state = AutoStartState.On;
            });

        var upgrade = access.UpgradeLegacyTaskAsync();
        await started.Task.WaitAsync(timeout);
        var before = access.ReadAsync();
        var disable = access.SetEnabledAsync(false);
        var after = access.ReadAsync();
        var drain = access.DrainAsync();
        try
        {
            check(!upgrade.IsCompleted && !before.IsCompleted && !disable.IsCompleted && !after.IsCompleted && !drain.IsCompleted,
                "a pending startup task migration allows reads, writes and shutdown to queue without blocking the caller");
        }
        finally { release.TrySetResult(); }
        await drain.WaitAsync(timeout);
        check(upgrade.IsCompletedSuccessfully && disable.IsCompletedSuccessfully && before.IsCompletedSuccessfully &&
            after.IsCompletedSuccessfully && await before == AutoStartState.On && await after == AutoStartState.Off,
            "shutdown drains startup task changes in order, including a settings page reopened during a write");

        var error = new IOException("Simulated scheduler failure");
        var failing = new AutoStartAccess(() => AutoStartState.Off, _ => throw error, () => { });
        var write = failing.SetEnabledAsync(true);
        await failing.DrainAsync().WaitAsync(timeout);
        try { await write; throw new Exception("Ignored startup task write failure"); }
        catch (IOException ex) when (ex == error) { }
        check(await failing.ReadAsync().WaitAsync(timeout) == AutoStartState.Off,
            "startup task errors reach the caller and leave shutdown and subsequent reads usable");
    }

    public static void Run(Action<bool, string> check)
    {
        var path = Path.GetFullPath(Path.Combine("OiGame 预览 & 测试", "OiGame.exe"));
        var task = new AutoStartTask("S-1-5-21-1-2-3-1001", @"PC\Player", path);
        var xml = XElement.Parse(task.Definition().ToString());
        var ns = xml.Name.Namespace;
        XElement Field(string name) => xml.Descendants(ns + name).Single();

        check(task.Inspect(null) == AutoStartState.Off, "missing startup task defaults to off");
        check(task.Inspect(xml) == AutoStartState.On && Field("Command").Value == path &&
            Field("WorkingDirectory").Value == Path.GetDirectoryName(path) && Field("Arguments").Value == "--autostart",
            "the logon task marks the launch separately from its executable path");
        var legacy = new XElement(xml);
        legacy.Descendants(ns + "Arguments").Remove();
        check(task.Inspect(legacy) == AutoStartState.Legacy, "recognize older OiGame tasks without arguments");
        legacy.Descendants(ns + "Description").Single().Value = "Existing task";
        var upgraded = task.WithLaunchArgument(legacy);
        check(task.Inspect(upgraded) == AutoStartState.On, "upgrading an existing task identifies logon launches");
        upgraded.Descendants(ns + "Arguments").Remove();
        check(XNode.DeepEquals(upgraded, legacy), "upgrading keeps the existing task settings");
        check(Field("LogonTrigger").Element(ns + "UserId")?.Value == task.Sid &&
            Field("Principal").Element(ns + "UserId")?.Value == task.Sid &&
            Field("LogonType").Value == "InteractiveToken" && Field("RunLevel").Value == "HighestAvailable" &&
            Field("AllowStartOnDemand").Value == "false", "startup is limited to this user's interactive logon");
        check(Field("DisallowStartIfOnBatteries").Value == "false" && Field("StopIfGoingOnBatteries").Value == "false" &&
            Field("ExecutionTimeLimit").Value == "PT0S", "startup monitoring survives battery use and long sessions");
        var moved = task with { Executable = Path.Combine("new", "OiGame.exe") };
        check(moved.Name == task.Name && moved.Inspect(xml) == AutoStartState.OtherLocation,
            "versions share one task and detect an older target");
        check(moved.Inspect(legacy) == AutoStartState.OtherLocation, "do not migrate another installation's logon task");
        Field("LogonTrigger").SetElementValue(ns + "UserId", task.Account);
        check(task.Inspect(xml) == AutoStartState.On, "account name and SID identify the same logon");
        foreach (var element in new[] { "Settings", "LogonTrigger" })
        {
            Field(element).SetElementValue(ns + "Enabled", false);
            check(task.Inspect(xml) == AutoStartState.Off, $"disabled {element} is reflected in settings");
            legacy.Descendants(ns + element).Single().SetElementValue(ns + "Enabled", false);
            check(task.Inspect(legacy) == AutoStartState.Off, $"disabled legacy {element} stays disabled");
            legacy.Descendants(ns + element).Single().SetElementValue(ns + "Enabled", true);
            Field(element).SetElementValue(ns + "Enabled", true);
        }
        foreach (var (element, value) in new[] { ("Source", "Other"), ("Command", "Other.exe"), ("UserId", "Other"),
            ("Arguments", "--autostart --other") })
        {
            var other = new XElement(xml);
            other.Descendants(ns + element).First().Value = value;
            bool rejected = false;
            try { task.Inspect(other); }
            catch (InvalidDataException) { rejected = true; }
            check(rejected, $"unexpected {element} prevents task replacement or deletion");
        }
    }
}
