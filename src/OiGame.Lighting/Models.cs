namespace OiGame.Lighting;

public enum DeviceFamily { GCard = 1, MBoard = 2, DRAM = 3, ControlBox = 5, KeyBoard = 6, USBLED = 7 }
public enum CalculationMode { None, DeviceCalc, EasyCalc, SpaceCalc, Win11Mode }
public enum EasyEffect { Sleep, Static, Breath, ColorCycle, Rainbow, Tune, Flicker, Lightning, StarryNight, ImmersiveGameplay, Music, MusicA, RazerConnect, StatusDisplay, MusicC, MusicD, NewStart, Pulse }
public enum SpaceEffect { Sleep, SpatialColor, Breath, ColorCycle, Rainbow, Music, Music2, Ocean, Music3, Music4, Aurora, Meteor, Energy, Flame, NewStart, Pulse }
public enum ApplyState { Rejected, Failed, SubmittedUnverified, VerifiedByReadback, Simulated }
public enum DeviceOwnership { Application, WindowsDynamicLighting, Via, ExternalControlBox }
public readonly record struct DeviceKey(DeviceFamily Family, string DeviceId)
{
    public override string ToString() => $"{Family} / {DeviceId}";
}
public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public static RgbColor Red => new(255, 0, 0);
    public static RgbColor White => new(255, 255, 255);
    public string Hex => $"#{R:X2}{G:X2}{B:X2}";
}
public readonly record struct LedPoint(int X, int Y);
public readonly record struct RgbGain(float R, float G, float B)
{
    public static RgbGain Identity => new(1, 1, 1);
}
public sealed record LightingChannel(int Index, string Name, int Length, int MaximumLength, string DefaultOrder = "RGB");
public sealed record LightingDevice(DeviceKey Key, string Name, IReadOnlyList<LightingChannel> Channels, long Generation, bool IsSimulated, bool SupportsWindowsLighting = false, bool HasStableIdentity = true);
public closed record EffectParameters
{
    public RgbColor Color { get; init; } = RgbColor.Red;
    public float Brightness { get; init; } = 1;
    public int Speed { get; init; } = 5;
    public int Sensitivity { get; init; } = 10;
    public int Fps { get; init; } = 40;
    public int Direction { get; init; }
}
public sealed record EasyEffectParameters : EffectParameters
{
    public EasyEffect Effect { get; init; } = EasyEffect.Rainbow;
    public int LedCount { get; init; } = 100;
}
public sealed record SpaceEffectParameters : EffectParameters
{
    public SpaceEffect Effect { get; init; } = SpaceEffect.Rainbow;
    public int Width { get; init; } = 100;
    public int Height { get; init; } = 100;
}
public sealed record ChannelConfiguration
{
    public required DeviceKey Device { get; init; }
    public required int ChannelIndex { get; init; }
    public bool Enabled { get; init; } = true;
    public int Length { get; init; }
    public string ColorOrder { get; init; } = "RGB";
    public RgbGain Gain { get; init; } = RgbGain.Identity;
    public IReadOnlyList<LedPoint> Points { get; init; } = [];
}
public sealed record TemperatureInput(string SensorKey, double Celsius, DateTimeOffset CapturedAt, bool IsValid = true);
public sealed record TemperatureBinding(string SensorKey, int Minimum = 45, int Maximum = 70, int StaleAfterMilliseconds = 5000)
{
    public RgbColor LowColor { get; init; } = new(20, 255, 212);
    public RgbColor NormalColor { get; init; } = new(255, 206, 10);
    public RgbColor HighColor { get; init; } = new(255, 0, 0);
    public bool SleepOnStale { get; init; }
}
// A draft can select StatusDisplay before a sensor is available. A submission needs both values.
public sealed record TemperatureSource(TemperatureBinding Binding, TemperatureInput Initial);
public sealed record DeviceLighting(EasyEffectParameters Parameters);
public sealed record GlobalLighting(EasyEffectParameters Parameters, TemperatureSource? Temperature = null);
public sealed record SpatialLighting(SpaceEffectParameters Parameters);
public union LightingMode(DeviceLighting, GlobalLighting, SpatialLighting);

