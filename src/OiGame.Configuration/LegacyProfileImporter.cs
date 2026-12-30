using System.Text.Json;

namespace OiGame.Configuration;

/// <summary>The binding is supplied after device enumeration; legacy directory names cannot establish a device family.</summary>
public sealed record LegacyDeviceBinding(string Family, string DeviceId, string RelativeDirectory, IReadOnlyList<ChannelSettings>? Channels = null);
public sealed record LegacyImportResult(AppProfile? Profile, IReadOnlyList<ConfigurationDiagnostic> Diagnostics);

/// <summary>Reads original CCData only. It never starts a service, opens a DLL, applies hardware settings, or writes imported files.</summary>
public sealed class LegacyProfileImporter
{
    private static readonly string[] EasyTypes = ["Sleep", "Static", "Breath", "ColorCycle", "Rainbow", "Tune", "Flicker", "Lightning", "StarryNight", "ImmersiveGameplay", "Music", "MusicA", "RazerConnect", "StatusDisplay", "MusicC", "MusicD", "NewStart", "Pulse"];
    private static readonly string[] SpaceTypes = ["Sleep", "SpatialColor", "Breath", "ColorCycle", "Rainbow", "Music", "Music2", "Ocean", "Music3", "Music4", "Aurora", "Meteor", "Energy", "Flame", "NewStart", "Pulse"];

