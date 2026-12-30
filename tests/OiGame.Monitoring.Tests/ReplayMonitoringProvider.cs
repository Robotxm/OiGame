using System.Reflection;

namespace OiGame.Monitoring;

// Test-only provider; never included in the application or monitoring library.
internal sealed class ReplayMonitoringProvider : IJsonMonitoringProvider
{
    private readonly string xml;
    private readonly string[] frames;
    private int frame;
    private bool initialized;
    private bool disposed;
    public string SourceName => "人工合成回放 · 非本机硬件数据";
    public bool IsSynthetic => true;
    public ReplayMonitoringProvider() : this(ReadResource("synthetic-computer.xml"), [ReadResource("synthetic-sensors.json")]) { }
    public ReplayMonitoringProvider(string inventoryXml, IEnumerable<string> sensorFrames)
    {
        xml = inventoryXml;
        frames = sensorFrames.ToArray();
        if (frames.Length == 0) throw new ArgumentException("至少需要一个回放帧。", nameof(sensorFrames));
    }
    public void Initialize() { ObjectDisposedException.ThrowIf(disposed, this); initialized = true; frame = 0; }
    public string ReadInventoryXml() { Check(); return xml; }
    public string ReadSensorsJson() { Check(); return frames[(frame++ & int.MaxValue) % frames.Length]; }
    public void Shutdown() => initialized = false;
    public void Dispose() { Shutdown(); disposed = true; }
    private void Check() { ObjectDisposedException.ThrowIf(disposed, this); if (!initialized) throw new InvalidOperationException("回放未启动。"); }
    private static string ReadResource(string file)
    {
        using var stream = typeof(ReplayMonitoringProvider).Assembly.GetManifestResourceStream("OiGame.Monitoring.Fixtures." + file)
            ?? throw new InvalidOperationException("缺少内嵌回放夹具。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
