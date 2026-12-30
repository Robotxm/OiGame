using OiGame.Configuration;
using OiGame.Lighting;

namespace OiGame.App;

// Only user-submitted scenes cross this boundary. Native indices and live readings stay in the session.
internal static class LightingProfile
{
    public static IEnumerable<(LightingDevice Device, LightingChannel Channel, ChannelSettings? Saved)> ChannelsFor(
        IEnumerable<LightingDevice> devices, LightingSettings settings)
    {
        var saved = settings.Devices.ToDictionary(d => (d.Family, d.DeviceId));
        foreach (var device in devices)
        {
            var key = device.Key;
            var channels = saved.GetValueOrDefault((key.Family.ToString(), key.DeviceId))?.Channels.ToDictionary(c => c.Index);
            foreach (var channel in device.Channels)
                yield return (device, channel, channels?.GetValueOrDefault(channel.Index));
        }
    }

    public static LightingSettings WithScene(LightingSettings current, LightingRequest request)
    {
        var selected = request.DeviceKeys.ToHashSet();
        var devices = current.Devices.Where(d => !selected.Contains(new(Enum.Parse<DeviceFamily>(d.Family), d.DeviceId))).ToList();
        var channels = request.Channels.ToLookup(c => c.Device);
        foreach (var key in request.DeviceKeys)
            devices.Add(new DeviceSettings
            {
                Family = key.Family.ToString(), DeviceId = key.DeviceId, Mode = request.Mode.ToString(),
                DeviceEffect = request.Effect is DeviceLighting device ? ToSettings(device.Parameters) : null,
                Channels = channels[key].Select(c => new ChannelSettings
                {
                    Index = c.ChannelIndex, Enabled = c.Enabled, Length = c.Length, RgbOrder = c.ColorOrder.Select(x => x.ToString()).ToArray(),
                    Calibration = new() { R = c.Gain.R, G = c.Gain.G, B = c.Gain.B }, Points = c.Points.Select(p => new SpacePoint(p.X, p.Y)).ToList()
                }).ToList()
            });
        var lighting = BasicLightingScene.EditorSettings(current) with { Devices = devices, FrameRate = request.Parameters.Fps };
        return request.Effect switch
        {
            DeviceLighting => lighting,
            GlobalLighting global => lighting with
            {
                EasyEffect = ToSettings(global.Parameters),
                TemperatureEffect = global.Temperature is { Binding: var t }
                    ? lighting.TemperatureEffect with { SourceDeviceKey = t.SensorKey, MinimumCelsius = t.Minimum, MaximumCelsius = t.Maximum }
                    : lighting.TemperatureEffect
            },
            SpatialLighting spatial => lighting with { SpaceEffect = ToSettings(spatial.Parameters) }
        };
    }

    private static SpaceEffectSettings ToSettings(SpaceEffectParameters p) => new()
    { Type = p.Effect.ToString(), Color = [p.Color.R, p.Color.G, p.Color.B], Brightness = p.Brightness, Speed = p.Speed, Sensitivity = p.Sensitivity, Direction = p.Direction };

    private static EasyEffectSettings ToSettings(EasyEffectParameters p) => new()
    { Type = p.Effect.ToString(), Color = [p.Color.R, p.Color.G, p.Color.B], Brightness = p.Brightness, Speed = p.Speed, Sensitivity = p.Sensitivity, LedCount = p.LedCount, Direction = p.Direction };

    // Per-device effects run independently. Each shared calculator takes one request for all its devices.
    public static List<LightingRequest> RestoreScenes(LightingSettings settings, IReadOnlyList<LightingDevice> devices,
        Func<DeviceKey, bool> include)
    {
        var inventory = devices.ToLookup(d => d.Key);
        List<LightingRequest> independent = [], shared = [];
        foreach (var saved in settings.Devices)
        {
            var key = new DeviceKey(Enum.Parse<DeviceFamily>(saved.Family), saved.DeviceId);
            if (!include(key)) continue;
            var matches = inventory[key];
            if (matches.Count() != 1 || matches.First() is not { HasStableIdentity: true } device)
                throw new ActionRequiredException("找不到配置中的设备，请检查连接后点击「重新查找设备」。", $"无法唯一匹配设备：{key}。配置未应用。");
            var request = Restore(settings, saved, device);
            if (request.Effect is DeviceLighting) independent.Add(request);
            else shared.Add(request);
        }
        foreach (var group in shared.GroupBy(r => r.Mode))
            independent.Add(group.First() with
            {
                DeviceKeys = group.SelectMany(r => r.DeviceKeys).ToArray(),
                Channels = group.SelectMany(r => r.Channels).ToArray()
            });
        return independent;
    }

    public static LightingRequest Restore(LightingSettings lighting, DeviceSettings saved, LightingDevice device)
    {
        var fps = lighting.FrameRate;
        return new()
        {
            DeviceKeys = new[] { device.Key }, ExpectedGeneration = device.Generation,
            Channels = saved.Channels.Select(c => BasicLightingScene.FromSettings(device.Key, c)).ToArray(),
            Effect = saved.Mode switch
            {
                nameof(CalculationMode.DeviceCalc) when saved.DeviceEffect is { } effect => new DeviceLighting(FromSettings(effect, fps)),
                nameof(CalculationMode.EasyCalc) => new GlobalLighting(FromSettings(lighting.EasyEffect, fps)),
                nameof(CalculationMode.SpaceCalc) => new SpatialLighting(FromSettings(lighting.SpaceEffect, fps)),
                _ => throw new ArgumentException("配置中的灯效模式或参数无效。")
            }
        };
    }

    private static EasyEffectParameters FromSettings(EasyEffectSettings p, int fps) => new()
    {
        Effect = Enum.Parse<EasyEffect>(p.Type), Color = ToColor(p.Color), Brightness = (float)p.Brightness,
        Speed = p.Speed, Sensitivity = p.Sensitivity, LedCount = p.LedCount, Direction = p.Direction, Fps = fps
    };

    private static SpaceEffectParameters FromSettings(SpaceEffectSettings p, int fps) => new()
    {
        Effect = Enum.Parse<SpaceEffect>(p.Type), Color = ToColor(p.Color), Brightness = (float)p.Brightness,
        Speed = p.Speed, Sensitivity = p.Sensitivity, Direction = p.Direction, Fps = fps
    };

    private static RgbColor ToColor(int[] rgb) => new((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]);
}