    public async Task<LegacyImportResult> ImportAsync(string configsDirectory,
        IEnumerable<LegacyDeviceBinding>? deviceBindings = null, CancellationToken cancellationToken = default)
    {
        var diagnostics = new List<ConfigurationDiagnostic>();
        try
        {
            var root = Path.GetFullPath(configsDirectory);
            if (!Directory.Exists(root)) return new(null, [new("MissingDirectory", root, "原配置目录不存在。请选择 CCData/Configs。")]);
            var normal = await ReadAsync(root, "NormalConfig.json", diagnostics, cancellationToken);
            var global = await ReadAsync(root, "GlobalLightingConfig.json", diagnostics, cancellationToken);
            var space = await ReadAsync(root, "SpaceLightConfig.json", diagnostics, cancellationToken);
            if (normal is null && global is null && space is null)
                return new(null, [.. diagnostics, new("NoLegacyFiles", root, "未找到 NormalConfig、GlobalLightingConfig 或 SpaceLightConfig。")]);
            var type = Int(normal, "MonitorRefreshType", 0);
            var interval = type switch { 0 => 1000, 1 => 2000, 2 => 3000, 3 => Math.Max(1000, Int(normal, "MonitorRefreshInterval", 1000)), _ => 1000 };
            if (type is < 0 or > 3) diagnostics.Add(new("RefreshFallback", "NormalConfig.MonitorRefreshType", "未知刷新类型已按原规则使用 1000ms。", DiagnosticSeverity.Warning));
            var easy = ReadEasy(global);
            var spaceSettings = new SpaceEffectSettings
            {
                Type = Effect(space, SpaceTypes),
                Color = Color(Property(space, "Color"), [0, 250, 154]),
                Brightness = Int(space, "Bri", 255) / 255d,
                Sensitivity = Int(space, "Sensitivity", 10),
                Speed = Int(space, "Speed", 2),
                Direction = Int(space, "Dir", 0)
            };
            var devices = new List<DeviceSettings>();
            foreach (var binding in deviceBindings ?? [])
            {
                var relativeFile = Path.Combine(binding.RelativeDirectory, "LightingConfig.json");
                var item = await ReadAsync(root, relativeFile, diagnostics, cancellationToken);
                if (item is null) continue;
                devices.Add(new()
                {
                    Family = binding.Family,
                    DeviceId = binding.DeviceId,
                    Mode = "DeviceCalc",
                    DeviceEffect = ReadEasy(item) with { LedCount = binding.Channels is { Count: > 0 } ? binding.Channels.Max(c => c.Length) : 0 },
                    Channels = binding.Channels?.ToList() ?? []
                });
                if (binding.Channels is not { Count: > 0 }) diagnostics.Add(new("ChannelsNeedBinding", relativeFile, "原文件没有通道能力；已保留效果，应用前请根据当前设备配置通道。", DiagnosticSeverity.Warning));
            }
            var profile = new AppProfile
            {
                Monitoring = new() { IntervalMs = interval, StaleAfterMs = checked(Math.Max(5000, interval * 3)), StartOnLaunch = false },
                Lighting = new()
                {
                    RestoreOnLaunch = false,
                    FrameRate = Int(normal, "WriteSpeed", 30),
                    EasyEffect = easy,
                    SpaceEffect = spaceSettings,
                    TemperatureEffect = new() { MinimumCelsius = Int(global, "MinTemp", 45), MaximumCelsius = Int(global, "MaxTemp", 70) },
                    Devices = devices
                }
            };
            diagnostics.Add(new("ExplicitApplyRequired", root, "已导入参数。自动采样和灯效恢复保持关闭；设备、温度来源及原生能力需重新绑定后显式应用。", DiagnosticSeverity.Information));
            diagnostics.Add(new("LegacyScope", root, "导入不推断原 ConnectedDevices 位掩码、空间布局或硬件能力；未绑定的旧设备配置不会自动恢复。", DiagnosticSeverity.Warning));
            diagnostics.AddRange(ProfileValidator.Validate(profile));
            return new(diagnostics.Any(x => x.Severity == DiagnosticSeverity.Error) ? null : profile, diagnostics);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
        { return new(null, [.. diagnostics, new("ImportFailed", configsDirectory, ex.Message)]); }
    }

    private static EasyEffectSettings ReadEasy(JsonElement? item)
    {
        var type = Effect(item, EasyTypes);
        var colors = Property(item, "EffectColors");
        var color = Property(colors, type);
        return new() { Type = Bool(item, "IsOpenLight", true) ? type : "Sleep", Color = Color(color, [255, 0, 0]), Brightness = Int(item, "Bri", 255) / 255d,
            Sensitivity = Int(item, "Sensitivity", 10), Speed = Int(item, "Speed", 2), Direction = Int(item, "Dir", 0), LedCount = Int(item, "LEDCount", 100) };
    }

    private static JsonElement? Property(JsonElement? parent, string name)
    {
        if (parent is null) return null;
        if (parent.Value.ValueKind != JsonValueKind.Object) throw new JsonException($"{name} 的父对象类型无效。");
        return parent.Value.TryGetProperty(name, out var field) ? field : null;
    }
    private static int Int(JsonElement? parent, string name, int fallback) => Property(parent, name) is { } value ? value.GetInt32() : fallback;
    private static bool Bool(JsonElement? parent, string name, bool fallback) => Property(parent, name) is { } value ? value.GetBoolean() : fallback;
    private static int[] Color(JsonElement? value, int[] fallback) => value is null ? fallback : [Int(value, "R", 0), Int(value, "G", 0), Int(value, "B", 0)];
    private static string Effect(JsonElement? item, string[] allowed)
    {
        var value = Property(item, "SelectEffect");
        if (value is null) return "Rainbow";
        if (value.Value.ValueKind == JsonValueKind.Number && value.Value.TryGetInt32(out var number) && number >= 0 && number < allowed.Length) return allowed[number];
        if (value.Value.ValueKind == JsonValueKind.String && allowed.Contains(value.Value.GetString(), StringComparer.Ordinal)) return value.Value.GetString()!;
        throw new JsonException("SelectEffect 不是受支持的效果值。");
    }

    private static async Task<JsonElement?> ReadAsync(string root, string relativePath, List<ConfigurationDiagnostic> diagnostics, CancellationToken ct)
    {
        if (Path.IsPathRooted(relativePath)) throw new ArgumentException("导入路径必须相对于 CCData/Configs。");
        var path = Path.GetFullPath(Path.Combine(root, relativePath));
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) throw new ArgumentException("导入路径越出指定配置目录。");
        // Refuse symlink/junction traversal rather than allowing a relative name to escape its root.
        for (var current = path; current.Length >= root.Length; current = Path.GetDirectoryName(current)!)
        {
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("导入路径含链接或重解析点。");
            if (string.Equals(current, root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) break;
        }
        if (!File.Exists(path)) { diagnostics.Add(new("LegacyFileMissing", relativePath, "文件不存在，采用文档中的原配置默认值。", DiagnosticSeverity.Information)); return null; }
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > ProfileStore.MaximumBytes) throw new JsonException("原配置文件超过 4 MiB 上限。");
        using var document = await JsonDocument.ParseAsync(stream, new() { MaxDepth = 64 }, ct).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("原配置必须为 JSON 对象。");
        return document.RootElement.Clone();
    }
}
