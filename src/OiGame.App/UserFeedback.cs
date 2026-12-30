using OiGame.Configuration;
using OiGame.Lighting;

namespace OiGame.App;

// Only instructions authored by the app may cross the UI boundary.
internal sealed class ActionRequiredException(string hint, string? detail = null) : Exception(detail ?? hint)
{
    public string Hint { get; } = hint;
}

internal static class UserFeedback
{
    public static string Failure(Exception error, string fallback) => error switch
    {
        ActionRequiredException action => action.Hint,
        LightingInputException input => Lighting(input.Issue),
        LightingBusyException { Owner: "iGameCenter" } => "请退出 iGameCenter 以避免冲突。",
        LightingBusyException { Owner: "iGameCenter.Service" } => "请退出 iGameCenter.Service 以避免冲突。",
        LightingBusyException => "OiGame 已经在运行，请关闭另一个窗口后重试。",
        _ => fallback
    };

    public static string Connection(Exception error) => Failure(error, error switch
    {
        TimeoutException => "没有读到硬件数据，请稍后重新连接。",
        FileNotFoundException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or InvalidDataException
            => "请重新解压完整的 OiGame 发布包，确保监控组件完整。",
        _ => "请检查诊断日志后重新连接。"
    });

    public static string Lighting(LightingIssue issue) => issue switch
    {
        LightingIssue.ChooseDevice => "请先勾选要控制的设备。",
        LightingIssue.DeviceUnavailable => "找不到已选设备，请点击「重新查找设备」后重新选择。",
        LightingIssue.InUse => "设备正由其他程序控制，请先关闭其他灯效软件。",
        LightingIssue.Chroma => "无法接收 Razer Chroma 广播。请确认已安装并启动雷蛇 Chroma，开启设备联动后重新应用。",
        LightingIssue.UnsupportedEffect => "当前设备不支持这个灯效，请换一个。",
        LightingIssue.LedCount => "请检查已启用通道的灯珠数。",
        LightingIssue.Layout => "请先在「高级灯效」中启用通道并设置灯珠位置。",
        LightingIssue.TemperatureSource => "读不到温度，请重新选择温度来源。",
        LightingIssue.TemperatureRange => "最低温度必须低于最高温度。",
        LightingIssue.EffectSettings => "请检查速度、灵敏度、帧率和方向。",
        _ => "请重新选择设备后再试。"
    };

    public static string Lighting(LightingApplyResult result) => result switch
    {
        LightingApplyResult.Failed => "部分设备可能已生效，请检查灯光后再试。",
        LightingApplyResult.Rejected rejected => Lighting(rejected.Issue),
        LightingApplyResult.Simulated or LightingApplyResult.SubmittedUnverified or LightingApplyResult.VerifiedByReadback => ""
    };

    public static string Profile(IReadOnlyList<ConfigurationDiagnostic> diagnostics)
    {
        var error = diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
        if (error == null) return "无法读取配置，请重新选择文件。";
        return error.Code switch
        {
            "InvalidJson" when error.LineNumber is long line => $"请检查第 {line} 行附近的格式。",
            "TemperatureRange" => Lighting(LightingIssue.TemperatureRange),
            "MissingDirectory" or "NoLegacyFiles" => "请选择 iGame Center 安装目录下的 CCData\\Configs 文件夹。",
            "ImportFailed" => "无法读取旧配置，请检查配置文件是否完整。",
            "TooLarge" => "配置文件不能超过 4 MB。",
            "Constant" or "UnsupportedVersion" => "当前版本无法使用这份配置，请升级 OiGame 或换一份配置。",
            "SaveFailed" => "无法保存配置，请检查配置目录的写入权限和剩余空间。",
            "InvalidOriginal" => "原配置损坏。请先备份并移走损坏的文件，再重试。",
            "ReadFailed" => "无法打开配置文件，请检查读取权限。",
            "DuplicateIdentity" => "同一设备只能添加一次。",
            "DuplicateChannel" => "同一通道只能添加一次。",
            "RgbPermutation" => "颜色顺序中 R、G、B 各需出现一次。",
            "MissingCoordinates" => "请为每颗灯珠设置一个位置。",
            _ => FieldHint(error)
        };
    }

    private static string FieldHint(ConfigurationDiagnostic error)
    {
        // Only name short field identifiers in the editable JSON. Never expose file paths or parser output.
        var field = error.Path.Split('.').Last();
        if (!error.Path.StartsWith("$.", StringComparison.Ordinal) || field.Length is 0 or > 40 ||
            !field.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            return "配置格式有误，请检查后重试。";
        return error.Code switch
        {
            "Required" => $"请补上「{field}」。",
            "UnknownProperty" => $"无法识别「{field}」，请检查拼写。",
            "DuplicateProperty" => $"「{field}」重复了，请只保留一项。",
            _ => $"请检查「{field}」的值。"
        };
    }
}
