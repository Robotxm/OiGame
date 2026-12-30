using System.Globalization;
using System.Text.Json;

namespace OiGame.Monitoring;

public sealed record RawSensor(string Group, int GroupIndex, string Category, int Index, string Name, string Unit, double? Value);
public sealed record RawSensorGroup(string Name, int Index, IReadOnlyList<RawSensor> Sensors);

public static class RawSensorParser
{
    private static readonly string[] Categories = ["Temp", "Volt", "Fan", "Power", "Clock", "Usage", "Other"];
    public static IReadOnlyList<RawSensorGroup> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new FormatException("传感器 JSON 必须为数组。");
        List<RawSensorGroup> groups = [with(capacity: doc.RootElement.GetArrayLength())];
        foreach (var element in doc.RootElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) continue;
            var name = Text(element, "Name");
            var sensors = new List<RawSensor>();
            foreach (var category in Categories)
            {
                if (!TryProperty(element, category, out var list) || list.ValueKind != JsonValueKind.Array) continue;
                var index = 0;
                foreach (var sensor in list.EnumerateArray())
                {
                    if (sensor.ValueKind != JsonValueKind.Object) { index++; continue; }
                    double? value = null;
                    if (TryProperty(sensor, "Value", out var raw) && raw.ValueKind == JsonValueKind.Number &&
                        raw.TryGetDouble(out var number) && double.IsFinite(number)) value = number;
                    sensors.Add(new(name, groups.Count, category, index++, Text(sensor, "Name"), Text(sensor, "Unit"), value));
                }
            }
            groups.Add(new(name, groups.Count, sensors.AsReadOnly()));
        }
        return groups.AsReadOnly();
    }
    private static string Text(JsonElement element, string key) =>
        TryProperty(element, key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static bool TryProperty(JsonElement element, string key, out JsonElement value)
    {
        // Native JsonCpp emits lowercase keys; the recovered managed DTO uses PascalCase.
        // Match either spelling without changing hardware names, units, or category semantics.
        if (element.TryGetProperty(key, out value)) return true;
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }
        value = default;
        return false;
    }
}

/// <summary>Corrected mapping based on monitoring-spec §3–5. All original names and units are retained.</summary>
public sealed class SensorMapper
{
    private readonly Dictionary<string, double> maxima = [];
    public void ResetStatistics() => maxima.Clear();
    public MonitoringSnapshot Map(HardwareInventory inventory, string json, DateTimeOffset time, string source, bool synthetic)
        => Map(inventory, RawSensorParser.Parse(json), time, source, synthetic);

