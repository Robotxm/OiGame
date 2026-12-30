using LibreHardwareMonitor.Hardware;
using OiGame.Monitoring;
using static LibreHardwareMonitor.Hardware.SensorType;

internal static class LibreSensorChecks
{
    public static void Run(Action<bool, string> check)
    {
        var mapper = new LibreSensorMapper();
        MonitoringSnapshot Map(bool driver, params LibreGroup[] groups) =>
            mapper.Map(HardwareInventory.Empty, groups, DateTimeOffset.UtcNow, driver);
        var cpu = new LibreGroup(HardwareType.Cpu, "cpu:0", "Intel", [
            new(Temperature, 26, "CPU Package", 55), new(Temperature, 0, "Core Max", 58),
            new(Load, 0, "CPU Total", 12), new(Clock, 1, "P-Core #1", 4900),
            new(Voltage, 0, "CPU Core", 1.3), new(Power, 0, "CPU Package", 41)]);
        var memory = new LibreGroup(HardwareType.Memory, "memory:0", "Physical", [
            new(Data, 0, "Memory Used", 12), new(Data, 1, "Memory Available", 4)]);
        var gpu = new LibreGroup(HardwareType.GpuNvidia, "gpu:discrete", "NVIDIA", [
            new(Temperature, 0, "GPU Core", 49), new(Temperature, 3, "GPU Memory Junction", 61),
            new(Load, 0, "GPU Core", 13), new(Clock, 0, "GPU Core", 1600),
            new(Load, 3, "GPU Memory", 50), new(Load, 3, "GPU Bus", 17), new(Fan, 1, "GPU Fan 1", 0),
            new(SmallData, 1, "GPU Memory Used", 4096), new(SmallData, 2, "GPU Memory Total", 16384),
            new(Load, 5, "GPU Power", 55)]);
        var s = Map(false, cpu, memory, gpu);
        check(s.Error == null && s.Source == "LibreHardwareMonitor" && !s.IsSynthetic &&
              s.Find("cpu.usage")?.Value == 12 && s.Find("gpu.temperature")?.Value == 49,
            "Driver-free monitoring keeps CPU load, GPU and valid snapshots");
        check(s.Find("cpu.temperature") is { Quality: SampleQuality.Unsupported, Value: null } &&
              s.Find("cpu.power")?.Value == null && s.Find("cpu.clock")?.Value == null,
            "Unavailable CPU data cannot drive temperature effects");
        check(s.Find("memory.used")?.Value == 12L * 1024 * 1024 * 1024 &&
              s.Find("memory.total")?.Value == 16L * 1024 * 1024 * 1024 &&
              s.Find("memory.usage") is { IsDerived: true, Value: 75 }, "Physical memory in GiB and calculated load");
        check(s.Find("gpu.memoryUsage")?.Value == 25 && s.Find("gpu.memoryUsed")?.Value == 4294967296 &&
              s.Find("gpu.memoryTemperature")?.Value == 61, "GPU memory is MiB, independent of controller activity");
        check(s.Find("gpu.fan.1")?.Value == 0 && s.Find("gpu.power")?.Value == null &&
              s.Find("gpu.usage")?.Value == 13 && s.Find("gpu.clock")?.Value == 1600,
            "Fan stop is valid and load, watts and clocks remain distinct");
        check(s.Sensors.Any(x => x.RawName == "GPU Bus" && x.Value == 17) &&
              s.Sensors.Any(x => x.RawName == "GPU Memory" && x.Value == 50), "Colliding load indices keep distinct raw values");
        s = Map(true, cpu, new(HardwareType.GpuIntel, "gpu:igpu", "Intel", [new(Load, 0, "GPU Core", 1)]), gpu,
            new(HardwareType.Memory, "virtual:0", "Virtual", [new(Load, 1, "Memory", 90)]), memory,
            new(HardwareType.Memory, "dimm:1", "DDR5", [new(Temperature, 0, "DIMM #1", 42)]),
            new(HardwareType.Memory, "dimm:3", "DDR5", [new(Temperature, 1, "High Limit", 85)]),
            new(HardwareType.SuperIO, "nct:0", "NCT", [new(Temperature, 5, "Temperature #5", 116), new(Fan, 2, "CPU Fan", 900)]),
            new(HardwareType.Storage, "disk:0", "Same disk", [new(Temperature, 0, "Composite Temperature", 41), new(Level, 20, "Life", 98)]),
            new(HardwareType.Storage, "disk:1", "Same disk", [new(Temperature, 0, "Temperature", 37)]),
            new(HardwareType.Network, "network:1", "Ethernet", [new(Throughput, 0, "Download Speed", 0)]));
        check(s.Find("cpu.temperature")?.Value == 55 && s.Find("cpu.power")?.Value == 41 &&
              s.Find("cpu.clock")?.Value == 4900 && s.Find("cpu.voltage")?.Value == 1.3, "Intel package readings use typed channels");
        check(s.Find("gpu.temperature")?.DeviceId == gpu.Id && s.Find("gpu.temperature", "gpu:igpu")?.Value == null,
            "An iGPU without a temperature does not hide the discrete GPU");
        check(s.Find("memory.usage")?.Value == 75 && s.Find("memory.temperature", "dimm:1")?.Value == 42 &&
              s.Find("memory.temperature", "dimm:3")?.Value == null, "Virtual memory and DIMM limits do not pollute live measurements");
        check(s.Find("mainboard.temperature") == null && s.Find("mainboard.fan.2")?.Value == 900,
            "Preserve board fans without guessing a numbered temperature channel");
        check(s.Find("disk.temperature", "disk:0")?.Value == 41 && s.Find("disk.life", "disk:0")?.Value == 98 &&
              s.Find("disk.temperature", "disk:1")?.Value == 37, "SMART life and temperatures stay on the correct disk");
        check(s.Find("network.download") is { Value: 0, Unit: "byte/s" }, "Idle network is zero bytes per second");
        var amd = new LibreGroup(HardwareType.Cpu, cpu.Id, "AMD", [new(Temperature, 0, "Core (Tctl/Tdie)", 46)]);
        check(Map(true, amd).Find("cpu.temperature") is { Value: 46, SessionMax: 55 }, "AMD Tctl/Tdie and session maximum");
        mapper.Reset();
        check(Map(true, amd).Find("cpu.temperature")?.SessionMax == 46, "Reopening the session clears maxima");
        check(Map(true, cpu with { Sensors = [new(Power, 0, "CPU Package", 0)] }).Error != null,
            "Isolated zero-power placeholder cannot satisfy connection readiness");
        check(Map(false).Error != null, "An empty reading does not satisfy connection readiness");
    }
}
