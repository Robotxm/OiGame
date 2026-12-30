using OiGame.App;
using OiGame.Monitoring;

internal static class MonitoringHistoryChecks
{
    public static void Run(Action<bool, string> check)
    {
        var history = new MonitoringHistory();
        var time = DateTimeOffset.UtcNow;
        SensorSample Reading(string key, double value, SampleQuality quality = SampleQuality.Valid) =>
            new("test", key, key, "", "", "", value, key.EndsWith(".temperature") ? "degC" : "percent", value, quality, time);
        MonitoringSnapshot Snapshot(params SensorSample[] sensors) =>
            new(time, "test", true, HardwareInventory.Empty, sensors);
        var sample = Snapshot(Reading("cpu.temperature", 55), Reading("gpu.temperature", 64),
            Reading("memory.usage", 43), Reading("cpu.usage", 0));
        history.TryAdd(sample);
        check(history.Metrics.Select(m => m.Unit).SequenceEqual(["°C", "°C", "%", "%"]),
            "Four monitoring cards use the correct chart units");
        check(history.Metrics.Select(m => m.Samples.Single()).SequenceEqual([55d, 64d, 43d, 0d]),
            "All charts record in parallel and preserve zero usage");
        history.SelectedIndex = 1;
        history.TryAdd(Snapshot(Reading("cpu.temperature", 105), Reading("memory.usage", 33, SampleQuality.UnknownUnit)));
        check(history.Metrics.Select(m => m.Samples.Last()).SequenceEqual([105d, null, null, null]),
            "Missing and invalid readings leave aligned gaps without clipping high temperature");
        check(!history.TryAdd(sample.AsStale()) && !history.TryAdd(Snapshot()) && history.Metrics.All(m => m.Samples.Count == 2),
            "Stale and empty snapshots do not duplicate historical data");
        for (var i = 0; i < 91; i++) history.TryAdd(Snapshot(Reading("cpu.usage", i)));
        check(history.Metrics.All(m => m.Samples.Count == 90) && history.Metrics[3].Samples is [1, .., 90],
            "Every metric keeps only the most recent 90 samples regardless of selection");
        history.Clear();
        check(history.Metrics.All(m => m.Samples.Count == 0), "Reconnect clears all chart samples");
    }
}
