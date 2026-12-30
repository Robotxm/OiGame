using System.Globalization;
using System.Text.Json.Nodes;
using OiGame.Monitoring;


var passed = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception("FAIL " + name); Console.WriteLine("PASS " + name); passed++; }
using var replay = new ReplayMonitoringProvider();
replay.Initialize();
var xml = replay.ReadInventoryXml();
var json = replay.ReadSensorsJson();
var inventory = InventoryParser.Parse(xml);
var now = DateTimeOffset.UtcNow;
var mapper = new SensorMapper();
var snapshot = mapper.Map(inventory, json, now, replay.SourceName, true);
var originalGroups = RawSensorParser.Parse(json);
LibreSensorChecks.Run(Check);
await StartupReadingsChecks.RunAsync(Check);
SensorParserChecks.Run(inventory, json, now, Check);
MemoryUsageChecks.Run(Check);
MonitoringHistoryChecks.Run(Check);
MonitoringFormatterChecks.Run(Check);
SensorIndexChecks.Run(Check);
Check(typeof(LibreMonitoringProvider).Assembly.GetType("OiGame.Monitoring.ReplayMonitoringProvider") == null, "Replay provider is absent from the shipped monitoring assembly");
Check(typeof(LibreMonitoringProvider).Assembly.GetManifestResourceNames().Length == 0, "Shipped monitoring assembly contains no synthetic fixtures");
Check(snapshot.IsSynthetic && snapshot.Source.Contains("非本机"), "Replay explicitly synthetic");
Check(snapshot.Find("cpu.temperature")?.Value == 52 && snapshot.Find("cpu.usage")?.Value == 35, "Intel basic + DTS");
Check(snapshot.Find("cpu.clock")?.RatedMax == 5000 && snapshot.Find("cpu.clock")?.SessionMax == 4200, "Rated vs session maximum");
Check(snapshot.Find("memory.used")?.Value == 12884901888 && snapshot.Find("memory.total")?.Value == 17179869184, "MiB to byte conversion");
Check(snapshot.Find("memory.temperature")?.Quality == SampleQuality.Missing, "Missing DIMM is not zero");
var withoutTiming = JsonNode.Parse(json)!.AsArray();
withoutTiming.RemoveAt(3);
var partial = mapper.Map(inventory, withoutTiming.ToJsonString(), now, "test", true);
Check(partial.Find("cpu.temperature")?.Value == 52 && partial.Find("memory.clock")?.Quality == SampleQuality.Missing, "Missing timings keeps CPU");
double? RatedClock(string rating)
{
    var rated = InventoryParser.Parse(xml.Replace("5000 MHz", rating));
    return new SensorMapper().Map(rated, originalGroups, now, "test", true).Find("cpu.clock")?.RatedMax;
}
var culture = CultureInfo.CurrentCulture;
try
{
    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
    Check(mapper.Map(inventory, json, now, "test", true).Find("cpu.voltage")?.Value == 1.1, "Invariant parsing");
    Check(RatedClock("  5.25   GHz (turbo)") == 5250 && RatedClock("5.25e6 kHz") == 5250,
        "Rated clock handles invariant decimals, exponents, repeated spaces and trailing notes");
    Check(RatedClock("5,25 GHz") == null && RatedClock("5x MHz") == null && RatedClock("5.25GHz") == null,
        "A partial numeric prefix cannot substitute for a delimited CPU rating");
    Check(RatedClock("5000") == null && RatedClock("1e999 MHz") == null && RatedClock("-1 GHz") == null &&
          RatedClock("5000 MHzX") == null, "Missing units, overflow, negatives and unknown units have no rated clock");
}
finally { CultureInfo.CurrentCulture = culture; }
Check(SensorUnits.Convert(0, "RPM", "rpm") == (0d, SampleQuality.Valid), "Zero RPM valid");
Check(SensorUnits.Convert(7, "mystery", "byte").Quality == SampleQuality.UnknownUnit, "Unknown unit stays unknown");
Check(SensorUnits.Convert(-1, "W", "W").Quality == SampleQuality.Error && SensorUnits.Convert(double.NaN, "W", "W").Quality == SampleQuality.Error, "Invalid values rejected");
Check(SensorUnits.Convert(1, "MiB/s", "byte/s").Value == 1048576 && SensorUnits.Convert(8, "Mbit/s", "byte/s").Value == 1000000, "Network units preserve bits/bytes");
InventoryParserChecks.Run(xml, inventory, Check);
var gpuXml = xml.Replace("<VIDEO />", "<VIDEO>" + string.Concat(Enumerable.Range(0, 17).Select(i => $"<SubNode><Property><Entry>Video Chipset</Entry><Description>GPU {i}</Description></Property><Property><Entry>GPU Type</Entry><Description>{(i == 16 ? "Discrete" : "Integrated")}</Description></Property></SubNode>")) + "</VIDEO>");
var gpuInventory = InventoryParser.Parse(gpuXml);
Check(gpuInventory.Devices.First(d => d.Kind == HardwareKind.Gpu).OriginalIndex == 16, "GPU display sort preserves original index");
var gpuSamples = mapper.Map(gpuInventory, """[{"Name":"gpu [#16]","Temp":[{"Name":"GPU Temperature","Unit":"°C","Value":64}],"Usage":[{"Name":"GPU Core Load","Unit":"%","Value":88}],"Fan":[{"Name":"GPU Fan","Unit":"RPM","Value":0}]}]""", now, "test", true);
Check(gpuSamples.Find("gpu.temperature", "gpu:16")?.Value == 64 && gpuSamples.Find("gpu.temperature", "gpu:0")?.Value == null, "17 GPU association no fixed array");
Check(gpuSamples.Find("gpu.memoryUsage", "gpu:16")?.Quality == SampleQuality.Missing, "Core load never relabeled memory usage");
Check(gpuSamples.Find("gpu.fan.0", "gpu:16")?.Value == 0, "GPU zero fan retained");
var network = mapper.Map(inventory, """[{"Name":"network: test","Other":[{"Name":"Total UP","Unit":"B","Value":0},{"Name":"Total DL","Unit":"B","Value":10},{"Name":"Current DL rate","Unit":"B/s","Value":0},{"Name":"Current UP rate","Unit":"B/s","Value":0}]}]""", now, "test", true);
Check(network.Find("network.uploadTotal")?.Value == 0 && network.Find("network.download")?.Quality == SampleQuality.Valid, "Zero traffic interface remains visible");
var disks = mapper.Map(inventory, """[{"Name":"s.m.a.r.t.: Same Model","Temp":[{"Name":"Drive Temperature","Unit":"°C","Value":30}]},{"Name":"s.m.a.r.t.: Same Model","Temp":[{"Name":"Drive Temperature","Unit":"°C","Value":40}]}]""", now, "test", true);
Check(disks.Sensors.Where(s => s.Metric == "disk.temperature").Select(s => s.DeviceId).Distinct().Count() == 2, "Identical disk names not merged");
var stale = snapshot.AsStale();
Check(stale.Find("cpu.temperature")?.Quality == SampleQuality.Stale && snapshot.Find("cpu.temperature")?.Quality == SampleQuality.Valid, "Snapshot immutable stale copy");
var fps = new FramerateAccumulator();
fps.SetForeground(42, 1);
string Csv(double ms, int pid = 42) { var f = Enumerable.Repeat("0", 22).ToArray(); f[0] = "\"game, quoted\""; f[1] = pid.ToString(); f[8] = ms.ToString(CultureInfo.InvariantCulture); return string.Join(',', f); }
Check(fps.AddCsv(Csv(0), now) && fps.AddCsv(Csv(16.6667), now) && fps.AddCsv(Csv(33.3334), now), "Legacy 22 columns handles quoted CSV");
Check(fps.GetSample(now).FramesPerSecond == 60, "FPS derived at 60Hz");
Check(!fps.AddCsv(Csv(33.3334), now) && !fps.AddCsv(Csv(10), now) && !fps.AddCsv(Csv(50, 43), now), "FPS duplicate/reverse/other PID ignored");
Check(fps.GetSample(now.AddSeconds(4)).Quality == SampleQuality.Stale, "FPS expires after no frames");
fps.SetForeground(42, 2);
Check(fps.GetSample(now).Quality == SampleQuality.Missing, "HWND change resets FPS");
var notebook = new NotebookFake();
Check(NotebookSampler.Sample(notebook, NotebookFields.None, now).Count == 0 && notebook.Reads.Count == 0 && notebook.Refreshes == 0, "Notebook None does not read");
var notebookSamples = NotebookSampler.Sample(notebook, (NotebookFields)31, now);
Check(!notebook.Reads.Contains(NotebookFields.CpuUsage) && !notebook.Reads.Contains(NotebookFields.GpuUsage) && notebookSamples[0].Value == 0, "Notebook masks and zero value");
Check(MonitoringOptions.ResolveRefreshMilliseconds(3, -1) == 1000 && MonitoringOptions.ResolveRefreshMilliseconds(2, 0) == 3000, "Refresh mapping");
var provider = new BlockingProvider(xml.Replace("<Report>", "<!DOCTYPE Report [<!ELEMENT Report ANY>]><Report>"), SensorParserChecks.LowercaseKeys(json));
await using (var service = new MonitoringService(provider))
{
    var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    service.SnapshotAvailable += (_, _) => throw new Exception("subscriber exception");
    service.SnapshotAvailable += (_, _) => delivered.TrySetResult();
    await service.StartAsync();
    Check(await Task.Run(() => provider.Entered.Wait(5000)), "Sampler started on worker");
    var stopping = service.StopAsync();
    await Task.Delay(80);
    Check(!stopping.IsCompleted && provider.Shutdowns == 0, "Stop drains in-flight sample");
    provider.Release.Set();
    await stopping.WaitAsync(TimeSpan.FromSeconds(5));
    Check(provider.Shutdowns == 1 && provider.Threads.Distinct().Count() == 1, "Native lifecycle stays on one thread");
    await service.StartAsync();
    await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(service.LastSnapshot?.Find("cpu.temperature")?.Value == 52, "Restart and isolated subscribers");
    Check((await service.WaitForValidSnapshotAsync(TimeSpan.FromSeconds(2))).ValidMetricCount > 0, "Connection readiness accepts a fresh valid sample already received");
    await service.SuspendAsync();
    Check(service.State == MonitoringState.Suspended && service.LastSnapshot?.Find("cpu.temperature")?.Quality == SampleQuality.Stale, "Suspend marks data stale");
    try { await service.WaitForValidSnapshotAsync(TimeSpan.FromMilliseconds(50)); throw new Exception("Must time out"); }
    catch (TimeoutException) { Check(true, "Stale readings cannot pass a connection test"); }
    await service.ResumeAsync();
    await service.StopAsync();
}
Check(provider.Threads.Distinct().Count() == 1 && provider.Disposed, "Dispose on same worker");
var pendingProvider = new BlockingProvider(xml, json);
await using (var service = new MonitoringService(pendingProvider))
{
    await service.StartAsync();
    var ready = service.WaitForValidSnapshotAsync(TimeSpan.FromSeconds(5));
    Check(!ready.IsCompleted, "Connection readiness waits for an actual sample after Init");
    pendingProvider.Release.Set();
    Check((await ready).ValidMetricCount > 0, "First delivered valid sample completes connection test");
}
var emptyProvider = new BlockingProvider(xml, "[]");
emptyProvider.Release.Set();
await using (var service = new MonitoringService(emptyProvider))
{
    await service.StartAsync();
    try { await service.WaitForValidSnapshotAsync(TimeSpan.FromMilliseconds(100)); throw new Exception("Must time out"); }
    catch (TimeoutException) { Check(true, "SDK Init success with empty data cannot pass the connection test"); }
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    try { await service.WaitForValidSnapshotAsync(TimeSpan.FromSeconds(5), cancelled.Token); throw new Exception("Must cancel"); }
    catch (OperationCanceledException) { Check(true, "Connection readiness wait supports cancellation"); }
}
var failureProvider = new FailingProvider();
await using (var service = new MonitoringService(failureProvider))
{
    try { await service.StartAsync(); throw new Exception("Must fail"); } catch (InvalidOperationException) { }
    Check(service.State == MonitoringState.Faulted && failureProvider.Reads == 0 && failureProvider.Shutdowns == 1, "Init failure does not read and cleans up");
}
Console.WriteLine($"\n{passed} monitoring checks passed. No original native DLLs were loaded or called.");

