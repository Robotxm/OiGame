using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Gpu;
using OiGame.Sdk;

namespace OiGame.Monitoring;

public sealed class LibreMonitoringProvider(Action<string>? diagnostic = null) : IMonitoringProvider
{
    private Computer? computer;
    private readonly LibreSensorMapper mapper = new();
    private readonly HashSet<string> failures = [];
    private readonly Dictionary<IHardware, string> ids = [];
    private HashSet<string>? activeNetworks;
    private DateTime nextNetworkCheck;
    private bool withDriver;
    private bool disposed;
    public bool IsSynthetic => false;
    public string SourceName => "LibreHardwareMonitor";
    private Computer Session => computer ?? throw new InvalidOperationException("监控尚未启动。");

    public void Initialize() => Initialize(null);

    public void Initialize(Action<MonitoringSnapshot>? preview)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (computer != null) return;
        computer = new Computer();
        // Open before enabling categories. A failed optional probe cannot prevent
        // the remaining categories from being initialized or closed.
        computer.Open();
        var discovered = new HashSet<IHardware>(ReferenceEqualityComparer.Instance);
        var groups = new List<LibreGroup>();
        // Provisional readings must not alter the regular poll's session maxima.
        var previewMapper = new LibreSensorMapper();
        Enable("PawnIO", () => withDriver = PawnIoDriver.IsInstalled());
        Enable("CPU", () => computer.IsCpuEnabled = true);
        Enable("显卡", () => computer.IsGpuEnabled = true);
        Enable("内存", () => computer.IsMemoryEnabled = true);
        if (withDriver) Enable("主板", () => computer.IsMotherboardEnabled = true);
        Enable("硬盘", () => computer.IsStorageEnabled = true);
        Enable("网络", () => computer.IsNetworkEnabled = true);
        diagnostic?.Invoke($"LibreHardwareMonitor 已初始化，PawnIO 已安装={withDriver}。");

        void Enable(string name, Action enable)
        {
            try { enable(); }
            catch (Exception ex) { diagnostic?.Invoke($"{name} 初始化失败，已跳过。{ex.Message}"); return; }
            if (preview == null) return;
            try
            {
                // Cumulative batches can safely be coalesced when the UI is busy.
                // Leave the WMI display query to ReadInventory.
                var hardware = computer.Hardware;
                var before = groups.Count;
                ReadGroups(hardware, groups, discovered);
                if (groups.Count == before) return;
                var inventory = LibreInventory.Read(computer.SMBios, hardware, DeviceId, diagnostic, includeDisplays: false);
                preview(previewMapper.Map(inventory, groups, DateTimeOffset.UtcNow, withDriver));
            }
            catch (Exception ex) { diagnostic?.Invoke(ex.ToString()); }
        }
    }

    public HardwareInventory ReadInventory()
    {
        var session = Session;
        return LibreInventory.Read(session.SMBios, session.Hardware, DeviceId, diagnostic);
    }

    private string DeviceId(IHardware device)
    {
        if (ids.TryGetValue(device, out var id)) return id;
        var path = device.Identifier.ToString();
        var index = path[(path.LastIndexOf('/') + 1)..];
        // GPU enumeration order can change. Keep existing CPU bindings, but do
        // not silently assign legacy video indices to an unrelated adapter.
        id = device.HardwareType switch
        {
            HardwareType.Cpu => "cpu:" + index,
            HardwareType.Memory when path == "/ram" => "memory:0",
            HardwareType.Memory when path == "/vram" => "virtual:0",
            HardwareType.Memory => "dimm:" + index,
            HardwareType.Motherboard => "mainboard:0",
            HardwareType.GpuNvidia or HardwareType.GpuIntel or HardwareType.GpuAmd =>
                "gpu:" + Key(device is GenericGpu gpu && !string.IsNullOrWhiteSpace(gpu.DeviceId)
                    ? gpu.DeviceId : path + "/" + device.Name),
            HardwareType.Network => "network:" + Key(path),
            HardwareType.Storage => "disk:" + path.Trim('/').Replace('/', ':'),
            _ => path.Trim('/').Replace('/', ':')
        };
        return ids[device] = id;
    }

    private static string Key(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())))[..16];

    public MonitoringSnapshot ReadSnapshot(HardwareInventory inventory)
    {
        var groups = new List<LibreGroup>();
        ReadGroups(Session.Hardware, groups);
        return mapper.Map(inventory, groups, DateTimeOffset.UtcNow, withDriver);
    }

    private void ReadGroups(IList<IHardware> hardware, List<LibreGroup> groups, HashSet<IHardware>? discovered = null)
    {
        if (Session.IsNetworkEnabled && DateTime.UtcNow >= nextNetworkCheck)
        {
            nextNetworkCheck = DateTime.UtcNow.AddSeconds(10);
            // Windows can expose hundreds of inactive tunnel and virtual interfaces.
            try
            {
                activeNetworks = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up)
                    .Select(n => new Identifier("nic", n.Id).ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            catch (NetworkInformationException) { activeNetworks = null; }
        }
        foreach (var device in hardware) Visit(device);

        void Visit(IHardware device)
        {
            if (discovered != null && !discovered.Add(device)) return;
            var path = device.Identifier.ToString();
            if (device.HardwareType == HardwareType.Network && activeNetworks?.Contains(path) == false) return;
            try
            {
                // CPU and GPU drivers often seed sensors as they open. Read empty
                // adapters and physical RAM explicitly, without a second full poll.
                if (discovered == null || path == "/ram" ||
                    (device.HardwareType is HardwareType.Cpu or HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel
                        && !device.Sensors.Any(s => s.Value is float v && float.IsFinite(v))))
                    device.Update();
                var sensors = device.Sensors.Select(s => new LibreReading(s.SensorType, s.Index, s.Name,
                    s.Value is float value && float.IsFinite(value) ? value : null)).ToArray();
                if (discovered == null || sensors.Any(s => s.Value.HasValue))
                    groups.Add(new(device.HardwareType, DeviceId(device), device.Name, sensors,
                        discovered == null ? null : DateTimeOffset.UtcNow));
                failures.Remove(path);
            }
            catch (Exception ex)
            {
                if (failures.Add(path)) diagnostic?.Invoke($"{device.HardwareType} 读取失败。{ex.Message}");
            }
            foreach (var child in device.SubHardware) Visit(child);
        }
    }

    public void Shutdown()
    {
        var session = computer;
        computer = null;
        mapper.Reset();
        ids.Clear();
        failures.Clear();
        activeNetworks = null;
        nextNetworkCheck = default;
        withDriver = false;
        session?.Close();
    }

    public void Dispose()
    {
        disposed = true;
        Shutdown();
    }
}