public sealed record LightingRequest
{
    public IReadOnlyList<DeviceKey> DeviceKeys { get; init; } = [];
    public LightingMode Effect { get; init; } = new GlobalLighting(new());
    public IReadOnlyList<ChannelConfiguration> Channels { get; init; } = [];
    public bool GpuPerformanceMode { get; init; }
    public long? ExpectedGeneration { get; init; }

    // Mode is a projection for the v1 profile and legacy adapters, never a second input.
    public CalculationMode Mode => Effect switch
    {
        DeviceLighting => CalculationMode.DeviceCalc,
        GlobalLighting => CalculationMode.EasyCalc,
        SpatialLighting => CalculationMode.SpaceCalc,
        null => throw new ArgumentException("请指定灯效模式。")
    };

    public EffectParameters Parameters => Effect switch
    {
        DeviceLighting device => device.Parameters,
        GlobalLighting global => global.Parameters,
        SpatialLighting spatial => spatial.Parameters,
        null => throw new ArgumentException("请指定灯效模式。")
    };

    public bool UsesTemperature => Effect is GlobalLighting { Parameters.Effect: EasyEffect.StatusDisplay };
    public TemperatureSource? Temperature => Effect is GlobalLighting global ? global.Temperature : null;

    public LightingRequest WithTemperature(TemperatureBinding binding, TemperatureInput initial) =>
        Effect is GlobalLighting { Parameters.Effect: EasyEffect.StatusDisplay } global
            ? this with { Effect = global with { Temperature = new(binding, initial) } }
            : throw new LightingInputException(LightingIssue.TemperatureSource, "仅全局状态显示可绑定温度。");
}
// Keep the diagnostic for logs. Callers can give a specific remedy without parsing SDK text.
public enum LightingIssue
{
    None, ChooseDevice, DeviceUnavailable, InUse, Chroma, UnsupportedEffect, LedCount, Layout,
    TemperatureSource, TemperatureRange, EffectSettings
}

public sealed class LightingInputException(LightingIssue issue, string diagnostic) : ArgumentException(diagnostic)
{
    public LightingIssue Issue { get; } = issue;
}

public sealed class LightingBusyException(string owner) : InvalidOperationException($"{owner} 正在使用灯效设备。")
{
    public string Owner { get; } = owner;
}

public closed record LightingApplyResult(string Diagnostic)
{
    public sealed record Rejected(string Diagnostic, LightingIssue Issue = LightingIssue.None) : LightingApplyResult(Diagnostic);
    public sealed record Failed(string Diagnostic) : LightingApplyResult(Diagnostic);
    public sealed record SubmittedUnverified(string Diagnostic) : LightingApplyResult(Diagnostic);
    public sealed record VerifiedByReadback(string Diagnostic) : LightingApplyResult(Diagnostic);
    public sealed record Simulated(string Diagnostic) : LightingApplyResult(Diagnostic);

    public DateTimeOffset CompletedAtUtc { get; } = DateTimeOffset.UtcNow;
    public ApplyState State => this switch
    {
        Rejected => ApplyState.Rejected,
        Failed => ApplyState.Failed,
        SubmittedUnverified => ApplyState.SubmittedUnverified,
        VerifiedByReadback => ApplyState.VerifiedByReadback,
        Simulated => ApplyState.Simulated
    };
    public bool WasSubmitted => this is SubmittedUnverified or VerifiedByReadback or Simulated;
}
public interface ILightingBackend : IDisposable
{
    bool IsSimulated { get; }
    IReadOnlyList<LightingDevice> Initialize(long generation);
    IReadOnlyList<LightingDevice> Initialize(long generation, bool queryIdentity) => Initialize(generation);
    void Apply(LightingRequest request);
    void SetGpuPerformanceMode(bool enabled) => throw new NotSupportedException("当前灯效后端不支持切换显卡性能模式。");
    void SetTemperature(TemperatureInput input, TemperatureBinding binding);
    void SetOwnership(DeviceKey device, DeviceOwnership ownership);
    void Stop();
}