sealed class NotebookFake : INotebookReadings
{
    public NotebookFields SupportedFields => (NotebookFields)127;
    public List<NotebookFields> Reads { get; } = [];
    public int Refreshes;
    public void Refresh() => Refreshes++;
    public double? Read(NotebookFields field) { Reads.Add(field); return 0; }
}
sealed class BlockingProvider(string xml, string json) : IJsonMonitoringProvider
{
    public string SourceName => "test";
    public bool IsSynthetic => true;
    public ManualResetEventSlim Entered { get; } = new();
    public ManualResetEventSlim Release { get; } = new();
    public List<int> Threads { get; } = [];
    public int Shutdowns;
    public bool Disposed;
    public void Initialize() => Threads.Add(Environment.CurrentManagedThreadId);
    public string ReadInventoryXml() { Threads.Add(Environment.CurrentManagedThreadId); return xml; }
    public string ReadSensorsJson() { Threads.Add(Environment.CurrentManagedThreadId); Entered.Set(); Release.Wait(); return json; }
    public void Shutdown() { Threads.Add(Environment.CurrentManagedThreadId); Shutdowns++; }
    public void Dispose() { Threads.Add(Environment.CurrentManagedThreadId); Disposed = true; Entered.Dispose(); Release.Dispose(); }
}
sealed class FailingProvider : IJsonMonitoringProvider
{
    public string SourceName => "failed";
    public bool IsSynthetic => true;
    public int Reads, Shutdowns;
    public void Initialize() => throw new InvalidOperationException("Init false");
    public string ReadInventoryXml() { Reads++; return ""; }
    public string ReadSensorsJson() { Reads++; return ""; }
    public void Shutdown() => Shutdowns++;
    public void Dispose() { }
}
