namespace OiGame.Lighting;

public static class LightingValidation
{
    public static IReadOnlyList<EasyEffect> DeviceEffects { get; } = Array.AsReadOnly(new[] { EasyEffect.Sleep, EasyEffect.Static, EasyEffect.Breath, EasyEffect.ColorCycle, EasyEffect.Rainbow, EasyEffect.Tune, EasyEffect.Flicker, EasyEffect.Lightning, EasyEffect.StarryNight });
    public static void Validate(LightingRequest request, IReadOnlyList<LightingDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.DeviceKeys.Count == 0) throw new LightingInputException(LightingIssue.ChooseDevice, "请选择至少一个灯效设备。");
        var selected = request.DeviceKeys.ToHashSet();
        if (selected.Count != request.DeviceKeys.Count) throw new ArgumentException("设备选择重复。");
        var parameters = request.Parameters;
        ArgumentNullException.ThrowIfNull(parameters);
        var space = parameters as SpaceEffectParameters;
        if (parameters is EasyEffectParameters easy)
        {
            Validate(easy);
            if (request.Effect is DeviceLighting && !DeviceEffects.Contains(easy.Effect))
                throw new LightingInputException(LightingIssue.UnsupportedEffect, "该效果不在已恢复的单设备效果集合中。");
            if (easy.Effect == EasyEffect.ImmersiveGameplay)
                throw new LightingInputException(LightingIssue.UnsupportedEffect, "沉浸输入尚无已验证的后端，本构建不启用。");
        }
        else if (space != null) Validate(space);

        var inventory = devices.ToLookup(d => d.Key);
        foreach (var key in request.DeviceKeys)
        {
            var matches = inventory[key];
            if (matches.Count() != 1 || matches.First() is not { HasStableIdentity: true } device)
                throw new LightingInputException(LightingIssue.DeviceUnavailable, $"设备不存在或 ID 不唯一：{key}");
            if (request.ExpectedGeneration is {} generation && device.Generation != generation)
                throw new LightingInputException(LightingIssue.DeviceUnavailable, "设备列表已刷新，请重新选择设备。");
            if (device.Channels.Count == 0) throw new LightingInputException(LightingIssue.DeviceUnavailable, $"设备没有可用 RGB 通道：{key}");
        }
        if (request.Channels.GroupBy(c => (c.Device, c.ChannelIndex)).Any(g => g.Count() != 1)) throw new ArgumentException("同一设备的通道配置重复。");
        foreach (var channel in request.Channels)
        {
            if (!selected.Contains(channel.Device)) throw new ArgumentException("通道配置包含未选中的设备。");
            var available = inventory[channel.Device].Single().Channels.SingleOrDefault(c => c.Index == channel.ChannelIndex)
                ?? throw new LightingInputException(LightingIssue.DeviceUnavailable, "通道已移除或索引无效。");
            if (channel.Length < 0 || channel.Length > Math.Min(100, available.MaximumLength) || channel.Enabled && channel.Length == 0) throw new LightingInputException(LightingIssue.LedCount, "灯珠数超出当前通道能力。");
            if (channel.ColorOrder is null || channel.ColorOrder.Length != 3 || new string(channel.ColorOrder.Order().ToArray()) != "BGR") throw new ArgumentException("RGB 顺序必须是 R/G/B 的一个排列。");
            if (!ValidGain(channel.Gain.R) || !ValidGain(channel.Gain.G) || !ValidGain(channel.Gain.B))
                throw new ArgumentException("RGB 校正系数必须在 0.25 至 1 之间。");
            if (channel.Points.Count > 100) throw new ArgumentException("一个通道最多支持 100 个空间坐标。");
            if (space != null && channel.Enabled)
            {
                if (channel.Points.Count != channel.Length) throw new LightingInputException(LightingIssue.Layout, "空间坐标数必须等于启用的灯珠数。");
                if (channel.Points.Any(p => p.X < 0 || p.Y < 0 || p.X >= space.Width || p.Y >= space.Height)) throw new LightingInputException(LightingIssue.Layout, "空间坐标超出画布范围。");
            }
        }
        if (space != null && !request.Channels.Any(c => c.Enabled)) throw new LightingInputException(LightingIssue.Layout, "空间模式需要至少一个已布局通道。");
        if (request.UsesTemperature)
        {
            if (request.Temperature is not { Binding: { } binding, Initial: { } initial })
                throw new LightingInputException(LightingIssue.TemperatureSource, "温度灯效需要明确的传感器和有效初始样本。");
            ValidateTemperature(initial, binding, DateTimeOffset.UtcNow);
        }
        else if (request.Temperature != null)
            throw new LightingInputException(LightingIssue.TemperatureSource, "仅全局状态显示可绑定温度。");
    }

    private static bool ValidGain(float gain) => gain is >= .25f and <= 1;

    public static void Validate(EasyEffectParameters p)
    {
        if (!Enum.IsDefined(p.Effect)) throw new ArgumentException("未知一维灯效。");
        Common(p.Brightness, p.Speed, p.Sensitivity, p.Fps, p.Direction, 0, 255);
        if (p.LedCount is < 1 or > 100) throw new LightingInputException(LightingIssue.LedCount, "计算器灯珠数必须在 1 至 100 之间。");
    }
    public static void Validate(SpaceEffectParameters p)
    {
        if (!Enum.IsDefined(p.Effect)) throw new ArgumentException("未知空间灯效。");
        Common(p.Brightness, p.Speed, p.Sensitivity, p.Fps, p.Direction, 1, 100);
        if (p.Width is < 20 or > 100 || p.Height is < 11 or > 100) throw new ArgumentException("空间画布尺寸必须在 20×11 至 100×100 之间。");
    }
    private static void Common(float brightness, int speed, int sensitivity, int fps, int direction, int minSensitivity, int maxSensitivity)
    {
        if (!float.IsFinite(brightness) || brightness < 0 || brightness > 1) throw new ArgumentException("亮度必须在 0 至 1 之间。");
        if (speed is < 1 or > 5 || sensitivity < minSensitivity || sensitivity > maxSensitivity || fps is < 1 or > 60 || direction is < 0 or > 1)
            throw new LightingInputException(LightingIssue.EffectSettings, "速度、灵敏度、帧率或方向超出应用允许的范围。");
    }
    public static void ValidateTemperature(TemperatureInput input, TemperatureBinding binding, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(binding.SensorKey) || binding.SensorKey != input.SensorKey || !input.IsValid || !double.IsFinite(input.Celsius) || input.Celsius < -100 || input.Celsius > 200)
            throw new LightingInputException(LightingIssue.TemperatureSource, "温度样本无效或来自不同传感器。");
        if (binding.Minimum >= binding.Maximum || binding.StaleAfterMilliseconds < 1000) throw new LightingInputException(LightingIssue.TemperatureRange, "温度阈值或过期时间无效。");
        if (input.CapturedAt > now.AddSeconds(1) || now - input.CapturedAt > TimeSpan.FromMilliseconds(binding.StaleAfterMilliseconds)) throw new LightingInputException(LightingIssue.TemperatureSource, "温度样本已过期。");
    }
}
