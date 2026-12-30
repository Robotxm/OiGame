using OiGame.Monitoring;

namespace OiGame.App;

internal sealed class MonitoringHistory
{
    public const int Capacity = 90;

    internal sealed class Metric(string key, string title, string unit)
    {
        public string Key => key;
        public string Title => title;
        public string Unit => unit;
        public List<double?> Samples { get; } = new(Capacity);
    }

    public IReadOnlyList<Metric> Metrics { get; } = (Metric[])
    [
        new("cpu.temperature", "CPU 温度", "°C"),
        new("gpu.temperature", "GPU 温度", "°C"),
        new("memory.usage", "内存使用率", "%"),
        new("cpu.usage", "CPU 使用率", "%")
    ];

    public int SelectedIndex { get; set; }
    public string Filter { get; set; } = "";
    public bool NetworkSpeedInBits { get; set; }

    public bool TryAdd(MonitoringSnapshot snapshot)
    {
        if (snapshot.IsStale || snapshot.ValidMetricCount == 0) return false;
        foreach (var metric in Metrics)
        {
            var samples = metric.Samples;
            if (samples.Count == Capacity) samples.RemoveAt(0);
            // Keep gaps aligned across series, including while a different page is open.
            samples.Add(snapshot.Find(metric.Key) is { Quality: SampleQuality.Valid } s ? s.Value : null);
        }
        return true;
    }

    public void Clear()
    {
        foreach (var metric in Metrics) metric.Samples.Clear();
    }
}
