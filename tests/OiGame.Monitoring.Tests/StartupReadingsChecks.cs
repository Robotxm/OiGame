using LibreHardwareMonitor.Hardware;
using OiGame.App;
using OiGame.Monitoring;

internal static class StartupReadingsChecks
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private sealed class Provider : IMonitoringProvider
    {
        private readonly LibreSensorMapper mapper = new();
        private readonly LibreGroup cpu = new(HardwareType.Cpu, "cpu:0", "CPU",
            [new(SensorType.Load, 0, "CPU Total", 0), new(SensorType.Temperature, 1, "CPU Package", 51)]);
        private readonly LibreGroup gpu = new(HardwareType.GpuNvidia, "gpu:0", "GPU",
            [new(SensorType.Temperature, 0, "GPU Core", 42)]);
        public string SourceName => "progressive";
        public bool IsSynthetic => true;
        public bool Fail { get; set; }
        public TaskCompletionSource EnableGpu { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Owner { get; private set; }
        public void Initialize() => Initialize(null);
        public void Initialize(Action<MonitoringSnapshot>? preview)
        {
            Owner = Environment.CurrentManagedThreadId;
            var first = cpu with { ObservedAtUtc = DateTimeOffset.UtcNow.AddMilliseconds(-250) };
            preview?.Invoke(Map(first));
            EnableGpu.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
            preview?.Invoke(Map(first, gpu));
            Finish.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
            if (Fail) throw new InvalidOperationException("Discovery failed");
        }
        private MonitoringSnapshot Map(params LibreGroup[] groups) =>
            mapper.Map(HardwareInventory.Empty, groups, DateTimeOffset.UtcNow, true) with { IsSynthetic = true };
        public HardwareInventory ReadInventory() => HardwareInventory.Empty;
        public MonitoringSnapshot ReadSnapshot(HardwareInventory inventory) => Map(cpu, gpu);
        public void Shutdown() { }
        public void Dispose() { }
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        var provider = new Provider();
        await using var service = new MonitoringService(provider);
        var history = new MonitoringHistory();
        var cpu = new TaskCompletionSource<MonitoringSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gpu = new TaskCompletionSource<MonitoringSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = 0;
        service.StartupReadingsAvailable += (_, _) => throw new Exception("Observer failed");
        service.StartupReadingsAvailable += (_, s) =>
        {
            dispatcher = Environment.CurrentManagedThreadId;
            (s.Find("gpu.temperature") == null ? cpu : gpu).TrySetResult(s);
        };
        service.SnapshotAvailable += (_, s) =>
        {
            if (history.TryAdd(s)) first.TrySetResult(history.Metrics[0].Samples.Count);
        };
        var start = service.StartAsync();
        var ready = service.WaitForValidSnapshotAsync(Timeout);
        try
        {
            var early = await cpu.Task.WaitAsync(Timeout);
            check(early.Find("cpu.usage")?.Value == 0 && early.Find("gpu.temperature") == null &&
                dispatcher != provider.Owner, "CPU preview preserves zero and runs observers off the hardware thread");
            provider.EnableGpu.SetResult();
            var next = await gpu.Task.WaitAsync(Timeout);
            check(next.Find("gpu.temperature")?.Value == 42 && next.Find("cpu.temperature") == early.Find("cpu.temperature") &&
                early.RawGroupCount == 1 && next.RawGroupCount == 2,
                "GPU preview keeps previous CPU value and observation time without mutating the first batch");
            check(!start.IsCompleted && !ready.IsCompleted && service.State == MonitoringState.Starting &&
                service.LastSnapshot == null && !first.Task.IsCompleted,
                "Provisional temperatures cannot complete connection, feed lighting or advance history");
        }
        finally { provider.EnableGpu.TrySetResult(); provider.Finish.TrySetResult(); }
        await start.WaitAsync(Timeout);
        check((await ready).Find("gpu.temperature")?.Value == 42 && await first.Task.WaitAsync(Timeout) == 1,
            "The first regular poll completes readiness and records exactly one chart point");
        await service.StopAsync();
        provider.Fail = true;
        try { await service.StartAsync(); throw new Exception("Expected initialization failure"); }
        catch (InvalidOperationException) { }
        check(service.State == MonitoringState.Faulted && service.LastSnapshot is { Error: "Discovery failed", ValidMetricCount: 0 },
            "A failed restart cannot leave provisional readings as a valid snapshot");
    }
}
