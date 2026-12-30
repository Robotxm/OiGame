using System.Management;
using System.Runtime.Versioning;
using LibreHardwareMonitor.Hardware;

namespace OiGame.Monitoring;

internal static class LibreInventory
{
    internal static HardwareInventory Read(SMBios bios, IList<IHardware> hardware,
        Func<IHardware, string> id, Action<string>? diagnostic, bool includeDisplays = true)
    {
        var result = new List<DeviceIdentity>();
        void Add(HardwareKind kind, string source, string? name, params (string Label, string? Value)[] details)
        {
            var properties = details.Where(p => !string.IsNullOrWhiteSpace(p.Value))
                .ToDictionary(p => p.Label, p => p.Value!.Trim());
            result.Add(new(kind, source, result.Count(d => d.Kind == kind), name ?? kind.ToString(), "", properties));
        }
        Add(HardwareKind.Computer, "computer:0", bios.System?.ProductName ?? "计算机",
            ("制造商", bios.System?.ManufacturerName), ("操作系统", Environment.OSVersion.VersionString));
        Add(HardwareKind.Mainboard, "mainboard:0", bios.Board?.ProductName ?? "主板",
            ("制造商", bios.Board?.ManufacturerName), ("BIOS", bios.Bios?.Version), ("BIOS 厂商", bios.Bios?.Vendor));
        var modules = bios.MemoryDevices?.Where(m => m.Size is > 0 and not 0xffff).ToArray() ?? [];
        Add(HardwareKind.Memory, "memory:0", "物理内存", ("内存条数量", modules.Length.ToString()),
            ("已安装容量", modules.Length > 0 ? $"{modules.Sum(m => (long)m.Size) / 1024d:0.##} GiB" : null));
        foreach (var m in modules)
            Add(HardwareKind.Memory, "slot:" + m.DeviceLocator, !string.IsNullOrWhiteSpace(m.PartNumber) ? m.PartNumber : m.DeviceLocator,
                ("插槽", m.DeviceLocator), ("厂商", m.ManufacturerName), ("容量", $"{m.Size / 1024d:0.##} GiB"),
                ("类型", m.Type.ToString()), ("配置速率", m.ConfiguredSpeed > 0 ? $"{m.ConfiguredSpeed} MT/s" : null));

        int socket = 0;
        foreach (var hw in hardware)
        {
            switch (hw.HardwareType)
            {
                case HardwareType.Cpu:
                    var processor = bios.Processors?.ElementAtOrDefault(socket++);
                    Add(HardwareKind.Cpu, id(hw), hw.Name, ("制造商", processor?.ManufacturerName),
                        ("核心数", processor?.CoreCount.ToString()), ("线程数", processor?.ThreadCount.ToString()),
                        ("插槽", processor?.SocketDesignation));
                    break;
                case HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel:
                    Add(HardwareKind.Gpu, id(hw), hw.Name, ("型号", hw.Name),
                        ("监控标识", id(hw)));
                    break;
                case HardwareType.Storage:
                    Add(HardwareKind.Disk, id(hw), hw.Name, ("设备", hw.Identifier.ToString()));
                    break;
            }
        }

        if (includeDisplays && OperatingSystem.IsWindows())
        {
            try { AddDisplays(result); }
            catch (Exception e) { diagnostic?.Invoke($"显示器信息不可用。{e.Message}"); }
        }
        return new(result.OrderBy(d => d.Kind).ToArray());
    }

    [SupportedOSPlatform("windows")]
    private static void AddDisplays(List<DeviceIdentity> result)
    {
        static string Decode(object value) => value is ushort[] chars
            ? new string(chars.TakeWhile(c => c != 0).Select(c => (char)c).ToArray()).Trim() : "";
        using var search = new ManagementObjectSearcher(@"root\wmi",
            "SELECT UserFriendlyName, ManufacturerName, ProductCodeID FROM WmiMonitorID WHERE Active = TRUE");
        search.Options.Timeout = TimeSpan.FromSeconds(2);
        using var displays = search.Get();
        int index = 0;
        foreach (ManagementObject monitor in displays)
        {
            using (monitor)
            {
                var name = Decode(monitor["UserFriendlyName"]);
                result.Add(new(HardwareKind.Monitor, $"monitor:{index}", index, name.Length > 0 ? name : $"显示器 {index + 1}",
                    "", new Dictionary<string,string> { ["厂商"] = Decode(monitor["ManufacturerName"]),
                        ["产品代码"] = Decode(monitor["ProductCodeID"]) }));
                ++index;
            }
        }
    }
}
