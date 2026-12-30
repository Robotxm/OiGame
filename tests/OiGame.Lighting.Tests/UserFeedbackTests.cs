using OiGame.App;
using OiGame.Configuration;
using OiGame.Lighting;

internal static class UserFeedbackTests
{
    public static async Task Run(Action<bool, string> check)
    {
        const string raw = @"C:\private\broken.dll SHA-256: ABCD at Example.Run()";
        check(UserFeedback.Failure(new Exception(raw), "重试") == "重试", "Unknown exceptions never reach the window");
        check(UserFeedback.Failure(new ActionRequiredException("请先选择设备。", raw), "") == "请先选择设备。",
            "Only the authored instruction is shown");
        check(!UserFeedback.Connection(new IOException(raw)).Contains(raw), "Connection errors hide I/O details");
        foreach (var error in new Exception[] { new FileNotFoundException(raw), new InvalidDataException(raw), new BadImageFormatException(raw) })
        {
            var hint = UserFeedback.Connection(error);
            check(hint.Contains("发布包") && hint.Contains("监控组件") && !hint.Contains(raw),
                $"Repair the published files for {error.GetType().Name}");
        }
        check(UserFeedback.Connection(new TimeoutException(raw)).Contains("硬件数据"),
            "Sensor timeout does not display parser or SDK text");
        check(UserFeedback.Connection(new LightingBusyException("iGameCenter.Service")) ==
              "请退出 iGameCenter.Service 以避免冲突。", "Conflicting program is named");
        check(UserFeedback.Failure(new LightingBusyException("iGameCenter"), "") ==
              "请退出 iGameCenter 以避免冲突。", "Conflicting application is named");
        check(UserFeedback.Lighting(new LightingApplyResult.Failed(raw)).Contains("部分设备"),
            "A failed submission still warns about partial changes");
        check(!UserFeedback.Lighting(new LightingApplyResult.Rejected(raw)).Contains(raw),
            "Unknown lighting rejection stays in diagnostics");
        check(UserFeedback.Lighting(new LightingApplyResult.Rejected(raw, LightingIssue.Chroma)).Contains("Chroma"), "Chroma rejection has a specific action");
        var diagnostics = ProfileValidator.ValidateJson("{\n  invalid\n}");
        check(UserFeedback.Profile(diagnostics).Contains("第 2 行"), "Invalid JSON is located without parser output");
        check(UserFeedback.Profile([new("UnknownProperty", "$.lighting.speedTypo", raw)]).Contains("speedTypo") &&
              !UserFeedback.Profile([new("UnknownProperty", "$.lighting." + raw, raw)]).Contains(raw),
            "Editor identifies the field without copying arbitrary text");
        check(UserFeedback.Profile([new("LegacyScope", "$", raw, DiagnosticSeverity.Warning),
              new("NoLegacyFiles", raw, raw)]).Contains("CCData\\Configs"), "Skip non-blocking warnings on legacy import");
        check(UserFeedback.Profile([new("TemperatureRange", "$", raw), new("DuplicateChannel", "$", raw)]) ==
              "最低温度必须低于最高温度。", "Only the first blocking problem is shown");
        check(!UserFeedback.Profile([new("SaveFailed", raw, raw)]).Contains(raw), "File save errors keep paths private");
        await using var lighting = new LightingCoordinator(new SimulatedLightingBackend());
        await lighting.InitializeAsync();
        var request = new LightingRequest { DeviceKeys = [] };
        var none = await lighting.ApplyAsync(request);
        check(!none.WasSubmitted && none is LightingApplyResult.Rejected { Issue: LightingIssue.ChooseDevice }, "No selection has a structured rejection");
        var missing = await lighting.ApplyAsync(request with { DeviceKeys = [new(DeviceFamily.DRAM, raw)] });
        check(!missing.WasSubmitted && missing.Diagnostic.Contains(raw) && !UserFeedback.Lighting(missing).Contains(raw) &&
              UserFeedback.Lighting(missing).Contains("重新查找设备"), "Missing device key is logged but never displayed");
    }
}
