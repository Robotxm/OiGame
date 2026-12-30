using System.Collections.ObjectModel;

namespace OiGame.Monitoring;

public enum SampleQuality { Valid, Missing, Unsupported, Stale, Error, UnknownUnit }
public enum MonitoringState { Stopped, Starting, Running, Stopping, Suspended, Faulted, Disposed }
public enum HardwareKind { Computer, Cpu, Gpu, Memory, Mainboard, Disk, Monitor, Network, Other }

public sealed record DeviceIdentity(HardwareKind Kind, string SourceId, int OriginalIndex,
    string DisplayName, string HardwareId, IReadOnlyDictionary<string, string> Properties);

public sealed record HardwareInventory(IReadOnlyList<DeviceIdentity> Devices)
{
    public static HardwareInventory Empty { get; } = new(Array.Empty<DeviceIdentity>());
}

public sealed record SensorSample(string DeviceId, string Metric, string DisplayName,
    string RawGroup, string RawName, string RawUnit, double? RawValue, string Unit,
    double? Value, SampleQuality Quality, DateTimeOffset ObservedAtUtc,
    double? SessionMax = null, double? RatedMax = null, bool IsDerived = false)
{
    public TimeSpan Age => DateTimeOffset.UtcNow - ObservedAtUtc;
}

public sealed record MonitoringSnapshot(DateTimeOffset ObservedAtUtc, string Source, bool IsSynthetic,
    HardwareInventory Inventory, IReadOnlyList<SensorSample> Sensors, string? Error = null,
    int? RawGroupCount = null, int? RawSensorCount = null)
{
    public bool IsStale { get; init; }
    public int ValidMetricCount => Sensors.Count(s => s.Quality == SampleQuality.Valid);
    public SensorSample? Find(string metric, string? deviceId = null) =>
        Sensors.FirstOrDefault(s => s.Metric == metric && (deviceId == null || s.DeviceId == deviceId));
    public MonitoringSnapshot AsStale(string? error = null) => this with
    {
        Sensors = Array.AsReadOnly(Sensors.Select(s => s.Quality == SampleQuality.Valid
            ? s with { Quality = SampleQuality.Stale } : s).ToArray()), Error = error ?? Error, IsStale = true
    };
}

public sealed record MonitoringOptions
{
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromSeconds(5);
    public void Validate()
    {
        if (Interval < TimeSpan.FromSeconds(1) || Interval > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(Interval), "采样周期须为 1–60 秒。");
        if (StaleAfter <= Interval) throw new ArgumentException("过期阈值必须大于采样周期。");
    }
    public static int ResolveRefreshMilliseconds(int type, int custom) =>
        type switch { 1 => 2000, 2 => 3000, 3 => Math.Max(1000, custom), _ => 1000 };
}

/// <summary>Called on exactly one dedicated worker by MonitoringService, including disposal.</summary>
public interface IMonitoringProvider : IDisposable
{
    string SourceName { get; }
    bool IsSynthetic { get; }
    void Initialize();
    // A provider may report cumulative readings while discovery is still in progress.
    void Initialize(Action<MonitoringSnapshot>? preview) => Initialize();
    HardwareInventory ReadInventory();
    MonitoringSnapshot ReadSnapshot(HardwareInventory inventory);
    void Shutdown();
}
