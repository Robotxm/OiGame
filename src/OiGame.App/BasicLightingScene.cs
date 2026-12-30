using OiGame.Configuration;
using OiGame.Lighting;

namespace OiGame.App;

internal sealed record LightingPreset(string Id, string Name, string Icon, bool Color = false,
    bool Speed = true, bool Music = false, bool Direction = false)
{
    public static readonly LightingPreset[] Global =
    [
        new(nameof(EasyEffect.Static), "常亮", "Static", Color: true, Speed: false),
        new(nameof(EasyEffect.Flicker), "闪烁", "Flicker", Color: true),
        new(nameof(EasyEffect.Breath), "呼吸", "Breath", Color: true),
        new(nameof(EasyEffect.Tune), "跃动", "Tune", Color: true),
        new(nameof(EasyEffect.Lightning), "闪电", "Lightning", Color: true),
        new(nameof(EasyEffect.Music), "音乐 A", "Notes", Speed: false, Music: true),
        new(nameof(EasyEffect.MusicA), "音乐 B", "Wave", Speed: false, Music: true),
        new(nameof(EasyEffect.MusicC), "音乐 C", "Headphones", Speed: false, Music: true),
        new(nameof(EasyEffect.MusicD), "音乐 D", "Equalizer", Speed: false, Music: true),
        new(nameof(EasyEffect.Rainbow), "彩虹", "Rainbow", Direction: true),
        new(nameof(EasyEffect.ColorCycle), "渐变", "Cycle"),
        new(nameof(EasyEffect.Sleep), "睡眠", "Sleep", Speed: false),
        new(nameof(EasyEffect.StarryNight), "繁星", "Stars"),
        new(nameof(EasyEffect.RazerConnect), "雷蛇联动", "Chroma", Speed: false),
        new(nameof(EasyEffect.StatusDisplay), "状态显示", "Temperature", Speed: false),
        new(nameof(EasyEffect.NewStart), "承启", "Sunrise"),
        new(nameof(EasyEffect.Pulse), "脉冲", "Pulse")
    ];

    public static readonly LightingPreset[] Spatial =
    [
        new(nameof(SpaceEffect.SpatialColor), "居合流幕", "Curtain"),
        new(nameof(SpaceEffect.Breath), "流动呼吸", "Breath", Color: true),
        new(nameof(SpaceEffect.ColorCycle), "霓虹渐变", "Cycle"),
        new(nameof(SpaceEffect.Rainbow), "无限彩虹", "Rainbow"),
        new(nameof(SpaceEffect.Music), "音阶瀑布", "Notes", Speed: false, Music: true),
        new(nameof(SpaceEffect.Music2), "律动流转", "Wave", Speed: false, Music: true),
        new(nameof(SpaceEffect.Music3), "音色共鸣", "Headphones", Speed: false, Music: true),
        new(nameof(SpaceEffect.Music4), "彩霞音柱", "Equalizer", Speed: false, Music: true),
        new(nameof(SpaceEffect.Ocean), "自然海浪", "Ocean", Speed: false),
        new(nameof(SpaceEffect.Aurora), "自然极光", "Aurora"),
        new(nameof(SpaceEffect.Meteor), "流星雨", "Meteor"),
        new(nameof(SpaceEffect.Energy), "矩阵运转", "Matrix", Color: true),
        new(nameof(SpaceEffect.Flame), "自然火焰", "Flame"),
        new(nameof(SpaceEffect.NewStart), "承启", "Sunrise"),
        new(nameof(SpaceEffect.Pulse), "脉冲", "Pulse"),
        new(nameof(SpaceEffect.Sleep), "睡眠", "Sleep", Speed: false)
    ];

    // Keep the advanced editor's device and spatial ordering while sharing the basic presets.
    public static IEnumerable<LightingPreset> ForAdvancedMode(string mode) => mode switch
    {
        nameof(CalculationMode.DeviceCalc) => LightingValidation.DeviceEffects.Select(e => Global.Single(p => p.Id == e.ToString())),
        nameof(CalculationMode.EasyCalc) => Global,
        nameof(CalculationMode.SpaceCalc) => Enum.GetNames<SpaceEffect>().Select(id => Spatial.Single(p => p.Id == id)),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}

internal sealed class LightingDraft(LightingPreset[] presets, string type, int[] color, double brightness,
    int speed, int sensitivity, int direction)
{
    public LightingPreset[] Presets { get; } = presets;
    public LightingPreset Effect { get; set; } = presets.FirstOrDefault(p => p.Id == type) ?? presets.First(p => p.Id == "Rainbow");
    private readonly RgbColor initialColor = new((byte)color[0], (byte)color[1], (byte)color[2]);
    private readonly Dictionary<string, RgbColor> colors = [];
    public RgbColor Color
    {
        get => colors.GetValueOrDefault(Effect.Id, initialColor);
        set => colors[Effect.Id] = value;
    }
    public double Brightness { get; set; } = brightness;
    public int Speed { get; set; } = Math.Clamp(speed, 1, 5);
    public int Sensitivity { get; set; } = sensitivity;
    public int Direction { get; set; } = Math.Clamp(direction, 0, 1);

    // Both editors use the shortest enabled channel for the shared one-dimensional strip.
    public static int StripLength(IReadOnlyList<ChannelConfiguration> channels) =>
        channels.Where(c => c.Enabled).Select(c => c.Length).DefaultIfEmpty(1).Min();

    public static LightingMode CreateEffect(CalculationMode mode, string type, RgbColor color, float brightness,
        int speed, int sensitivity, int direction, int fps, IReadOnlyList<ChannelConfiguration> channels)
    {
        if (mode == CalculationMode.SpaceCalc)
            return new SpatialLighting(new()
            {
                Effect = Enum.Parse<SpaceEffect>(type), Color = color, Brightness = brightness, Speed = speed,
                Sensitivity = sensitivity, Direction = direction, Fps = fps
            });

        var easy = new EasyEffectParameters
        {
            Effect = Enum.Parse<EasyEffect>(type), Color = color, Brightness = brightness, Speed = speed,
            Sensitivity = sensitivity, Direction = direction, Fps = fps, LedCount = StripLength(channels)
        };
        return mode switch
        {
            CalculationMode.DeviceCalc => new DeviceLighting(easy),
            CalculationMode.EasyCalc => new GlobalLighting(easy),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
    }
}

// One edit session. Changing the visible tab never sends a request or alters the saved profile.
internal sealed class BasicLightingScene
{
    private readonly LightingDraft global, spatial;
    private readonly int fps;
    private readonly ChannelConfiguration[] original;
    public IReadOnlyList<LightingDevice> Devices { get; }
    public IReadOnlySet<DeviceKey> Available { get; }
    public HashSet<DeviceKey> Selected { get; }
    public bool IsSpatial { get; set; }
    public LightingDraft Current => IsSpatial ? spatial : global;
    private LightingRequest? applied;
    public LightingRequest? Pending { get; private set; }
    public bool LightsOff { get; private set; }
    public LightingPreset? AppliedPreset => !LightsOff && applied != null && Selected.Count > 0 &&
        Selected.IsSubsetOf(applied.DeviceKeys) ? PresetForTab(applied) : null;
    public LightingPreset? EditingPreset => PresetForTab(Pending) ?? AppliedPreset;
    public bool CanResume => LightsOff && applied != null;

    private LightingPreset? PresetForTab(LightingRequest? request) => request switch
    {
        { Effect: GlobalLighting g } when !IsSpatial => global.Presets.FirstOrDefault(p => p.Id == g.Parameters.Effect.ToString()),
        { Effect: SpatialLighting s } when IsSpatial => spatial.Presets.FirstOrDefault(p => p.Id == s.Parameters.Effect.ToString()),
        _ => null
    };
    public ChannelConfiguration[] Layout { get; }
    private readonly ChannelConfiguration[] initialLayout;
    public void ResetLayout(int index) => Layout[index] = initialLayout[index];
    public IEnumerable<ChannelConfiguration> ActiveChannels => Layout.Where(c => Selected.Contains(c.Device) && c.Enabled);

    internal static string DeviceName(LightingDevice device)
    {
        var name = device.Name.Trim();
        if (name.Length > 0 && !name.Equals(device.Key.Family.ToString(), StringComparison.OrdinalIgnoreCase))
            return name;
        return device.Key.Family switch
        {
            DeviceFamily.GCard => "显卡",
            DeviceFamily.MBoard => "主板",
            DeviceFamily.DRAM => "内存",
            DeviceFamily.ControlBox => "控制盒",
            DeviceFamily.KeyBoard => "键盘",
            DeviceFamily.USBLED => "USB LED",
            _ => device.Key.Family.ToString()
        };
    }

    // Old imports can have zero brightness before a single device has been bound.
    // Never override a real scene's brightness, including an explicit zero.
    internal static LightingSettings EditorSettings(LightingSettings settings) =>
        settings.Devices.Count != 0 ? settings : settings with
        {
            // The first device binding starts a new scene, even for older empty profiles.
            RestoreOnLaunch = true,
            EasyEffect = settings.EasyEffect.Brightness == 0 ? settings.EasyEffect with { Brightness = 1 } : settings.EasyEffect,
            SpaceEffect = settings.SpaceEffect.Brightness == 0 ? settings.SpaceEffect with { Brightness = 1 } : settings.SpaceEffect
        };

    public BasicLightingScene(IReadOnlyList<LightingDevice> devices, LightingSettings settings,
        LightingSelection? selection = null, LightingRequest? lastSubmitted = null)
    {
        Devices = devices;
        settings = EditorSettings(settings);
        fps = settings.FrameRate;
        var g = settings.EasyEffect;
        var s = settings.SpaceEffect;
        global = new(LightingPreset.Global, g.Type, g.Color, g.Brightness, g.Speed, Math.Clamp(g.Sensitivity, 0, 255), g.Direction);
        spatial = new(LightingPreset.Spatial, s.Type, s.Color, s.Brightness, s.Speed, Math.Clamp(s.Sensitivity, 1, 100), s.Direction);
        List<ChannelConfiguration> channels = [with(capacity: devices.Count)];
        foreach (var (device, channel, existing) in LightingProfile.ChannelsFor(devices.Where(d => d.HasStableIdentity), settings))
        {
            channels.Add(existing == null
                ? new ChannelConfiguration { Device = device.Key, ChannelIndex = channel.Index, Enabled = channel.Length > 0, Length = channel.Length, ColorOrder = channel.DefaultOrder }
                : FromSettings(device.Key, existing));
        }
        Available = channels.Where(c => c.Enabled && c.Length > 0).Select(c => c.Device).ToHashSet();
        Selected = selection?.Restore(Available) ?? Available.ToHashSet();
        var known = settings.Devices.Where(d => Selected.Contains(new(Enum.Parse<DeviceFamily>(d.Family), d.DeviceId))).ToList();
        IsSpatial = known.Count > 0 && known.All(d => d.Mode == nameof(CalculationMode.SpaceCalc));
        if (lastSubmitted is { Effect: GlobalLighting or SpatialLighting } &&
            Selected.Count > 0 && Selected.IsSubsetOf(lastSubmitted.DeviceKeys) &&
            (lastSubmitted.ExpectedGeneration == null || lastSubmitted.ExpectedGeneration == devices[0].Generation))
        {
            applied = lastSubmitted;
            IsSpatial = applied.Effect is SpatialLighting;
            if (AppliedPreset is { } preset) Current.Effect = preset;
        }
        original = channels.ToArray();
        Layout = original.ToArray();
        var row = 0;
        var count = Layout.Count(c => c.Enabled);
        for (var i = 0; i < Layout.Length; i++)
        {
            var c = Layout[i];
            if (!c.Enabled) continue;
            // Preserve calibrated paths. Only channels without a complete path receive an initial row.
            var y = (int)Math.Round(99.0 * ++row / (count + 1));
            if (c.Points.Count != c.Length) Arrange(i, false, y, false);
        }
        initialLayout = Layout.ToArray();
    }

    public static ChannelConfiguration FromSettings(DeviceKey key, ChannelSettings c) => new()
    {
        Device = key, ChannelIndex = c.Index, Enabled = c.Enabled, Length = c.Length,
        ColorOrder = string.Concat(c.RgbOrder), Gain = new((float)c.Calibration.R, (float)c.Calibration.G, (float)c.Calibration.B),
        Points = c.Points.Select(p => new LedPoint(p.X, p.Y)).ToArray()
    };

    public void Arrange(int index, bool vertical, int offset, bool reverse)
    {
        var channel = Layout[index];
        var points = new LedPoint[channel.Length];
        for (var i = 0; i < points.Length; i++)
        {
            var t = points.Length == 1 ? 50 : (int)Math.Round(99.0 * i / (points.Length - 1));
            points[reverse ? points.Length - i - 1 : i] = vertical ? new(offset, t) : new(t, offset);
        }
        Layout[index] = channel with { Points = points };
    }

    // Take the snapshot at edit time. A later tab change must not change its destination.
    public LightingRequest? BeginEdit(bool power = false)
    {
        if (Selected.Count == 0) return Pending = null;
        if (power && LightsOff && applied != null)
            return Pending = Request(turnOff: false, resume: applied);
        return Pending = Request(power);
    }

    public bool ShouldSyncSelection => !LightsOff && PresetForTab(Pending ?? applied) != null;
    public void CancelPending() => Pending = null;

    public void Complete(LightingRequest request, bool submitted)
    {
        if (submitted)
        {
            LightsOff = request.Effect is DeviceLighting { Parameters.Effect: EasyEffect.Sleep };
            if (!LightsOff) Accept(request);
        }
        if (ReferenceEquals(request, Pending)) Pending = null;
    }

    public LightingRequest Request(bool turnOff) => Request(turnOff, resume: null);

    private LightingRequest Request(bool turnOff, LightingRequest? resume)
    {
        var keys = Devices.Select(d => d.Key).Where(Selected.Contains).ToArray();
        var spatialTab = resume == null ? IsSpatial : resume.Effect is SpatialLighting;
        var mode = turnOff ? CalculationMode.DeviceCalc : spatialTab ? CalculationMode.SpaceCalc : CalculationMode.EasyCalc;
        // A pending draft can be interrupted by the power button. Resume the last submission
        // with the current device scope and obtain a fresh temperature sample on submission.
        var source = mode == CalculationMode.SpaceCalc ? Layout : original;
        var channels = source.Where(c => Selected.Contains(c.Device)).ToArray();
        var draft = spatialTab ? spatial : global;
        LightingMode effect = resume switch
        {
            { Effect: GlobalLighting g } => new GlobalLighting(g.Parameters with { LedCount = LightingDraft.StripLength(channels) }),
            { Effect: SpatialLighting s } => s,
            _ => LightingDraft.CreateEffect(mode, turnOff ? nameof(EasyEffect.Sleep) : draft.Effect.Id,
                draft.Color, (float)draft.Brightness, draft.Speed, draft.Sensitivity, draft.Direction, fps, channels)
        };
        return new()
        {
            DeviceKeys = keys, Channels = channels, ExpectedGeneration = Devices.FirstOrDefault()?.Generation,
            Effect = effect
        };
    }

    private void Accept(LightingRequest request)
    {
        applied = request;
        if (request.Effect is not SpatialLighting) return;
        var updated = request.Channels.ToDictionary(c => (c.Device, c.ChannelIndex));
        for (var i = 0; i < original.Length; i++)
        {
            var channel = original[i];
            if (updated.TryGetValue((channel.Device, channel.ChannelIndex), out var replacement))
                original[i] = replacement;
        }
    }
}
