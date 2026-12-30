using System.Reflection;
using System.Text.Json;

namespace OiGame.Configuration;

public static class ProfileValidator
{
    private static readonly JsonDocument Schema = ReadSchema();

    private static JsonDocument ReadSchema()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("OiGame.Configuration.profile.schema.json")!;
        return JsonDocument.Parse(stream);
    }

    public static IReadOnlyList<ConfigurationDiagnostic> Validate(AppProfile? profile,
        IReadOnlyList<DeviceCapability>? capabilities = null) => ValidateForSave(profile, out _, capabilities);

    internal static IReadOnlyList<ConfigurationDiagnostic> ValidateForSave(AppProfile? profile, out string json,
        IReadOnlyList<DeviceCapability>? capabilities = null)
    {
        json = "";
        try
        {
            json = ProfileJson.Serialize(profile!);
            return ValidateJson(json, capabilities);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NullReferenceException)
        { return [new("InvalidModel", "$", "配置含空对象、非有限数或不能序列化的值：" + ex.Message)]; }
    }

    public static IReadOnlyList<ConfigurationDiagnostic> ValidateJson(string json,
        IReadOnlyList<DeviceCapability>? capabilities = null, bool forEditor = false) =>
        ParseJson(json, out _, capabilities, forEditor);

    internal static IReadOnlyList<ConfigurationDiagnostic> ParseJson(string json, out AppProfile? parsed,
        IReadOnlyList<DeviceCapability>? capabilities = null, bool forEditor = false)
    {
        parsed = null;
        var errors = new List<ConfigurationDiagnostic>();
        try
        {
            using var document = JsonDocument.Parse(json, new() { MaxDepth = 64 });
            ValidateNode(document.RootElement, Schema.RootElement, "$", errors);
            // Deserialization supplies both defaults for the editor. File validation remains strict.
            if (forEditor)
                errors.RemoveAll(e => e.Code == "Required" && e.Path is "$.monitoring.intervalMs" or "$.monitoring.staleAfterMs");
            if (errors.Count != 0) return errors;
            var profile = document.RootElement.Deserialize(ProfileJsonContext.Default.AppProfile)!;
            if (profile.Monitoring.StaleAfterMs <= profile.Monitoring.IntervalMs)
                errors.Add(new("StaleInterval", "$.monitoring.staleAfterMs", "过期阈值必须大于采样周期。"));
            if (profile.Lighting.TemperatureEffect.MinimumCelsius >= profile.Lighting.TemperatureEffect.MaximumCelsius)
                errors.Add(new("TemperatureRange", "$.lighting.temperatureEffect", "最低温度必须小于最高温度。"));
            var available = capabilities?.ToLookup(c => (c.Family, c.DeviceId));
            HashSet<(string, string)> identities = [with(capacity: profile.Lighting.Devices.Count)];
            for (var i = 0; i < profile.Lighting.Devices.Count; i++)
            {
                var device = profile.Lighting.Devices[i];
                var path = $"$.lighting.devices[{i}]";
                if (string.IsNullOrWhiteSpace(device.DeviceId)) errors.Add(new("EmptyIdentity", path + ".deviceId", "设备 ID 不能为空或空白。"));
                if (!identities.Add((device.Family, device.DeviceId))) errors.Add(new("DuplicateIdentity", path, "设备族与原始 ID 组合必须唯一。"));
                if (device.Mode == "DeviceCalc" && device.DeviceEffect is null)
                    errors.Add(new("MissingEffect", path, "DeviceCalc 模式必须设置 deviceEffect。"));
                HashSet<int> channelIndices = [with(capacity: device.Channels.Count)];
                foreach (var channel in device.Channels)
                {
                    var cp = path + $".channels[index={channel.Index}]";
                    if (!channelIndices.Add(channel.Index)) errors.Add(new("DuplicateChannel", cp, "通道索引重复。"));
                    if (channel.RgbOrder.Distinct(StringComparer.Ordinal).Count() != 3)
                        errors.Add(new("RgbPermutation", cp + ".rgbOrder", "RGB 顺序必须恰好是 R、G、B 的排列。"));
                    if (device.Mode == "SpaceCalc" && channel.Enabled && channel.Points.Count < channel.Length)
                        errors.Add(new("MissingCoordinates", cp + ".points", "空间坐标数量必须覆盖启用通道的每颗灯珠。"));
                }
                if (available is null) continue;
                var matches = available[(device.Family, device.DeviceId)];
                if (matches.Count() != 1)
                {
                    errors.Add(new("DeviceNotUnique", path, "设备不存在或 ID 不唯一，不能恢复配置。"));
                    continue;
                }
                var capability = matches.Single();
                if (!capability.Modes.Contains(device.Mode)) errors.Add(new("UnsupportedMode", path + ".mode", "当前设备不支持该模式。"));
                if (device.Mode == "DeviceCalc" && device.DeviceEffect is not null && capability.DeviceEffects is not null && !capability.DeviceEffects.Contains(device.DeviceEffect.Type))
                    errors.Add(new("UnsupportedEffect", path + ".deviceEffect", "当前设备不支持该效果。"));
                foreach (var channel in device.Channels)
                    if (!capability.ChannelMaximumLengths.TryGetValue(channel.Index, out var max) || channel.Length > Math.Min(100, max))
                        errors.Add(new("ChannelCapability", path + ".channels", "通道不存在或灯珠数超过当前设备能力。"));
            }
            if (errors.Count == 0) parsed = profile;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        { errors.Add(new("InvalidJson", "$", ex.Message) { LineNumber = (ex as JsonException)?.LineNumber + 1 }); }
        return errors;
    }

    // The bundled schema uses exactly these JSON Schema 2020-12 validation keywords.
    // It is not advertised as a general-purpose JSON Schema engine.
    private static void ValidateNode(JsonElement value, JsonElement rule, string path, List<ConfigurationDiagnostic> errors)
    {
        if (rule.TryGetProperty("$ref", out var reference))
        {
            var target = Schema.RootElement;
            foreach (var part in reference.GetString()![2..].Split('/')) target = target.GetProperty(part);
            ValidateNode(value, target, path, errors);
            return;
        }
        if (rule.TryGetProperty("type", out var types))
        {
            var valid = types.ValueKind == JsonValueKind.Array ? types.EnumerateArray().Any(t => MatchesType(value, t.GetString()!)) : MatchesType(value, types.GetString()!);
            if (!valid) { errors.Add(new("Type", path, "字段类型不符合配置规范。")); return; }
        }
        if (rule.TryGetProperty("const", out var constant) && !JsonElement.DeepEquals(value, constant)) errors.Add(new("Constant", path, "配置版本不受支持。"));
        if (rule.TryGetProperty("enum", out var choices) && !choices.EnumerateArray().Any(x => JsonElement.DeepEquals(value, x))) errors.Add(new("Enum", path, "未知枚举值。"));
        if (value.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = [with(StringComparer.Ordinal)];
            rule.TryGetProperty("properties", out var properties);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) errors.Add(new("DuplicateProperty", path + "." + property.Name, "JSON 属性重复。"));
                if (properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(property.Name, out var child)) ValidateNode(property.Value, child, path + "." + property.Name, errors);
                else if (rule.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.False) errors.Add(new("UnknownProperty", path + "." + property.Name, "不允许未知配置字段。"));
            }
            if (rule.TryGetProperty("required", out var required)) foreach (var field in required.EnumerateArray())
                if (!names.Contains(field.GetString()!)) errors.Add(new("Required", path + "." + field.GetString(), "缺少必填字段。"));
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            var count = value.GetArrayLength();
            if (rule.TryGetProperty("minItems", out var min) && count < min.GetInt32() || rule.TryGetProperty("maxItems", out var max) && count > max.GetInt32()) errors.Add(new("ArrayLength", path, "数组长度不符合规范。"));
            if (rule.TryGetProperty("items", out var itemRule))
            {
                var index = 0;
                foreach (var item in value.EnumerateArray()) ValidateNode(item, itemRule, path + $"[{index++}]", errors);
            }
        }
        if (value.ValueKind == JsonValueKind.String && rule.TryGetProperty("minLength", out var minLength) && value.GetString()!.Length < minLength.GetInt32()) errors.Add(new("StringLength", path, "字符串不能为空。"));
        if (value.ValueKind == JsonValueKind.Number)
        {
            var number = value.GetDouble();
            if (!double.IsFinite(number) || rule.TryGetProperty("minimum", out var min) && number < min.GetDouble() || rule.TryGetProperty("maximum", out var max) && number > max.GetDouble()) errors.Add(new("Range", path, "数值超出配置允许范围。"));
        }
    }

    private static bool MatchesType(JsonElement value, string type) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        "number" => value.ValueKind == JsonValueKind.Number,
        _ => false
    };
}
