using System.Collections.ObjectModel;
using System.Xml;
using System.Xml.Linq;

namespace OiGame.Monitoring;

public static class InventoryParser
{
    public static HardwareInventory Parse(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            // Hardware reports may include a DOCTYPE and internal character entities.
            // Allow these without resolving external DTDs/files/URLs or unbounded expansion.
            DtdProcessing = DtdProcessing.Parse,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024 * 1024,
            MaxCharactersInDocument = 16 * 1024 * 1024
        });
        var root = XDocument.Load(reader).Descendants("COMPUTER").FirstOrDefault()
            ?? throw new FormatException("硬件 XML 缺少 COMPUTER 节点。");
        var devices = new List<DeviceIdentity>();
        Add(HardwareKind.Computer, "computer:0", 0, Property(root, "Computer Brand Name") ?? "Computer", root);
        var tree = root.Element("SubNodes");
        var cpu = tree?.Element("CPU")?.Elements("SubNode").FirstOrDefault();
        if (cpu != null) Add(HardwareKind.Cpu, "cpu:0", 0, Name(cpu), cpu);
        var memory = tree?.Element("MEMORY");
        if (memory != null)
        {
            Add(HardwareKind.Memory, "memory:0", 0, "系统内存", memory);
            var moduleIndex = 0;
            foreach (var module in memory.Elements("SubNode"))
                Add(HardwareKind.Memory, $"dimm:{moduleIndex}", moduleIndex++, Name(module), module);
        }
        var board = tree?.Element("MOBO");
        if (board != null)
        {
            var mainboard = board.Descendants("SubNode").FirstOrDefault(n => Name(n).Equals("Mainboard", StringComparison.OrdinalIgnoreCase));
            var properties = Properties(board, true);
            devices.Add(new DeviceIdentity(HardwareKind.Mainboard, "mainboard:0", 0,
                Property(mainboard, "Mainboard Name") ?? "主板", "", properties));
        }
        var gpuIndex = 0;
        foreach (var gpu in tree?.Element("VIDEO")?.Elements("SubNode") ?? [])
        {
            var index = gpuIndex++;
            var name = Property(gpu, "Video Chipset");
            if (!string.IsNullOrWhiteSpace(name))
                Add(HardwareKind.Gpu, $"gpu:{index}", index, name, gpu, Property(gpu, "Hardware ID") ?? "");
        }
        var diskIndex = 1;
        foreach (var disk in tree?.Element("DRIVES")?.Elements("SubNode").SelectMany(x => x.Elements("SubNode")) ?? [])
        {
            var name = Property(disk, "Drive Model") ?? Property(disk, "Device Description");
            if (!string.IsNullOrWhiteSpace(name)) Add(HardwareKind.Disk, $"disk:{diskIndex}", diskIndex++, name, disk);
        }
        var monitorIndex = 1;
        foreach (var monitor in tree?.Element("MONITOR")?.Elements("SubNode") ?? [])
            Add(HardwareKind.Monitor, $"monitor:{monitorIndex}", monitorIndex++,
                Property(monitor, "Monitor Name") ?? Name(monitor), monitor, Property(monitor, "Monitor Hardware ID") ?? "");
        // Only presentation ordering changes. OriginalIndex and SourceId stay bound to XML order.
        return new HardwareInventory(Array.AsReadOnly(devices.OrderBy(d => d.Kind)
            .ThenBy(d => d.Kind == HardwareKind.Gpu && d.Properties.GetValueOrDefault("GPU Type") == "Discrete" ? 0 : 1).ToArray()));

        void Add(HardwareKind kind, string id, int index, string name, XElement node, string hardwareId = "") =>
            devices.Add(new DeviceIdentity(kind, id, index, name, hardwareId, Properties(node)));
    }

    private static string Name(XElement e) => e.Element("NodeName")?.Value ?? "";
    public static string? Property(XElement? e, string key) => e?.Elements("Property")
        .FirstOrDefault(p => p.Element("Entry")?.Value.Contains(key, StringComparison.OrdinalIgnoreCase) == true)?.Element("Description")?.Value;
    private static IReadOnlyDictionary<string, string> Properties(XElement e, bool recursive = false)
    {
        Dictionary<string, string> dict = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var p in recursive ? e.Descendants("Property") : e.Elements("Property"))
        {
            var key = p.Element("Entry")?.Value;
            if (!string.IsNullOrWhiteSpace(key)) dict[key] = p.Element("Description")?.Value ?? "";
        }
        return new ReadOnlyDictionary<string, string>(dict);
    }
}
