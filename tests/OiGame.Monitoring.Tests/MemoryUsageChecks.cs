using System.Text.Json;
using OiGame.Monitoring;

internal static class MemoryUsageChecks
{
    public static void Run(Action<bool, string> check)
    {
        var time = DateTimeOffset.UtcNow;
        var mapper = new SensorMapper();
        MonitoringSnapshot Map(double? used = 19.76, double? available = 10.49, string loadUnit = "unknown", double? load = 0.123,
            bool includeLoad = true, string usedUnit = "GiB")
        {
            var readings = new List<object>();
            if (used != null) readings.Add(new { name = "Physical Memory Used", unit = usedUnit, value = used });
            if (available != null) readings.Add(new { name = "Physical Memory Available", unit = "GiB", value = available });
            if (includeLoad) readings.Add(new { name = "Physical Memory Load", unit = loadUnit, value = load });
            var json = JsonSerializer.Serialize(new[] { new { name = "system: test hardware", other = readings } });
            return mapper.Map(HardwareInventory.Empty, json, time, "unit regression", true);
        }
        var unknown = Map();
        var usage = unknown.Find("memory.usage")!;
        check(usage.Quality == SampleQuality.Valid && usage.IsDerived && Math.Abs(usage.Value!.Value - 19.76 / 30.25 * 100) < 1e-10 && usage.RawValue == null,
            "Unknown memory load unit falls back to same-sample used/available capacities with explicit provenance");
        check(unknown.Sensors.Any(s => s.Metric.StartsWith("raw.") && s.RawName == "Physical Memory Load" && s.RawValue == 0.123 && s.RawUnit == "unknown"),
            "Fallback preserves the SDK load value and unrecognized unit as a separate raw reading");
        check(Map(loadUnit: "").Find("memory.usage") is { Quality: SampleQuality.Valid, IsDerived: true }, "Blank load unit can use valid hardware capacities");
        check(Map(includeLoad: false).Find("memory.usage") is { Quality: SampleQuality.Valid, IsDerived: true }, "Missing load sensor can use valid hardware capacities");
        check(Map(loadUnit: "%", load: 42).Find("memory.usage") is { Value: 42, IsDerived: false }, "A valid native percent reading takes priority over calculation");
        check(Map(used: null).Find("memory.usage") is { Quality: SampleQuality.UnknownUnit, IsDerived: false }, "Missing capacity does not invent a memory percentage");
        check(Map(usedUnit: "unknown").Find("memory.usage") is { Quality: SampleQuality.UnknownUnit, IsDerived: false }, "Unknown capacity units prevent percentage calculation");
        check(Map(used: 0, available: 0).Find("memory.usage") is { Quality: SampleQuality.UnknownUnit, IsDerived: false }, "Zero total capacity never divides by zero");
        check(Map(used: 0).Find("memory.usage") is { Value: 0, Quality: SampleQuality.Valid, IsDerived: true }, "Zero used memory is a valid calculated zero percent");
        check(Map(available: 0).Find("memory.usage") is { Value: 100, Quality: SampleQuality.Valid, IsDerived: true, SessionMax: 100 }, "Zero available memory is 100 percent and updates session maximum");
    }
}