    public MonitoringSnapshot Map(HardwareInventory inventory, IReadOnlyList<RawSensorGroup> groups, DateTimeOffset time, string source, bool synthetic)
    {
        var samples = new List<SensorSample>();
        var consumed = new HashSet<RawSensor>();
        var cpu = inventory.Devices.FirstOrDefault(d => d.Kind == HardwareKind.Cpu);
        var basic = groups.FirstOrDefault(g => Has(g.Name, "cpu [#0]") &&
            !new[] { "dts", "enhanced", "c-state", "performance" }.Any(x => Has(g.Name, x)));
        if (cpu != null)
        {
            var enhanced = groups.FirstOrDefault(g => Has(g.Name, "cpu [#0]") &&
                Has(g.Name, Has(cpu.DisplayName, "intel") ? "dts" : "enhanced"));
            Add(cpu.SourceId, "cpu.temperature", "CPU 温度", First(enhanced, "Temp"), "degC");
            Add(cpu.SourceId, "cpu.usage", "CPU 使用率", Exact(basic, "Usage", "Total CPU Usage"), "percent");
            Add(cpu.SourceId, "cpu.clock", "CPU 频率", First(basic, "Clock"), "MHz", RatedCpuClock(cpu));
            Add(cpu.SourceId, "cpu.voltage", "CPU 电压", First(basic, "Volt"), "V");
            Add(cpu.SourceId, "cpu.power", "CPU 封装功耗", Exact(Has(cpu.DisplayName, "intel") ? basic : enhanced, "Power", "CPU Package Power"), "W");
        }
        var system = groups.FirstOrDefault(g => Has(g.Name, "system:"));
        var dimm = groups.FirstOrDefault(g => Has(g.Name, "dimm"));
        var timing = groups.FirstOrDefault(g => Equal(g.Name, "memory timings"));
        Add("memory:0", "memory.used", "已用内存", Exact(system, "Other", "Physical Memory Used"), "byte");
        Add("memory:0", "memory.available", "可用内存", Exact(system, "Other", "Physical Memory Available"), "byte");
        var used = samples.First(s => s.Metric == "memory.used");
        var available = samples.First(s => s.Metric == "memory.available");
        var totalMemory = used.Value + available.Value;
        if (totalMemory.HasValue && !double.IsFinite(totalMemory.Value)) totalMemory = null;
        var memoryLoad = Exact(system, "Other", "Physical Memory Load");
        // Some SDK reports supply an unrecognized unit for Physical Memory Load.
        // Derive a percentage only from validated capacities in this same sample;
        // never assume that an unknown native unit means percent or a 0..1 ratio.
        if ((memoryLoad == null || SensorUnits.Convert(memoryLoad.Value, memoryLoad.Unit, "percent").Quality != SampleQuality.Valid) &&
            used.Quality == SampleQuality.Valid && available.Quality == SampleQuality.Valid &&
            totalMemory is > 0 && double.IsFinite(totalMemory.Value))
        {
            var percentage = used.Value!.Value / totalMemory.Value * 100;
            var statKey = "memory:0/memory.usage";
            maxima[statKey] = Math.Max(maxima.GetValueOrDefault(statKey, double.MinValue), percentage);
            samples.Add(new("memory:0", "memory.usage", "内存使用率（计算）", system?.Name ?? "",
                "Physical Memory Used / (Physical Memory Used + Physical Memory Available) × 100", "", null,
                "percent", percentage, SampleQuality.Valid, time, maxima[statKey], IsDerived: true));
            // Do not consume memoryLoad: its original value/unit remains visible as a raw row.
        }
        else Add("memory:0", "memory.usage", "内存使用率", memoryLoad, "percent");
        Add("memory:0", "memory.temperature", "内存温度", First(dimm, "Temp"), "degC");
        Add("memory:0", "memory.voltage", "内存电压", Contains(dimm, "Volt", "VDD"), "V");
        Add("memory:0", "memory.clock", "内存时钟", First(timing, "Clock"), "MHz");
        samples.Add(new("memory:0", "memory.total", "内存总量（计算）", system?.Name ?? "", "used + available", "", null,
            "byte", totalMemory, totalMemory.HasValue && double.IsFinite(totalMemory.Value) ? SampleQuality.Valid : SampleQuality.Missing, time, IsDerived: true));

        foreach (var gpu in inventory.Devices.Where(d => d.Kind == HardwareKind.Gpu))
        {
            var g = groups.FirstOrDefault(g => Has(g.Name, $"gpu [#{gpu.OriginalIndex}]"));
            Add(gpu.SourceId, "gpu.temperature", "GPU 温度", Exact(g, "Temp", "GPU Temperature"), "degC");
            Add(gpu.SourceId, "gpu.usage", "GPU 使用率", Exact(g, "Usage", "GPU Core Load") ?? Exact(g, "Usage", "GPU Utilization"), "percent");
            Add(gpu.SourceId, "gpu.clock", "GPU 频率", Exact(g, "Clock", "GPU Clock"), "MHz");
            Add(gpu.SourceId, "gpu.voltage", "GPU 电压", Exact(g, "Volt", "GPU Core Voltage"), "V");
            Add(gpu.SourceId, "gpu.power", "GPU 功耗", Contains(g, "Power", "GPU Power"), "W");
            Add(gpu.SourceId, "gpu.memoryUsed", "已用显存", Exact(g, "Other", "GPU Memory Allocated"), "byte");
            Add(gpu.SourceId, "gpu.memoryClock", "显存频率", Exact(g, "Clock", "GPU Memory Clock"), "MHz");
            Add(gpu.SourceId, "gpu.memoryTemperature", "显存温度", Contains(g, "Temp", "GPU Memory"), "degC");
            // Core Load is never reused for memory utilization.
            Add(gpu.SourceId, "gpu.memoryUsage", "显存使用率", Exact(g, "Usage", "GPU Memory Usage"), "percent");
            foreach (var fan in g?.Sensors.Where(s => s.Category == "Fan") ?? [])
                Add(gpu.SourceId, $"gpu.fan.{fan.Index}", fan.Name, fan, "rpm");
        }
        var board = inventory.Devices.FirstOrDefault(d => d.Kind == HardwareKind.Mainboard);
        var boardGroups = groups.Where(g => board != null && board.DisplayName != "主板" && board.DisplayName.Length > 0 && Has(g.Name, board.DisplayName)
            && !new[] { "system:", "intel pch", "performance", "acpi", "national" }.Any(x => Has(g.Name, x))).ToArray();
        var boardTemp = boardGroups.SelectMany(g => g.Sensors).FirstOrDefault(s => s.Category == "Temp" && Has(s.Name, "motherboard"));
        Add("mainboard:0", "mainboard.temperature", "主板温度", boardTemp, "degC");
        foreach (var g in boardGroups)
        foreach (var s in g.Sensors.Where(s => s.Category == "Fan" || (s.Category == "Temp" && Has(s.Name, "vr loop1"))))
            Add("mainboard:0", $"mainboard.{s.Category}.{g.Index}.{s.Index}", s.Name, s, s.Category == "Fan" ? "rpm" : "degC");

        foreach (var g in groups.Where(g => Has(g.Name, "network:")))
        {
            var id = $"network:{g.Index}:{g.Name}";
            Add(id, "network.download", "下载速度", Exact(g, "Other", "Current DL rate"), "byte/s");
            Add(id, "network.upload", "上传速度", Exact(g, "Other", "Current UP rate"), "byte/s");
            Add(id, "network.downloadTotal", "累计下载", Exact(g, "Other", "Total DL"), "byte");
            Add(id, "network.uploadTotal", "累计上传", Exact(g, "Other", "Total UP"), "byte");
        }
        // Keep each SMART group distinct; model names alone cannot identify duplicate physical disks.
        foreach (var g in groups.Where(g => Has(g.Name, "s.m.a.r.t.:")))
        {
            var id = $"smart:{g.Index}:{g.Name}";
            Add(id, "disk.temperature", g.Name + " 温度", Contains(g, "Temp", "Drive Temperature"), "degC");
            Add(id, "disk.life", g.Name + " 剩余寿命", Contains(g, "Usage", "Drive Remaining Life"), "percent");
        }
        foreach (var s in groups.SelectMany(g => g.Sensors).Where(s => !consumed.Contains(s)))
        {
            var unit = s.Category switch { "Temp" => "degC", "Volt" => "V", "Fan" => "rpm", "Power" => "W", "Clock" => "MHz", "Usage" => "percent", _ => "" };
            Add($"raw:{s.GroupIndex}:{s.Group}", $"raw.{s.Category}.{s.Index}", s.Name, s, unit);
        }
        var rawCount = groups.Sum(g => g.Sensors.Count);
        var error = groups.Count == 0 ? "SDK 本次返回空传感器列表，尚未收到读数。"
            : rawCount == 0 ? $"收到 {groups.Count} 个传感器组，但未解析到读数；请检查返回格式或稍后重试。"
            : samples.All(s => s.Quality != SampleQuality.Valid) ? $"收到 {rawCount} 项原始读数，但没有有效指标；请检查原始数值和单位。"
            : null;
        return new(time, source, synthetic, inventory, samples.AsReadOnly(), error, groups.Count, rawCount);

        void Add(string id, string metric, string display, RawSensor? sensor, string unit, double? rated = null)
        {
            var result = sensor == null ? (Value: (double?)null, Quality: SampleQuality.Missing)
                : SensorUnits.Convert(sensor.Value, sensor.Unit, unit);
            if (sensor != null) consumed.Add(sensor);
            var statKey = id + "/" + metric;
            if (result.Quality == SampleQuality.Valid && result.Value is double v)
                maxima[statKey] = Math.Max(maxima.GetValueOrDefault(statKey, double.MinValue), v);
            samples.Add(new(id, metric, display, sensor?.Group ?? "", sensor?.Name ?? "", sensor?.Unit ?? "", sensor?.Value,
                unit, result.Value, result.Quality, time, maxima.TryGetValue(statKey, out var max) ? max : null, rated));
        }
    }
    private static double? RatedCpuClock(DeviceIdentity cpu)
    {
        var value = cpu.Properties.FirstOrDefault(p => Has(p.Key, "CPU Turbo Max") || Has(p.Key, "CPU Boost Max (Fmax)")).Value;
        // Leave the delimiter unconsumed so a malformed numeric prefix cannot pass as a rating.
        const NumberStyles format = NumberStyles.Float & ~NumberStyles.AllowTrailingWhite;
        if (value == null || !double.TryParsePartial(value, format, CultureInfo.InvariantCulture, out var number, out var consumed)
            || consumed == value.Length || value[consumed] != ' ') return null;
        var unit = value.AsSpan(consumed).TrimStart(' ');
        int end = unit.IndexOf(' ');
        return SensorUnits.Convert(number, end < 0 ? unit : unit[..end], "MHz").Value;
    }
    private static bool Has(string s, string needle) => s.Contains(needle, StringComparison.OrdinalIgnoreCase);
    private static bool Equal(string s, string needle) => s.Equals(needle, StringComparison.OrdinalIgnoreCase);
    private static RawSensor? First(RawSensorGroup? g, string category) => g?.Sensors.FirstOrDefault(s => s.Category == category);
    private static RawSensor? Exact(RawSensorGroup? g, string category, string name) => g?.Sensors.FirstOrDefault(s => s.Category == category && Equal(s.Name, name));
    private static RawSensor? Contains(RawSensorGroup? g, string category, string name) => g?.Sensors.FirstOrDefault(s => s.Category == category && Has(s.Name, name));
}
