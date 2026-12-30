using OiGame.App;
using OiGame.Monitoring;

internal static class SensorIndexChecks
{
    public static void Run(Action<bool, string> check)
    {
        var index = new SensorIndex();
        var cpu = new SensorSample("cpu:0", "cpu.temperature", "CPU 温度", "Processor", "CPU Package",
            "°C", 37, "degC", 37, SampleQuality.Valid, DateTimeOffset.UtcNow);
        var memory = cpu with { DeviceId = "memory:0", Metric = "memory.usage", DisplayName = "内存使用率",
            RawGroup = "RAM", RawName = "derived formula", IsDerived = true };
        var load = cpu with { Metric = "cpu.usage", DisplayName = "CPU 使用率", RawName = "CPU Total" };
        SensorSample[] samples = [cpu, memory, load];
        check(index.Update(samples, "") && index.MatchCount == 3 && index.Groups.Count == 2 &&
            index.Groups[0].Matches is [0, 2], "Sensor index groups noncontiguous readings by device and raw group");
        index.Update(samples, "pAcKaGe");
        var matches = index.Groups[0].Matches;
        check(index.MatchCount == 1 && matches is [0], "Case-insensitive raw-name search");
        var next = new[] { cpu with { Value = null, Quality = SampleQuality.Missing }, memory, load };
        check(!index.Update(next, "pAcKaGe") && ReferenceEquals(matches, index.Groups[0].Matches),
            "Value or quality changes keep the sensor index and filtered row identities");
        check(index.Update([load, memory, cpu], "pAcKaGe") && index.Groups[0].Matches is [2],
            "Changing the sensor order invalidates old offsets");
        check(index.Update([load, memory, cpu with { RawName = "Tdie" }], "pAcKaGe") && index.MatchCount == 0,
            "A renamed sensor no longer matches its old raw label");
        check(index.Update(samples, "formula") && index.MatchCount == 0, "Derived formulas remain hidden from search");
        check(index.Update(samples, "使用率") && index.MatchCount == 2, "Localized reading names are searchable");
        check(index.Update(samples, "memory:0") && index.MatchCount == 1, "Device IDs are searchable");
        check(index.Update(samples, "cpu.usage") && index.Groups[0].Matches is [2], "Metric keys are searchable");
        check(index.Update([cpu, cpu with { RawGroup = "Aux" }], "") && index.Groups.Count == 2 &&
            index.MatchCount == 2, "Groups with the same device ID keep distinct raw names");
        check(index.Update([], "") && index.MatchCount == 0 && index.Groups.Count == 0, "Disconnect clears the sensor index");
    }
}
