using LibreHardwareMonitor.Hardware;
using static LibreHardwareMonitor.Hardware.SensorType;

namespace OiGame.Monitoring;

internal sealed record LibreReading(SensorType Type, int Index, string Name, double? Value);
internal sealed record LibreGroup(HardwareType Kind, string Id, string Name, LibreReading[] Sensors,
    DateTimeOffset? ObservedAtUtc = null)
{
    public LibreReading? Find(SensorType type, params string[] names)
    {
        foreach (var name in names)
        {
            var reading = Sensors.FirstOrDefault(s => s.Type == type && s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (reading != null) return reading;
        }
        return null;
    }
}

internal sealed class LibreSensorMapper
{
    private readonly Dictionary<(string Id, string Metric), double> maxima = [];
    public void Reset() => maxima.Clear();

    // LHM calls its binary capacities Data (GiB) and SmallData (MiB).
    private static string Unit(SensorType type) => type switch
    {
        Temperature => "°C", Load or Control or Level => "%", Clock => "MHz", Frequency => "Hz",
        Fan => "RPM", Power => "W", Voltage => "V", Current => "A", Data => "GiB",
        SmallData => "MiB", Throughput => "B/s", Timing => "ns", SensorType.TimeSpan => "s",
        Energy => "mWh", Noise => "dBA", Flow => "L/h", Conductivity => "µS/cm", _ => ""
    };

    private static int Order(LibreGroup group) => group.Kind switch
    {
        HardwareType.Cpu => 0,
        HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel =>
            group.Find(Temperature, "GPU Core")?.Value is null ? 3 : group.Kind == HardwareType.GpuIntel ? 2 : 1,
        HardwareType.Memory when group.Id == "memory:0" => 4,
        HardwareType.Memory => 5,
        _ => 6
    };

    public MonitoringSnapshot Map(HardwareInventory inventory, IReadOnlyList<LibreGroup> groups,
        DateTimeOffset time, bool withDriver)
    {
        var samples = new List<SensorSample>();
        int rawCount = 0;
        foreach (var group in groups.OrderBy(Order))
        {
            rawCount += group.Sensors.Length;
            var used = new HashSet<LibreReading>();
            bool unsupportedCpu = group.Kind == HardwareType.Cpu && !withDriver;
            void Add(string metric, string title, LibreReading? reading, string unit, bool unsupported = false)
            {
                if (reading != null) used.Add(reading);
                var rawUnit = reading == null ? "" : Unit(reading.Type);
                var result = unsupported ? ((double?)null, SampleQuality.Unsupported)
                    : reading?.Value == null ? (null, SampleQuality.Missing)
                    : SensorUnits.Convert(reading.Value, rawUnit, unit);
                Store(metric, title, reading?.Name ?? "", rawUnit, reading?.Value, unit, result.Item1, result.Item2);
            }
            void Derived(string metric, string title, string formula, string unit, double? number)
            {
                Store(metric, title, formula, "", null, unit, number,
                    number.HasValue ? SampleQuality.Valid : SampleQuality.Missing, true);
            }
            void Store(string metric, string title, string rawName, string rawUnit, double? raw,
                string unit, double? value, SampleQuality quality, bool derived = false)
            {
                var key = (group.Id, metric);
                if (quality == SampleQuality.Valid && value.HasValue)
                    maxima[key] = Math.Max(maxima.GetValueOrDefault(key, double.MinValue), value.Value);
                samples.Add(new(group.Id, metric, title, group.Name, rawName, rawUnit, raw, unit, value,
                    quality, group.ObservedAtUtc ?? time, maxima.TryGetValue(key, out var max) ? max : null, IsDerived: derived));
            }
            LibreReading? Find(SensorType type, params string[] names) => group.Find(type, names);
            switch (group.Kind)
            {
                case HardwareType.Cpu:
                    var package = Find(Temperature, "CPU Package", "Core (Tctl/Tdie)", "Core (Tdie)", "Core (Tctl)");
                    if (package?.Value == null) package = Find(Temperature, "Core Max") ?? package;
                    Add("cpu.temperature", "CPU 温度", package, "degC", unsupportedCpu);
                    Add("cpu.usage", "CPU 使用率", Find(Load, "CPU Total"), "percent");
                    Add("cpu.clock", "CPU 频率", Find(Clock, "Cores (Average)", "P-Core #1", "CPU Core #1", "Core #1", "Core #0"), "MHz", unsupportedCpu);
                    Add("cpu.voltage", "CPU 电压", Find(Voltage, "CPU Core", "Core (SVI2 TFN)"), "V", unsupportedCpu);
                    var watts = Find(Power, "CPU Package", "Package");
                    Add("cpu.power", "CPU 封装功耗", watts, "W", unsupportedCpu || watts?.Value == 0 && package?.Value == null);
                    break;

                case HardwareType.Memory when group.Id == "memory:0":
                    Add("memory.used", "已用内存", Find(Data, "Memory Used"), "byte");
                    var occupied = samples[^1].Value;
                    Add("memory.available", "可用内存", Find(Data, "Memory Available"), "byte");
                    var total = occupied + samples[^1].Value;
                    if (total.HasValue && !double.IsFinite(total.Value)) total = null;
                    Derived("memory.total", "内存总量（计算）", "used + available", "byte", total);
                    var load = Find(Load, "Memory");
                    if (load?.Value is >= 0 and <= 100 || total is not > 0)
                        Add("memory.usage", "内存使用率", load, "percent");
                    else
                        Derived("memory.usage", "内存使用率（计算）", "used / total × 100", "percent", occupied / total * 100);
                    break;

                case HardwareType.Memory when group.Id.StartsWith("dimm:", StringComparison.Ordinal):
                    var temp = group.Sensors.FirstOrDefault(s => s.Type == Temperature && s.Name.StartsWith("DIMM #", StringComparison.Ordinal));
                    Add("memory.temperature", (temp?.Name ?? group.Name) + " 温度", temp, "degC");
                    Add("memory.voltage", "内存电压", Find(Voltage, "VDD", "DRAM Voltage"), "V");
                    Add("memory.clock", "内存时钟", Find(Clock, "Memory Clock"), "MHz");
                    break;

                case HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel:
                    Add("gpu.temperature", "GPU 温度", Find(Temperature, "GPU Core"), "degC");
                    Add("gpu.usage", "GPU 使用率", Find(Load, "GPU Core"), "percent");
                    Add("gpu.clock", "GPU 频率", Find(Clock, "GPU Core"), "MHz");
                    Add("gpu.voltage", "GPU 电压", Find(Voltage, "GPU Core Voltage", "GPU Core"), "V");
                    Add("gpu.power", "GPU 功耗", Find(Power, "GPU Package", "GPU Total", "GPU Power"), "W");
                    Add("gpu.memoryClock", "显存频率", Find(Clock, "GPU Memory"), "MHz");
                    Add("gpu.memoryTemperature", "显存温度", Find(Temperature, "GPU Memory Junction", "GPU Memory"), "degC");
                    Add("gpu.memoryUsed", "已用显存", Find(SmallData, "GPU Memory Used"), "byte");
                    var allocated = samples[^1].Value;
                    Add("gpu.memoryTotal", "显存总量", Find(SmallData, "GPU Memory Total"), "byte");
                    var capacity = samples[^1].Value;
                    // AMD's identically named load can mean memory activity, not allocation.
                    if (allocated >= 0 && capacity > 0 && allocated <= capacity)
                        Derived("gpu.memoryUsage", "显存使用率（计算）", "used / total × 100", "percent", allocated / capacity * 100);
                    else
                        Add("gpu.memoryUsage", "显存使用率", group.Kind == HardwareType.GpuNvidia ? Find(Load, "GPU Memory") : null, "percent");
                    foreach (var fan in group.Sensors.Where(s => s.Type == Fan))
                        Add($"gpu.fan.{fan.Index}", fan.Name, fan, "rpm");
                    break;

                case HardwareType.SuperIO or HardwareType.Motherboard or HardwareType.EmbeddedController:
                    // Numbered board channels and water inputs have no known physical location.
                    if (Find(Temperature, "Motherboard", "Mainboard", "System") is { } board)
                        Add("mainboard.temperature", "主板温度", board, "degC");
                    foreach (var fan in group.Sensors.Where(s => s.Type == Fan))
                        Add($"mainboard.fan.{fan.Index}", fan.Name, fan, "rpm");
                    break;

                case HardwareType.Storage:
                    Add("disk.temperature", group.Name + " 温度", Find(Temperature, "Composite Temperature", "Temperature"), "degC");
                    Add("disk.life", group.Name + " 剩余寿命", Find(Level, "Life"), "percent");
                    break;

                case HardwareType.Network:
                    Add("network.download", "下载速度", Find(Throughput, "Download Speed"), "byte/s");
                    Add("network.upload", "上传速度", Find(Throughput, "Upload Speed"), "byte/s");
                    Add("network.downloadTotal", "累计下载", Find(Data, "Data Downloaded"), "byte");
                    Add("network.uploadTotal", "累计上传", Find(Data, "Data Uploaded"), "byte");
                    break;
            }

            foreach (var s in group.Sensors)
            {
                if (used.Contains(s)) continue;
                // NVIDIA's GPU Bus and GPU Memory can both be Load#3 on one card.
                var metric = $"raw.{s.Type}.{s.Index}.{s.Name}";
                string rawUnit = Unit(s.Type);
                var quality = unsupportedCpu && s.Type != Load ? SampleQuality.Unsupported :
                    s.Value == null ? SampleQuality.Missing :
                    double.IsFinite(s.Value.Value) ? SampleQuality.Valid : SampleQuality.Error;
                Store(metric, s.Name, s.Name, rawUnit, s.Value, rawUnit, quality == SampleQuality.Valid ? s.Value : null, quality);
            }
        }
        var error = samples.Any(s => s.Quality == SampleQuality.Valid && !s.Metric.StartsWith("raw.", StringComparison.Ordinal))
            ? null : "未读取到有效的硬件监控指标。";
        return new(time, "LibreHardwareMonitor", false, inventory, samples.AsReadOnly(), error, groups.Count, rawCount);
    }
}
