using System.Globalization;
using LibreHardwareMonitor.Hardware;
using OiGame.App;
using OiGame.Monitoring;
using static LibreHardwareMonitor.Hardware.SensorType;
using static OiGame.App.MonitoringFormatter;

internal static class MonitoringFormatterChecks
{
    public static void Run(Action<bool, string> check)
    {
        var snapshot = new LibreSensorMapper().Map(HardwareInventory.Empty, [
            new(HardwareType.Storage, "disk:0", "SSD", [
                new(Data, 31, "Free Space", 0.25), new(Data, 32, "Total Space", 2048),
                new(Data, 21, "Data Read", 1536), new(Data, 22, "Data Written", 123.456),
                new(Throughput, 54, "Read Rate", 1048576), new(Throughput, 55, "Write Rate", 1536),
                new(Load, 30, "Used Space", 99.5)]),
            new(HardwareType.Network, "network:0", "Ethernet", [
                new(Throughput, 7, "Upload Speed", 125000000), new(Throughput, 8, "Download Speed", 125000),
                new(Data, 2, "Data Uploaded", 0.5), new(Data, 3, "Data Downloaded", 2048)]),
            new(HardwareType.GpuNvidia, "gpu:0", "GPU", [
                new(Throughput, 0, "GPU PCIe Rx", 4096), new(Throughput, 1, "GPU PCIe Tx", 0),
                new(SmallData, 1, "GPU Memory Used", 1024), new(SmallData, 0, "GPU Memory Free", 8192)]),
            new(HardwareType.Memory, "memory:0", "RAM", [new(Data, 0, "Memory Used", 16)])
        ], DateTimeOffset.UtcNow, true);
        SensorSample Reading(string raw) => snapshot.Sensors.Single(s => s.RawName == raw);
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            check(Format(Reading("Free Space")) == "256.00 MiB" && Format(Reading("Total Space")) == "2.00 TiB" &&
                  Format(Reading("Data Read")) == "1.50 TiB" && Format(Reading("Data Written")) == "123.46 GiB",
                "Disk capacity and lifetime totals scale from raw GiB");
            check(Format(Reading("Read Rate"), true) == "1.00 MiB/s" && Format(Reading("Write Rate")) == "1.50 KiB/s" &&
                  Format(Reading("GPU PCIe Rx"), true) == "4.00 KiB/s" && Format(Reading("GPU PCIe Tx")) == "0.00 B/s",
                "Disk and PCIe rates stay in bytes when network speeds use bits");
            var download = Reading("Download Speed");
            var upload = Reading("Upload Speed");
            check(Format(download) == "122.07 KiB/s" && Format(download, true) == "1.00 Mbps" &&
                  Format(upload, true) == "1.00 Gbps" && Format(upload) == "119.21 MiB/s",
                "Network rates switch between binary bytes and decimal bits using the original sample");
            check(Format(Reading("Data Uploaded"), true) == "512.00 MiB" &&
                  Format(Reading("Data Downloaded")) == "2.00 TiB" && !IsNetworkSpeed(Reading("Data Uploaded")),
                "Network totals scale from bytes and cannot toggle to bits");
            check(Format(download with { Value = 0 }, true) == "0.00 bps" &&
                  Format(download with { Value = 125 }, true) == "1.00 kbps" &&
                  Format(download with { Value = 1023 }) == "1023.00 B/s" &&
                  Format(download with { Value = 1024 }) == "1.00 KiB/s" &&
                  Format(download with { Value = 1048575 }) == "1.00 MiB/s",
                "Zero, byte and bit boundaries, and rounding across a unit boundary");
            check(Format(download with { Quality = SampleQuality.Stale }, true) == "1.00 Mbps" &&
                  Format(download with { Quality = SampleQuality.Missing, Value = null }) == "—" &&
                  Format(download with { Value = double.NaN }) == "—",
                "Stale rates retain their units and invalid samples stay unavailable");
            check(Format(Reading("Memory Used")) == "16 GiB" && Format(Reading("GPU Memory Used")) == "1 GiB" &&
                  Format(Reading("GPU Memory Free")) == "8192 MiB" && Format(Reading("Used Space")) == "99.5 %",
                "Unrelated memory and percentage readings retain their precision and units");
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }
}
