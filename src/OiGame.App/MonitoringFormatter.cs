using OiGame.Monitoring;

namespace OiGame.App;

internal static class MonitoringFormatter
{
    private const double BytesPerGiB = 1L << 30;
    private static readonly string[] ByteUnits = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
    private static readonly string[] BitRates = ["bps", "kbps", "Mbps", "Gbps", "Tbps", "Pbps", "Ebps"];

    public static bool IsNetworkSpeed(SensorSample sample) =>
        sample.Metric is "network.download" or "network.upload";

    public static string Format(SensorSample? sample, bool networkSpeedInBits = false)
    {
        if (sample is not { Quality: SampleQuality.Valid or SampleQuality.Stale, Value: double value } ||
            !double.IsFinite(value)) return "—";

        if (IsNetworkSpeed(sample))
            return networkSpeedInBits ? Scale(value * 8, 1000, BitRates) : Scale(value, 1024, ByteUnits, "/s");
        if (sample.Metric is "network.downloadTotal" or "network.uploadTotal")
            return Scale(value, 1024, ByteUnits);

        // Raw disk and PCIe readings retain LibreHardwareMonitor's units.
        var disk = sample.DeviceId.StartsWith("disk:", StringComparison.Ordinal);
        if (disk && sample.Unit == "GiB")
            return Scale(value * BytesPerGiB, 1024, ByteUnits);
        if (sample.Unit == "B/s" && (disk || sample.RawName is "GPU PCIe Rx" or "GPU PCIe Tx"))
            return Scale(value, 1024, ByteUnits, "/s");

        if (sample.Unit == "byte") return $"{value / BytesPerGiB:0.##} GiB";
        var unit = sample.Unit switch { "degC" => "°C", "percent" => "%", "rpm" => "RPM", _ => sample.Unit };
        return $"{value:0.#} {unit}";
    }

    private static string Scale(double value, int radix, string[] units, string suffix = "")
    {
        if (value < 0 || !double.IsFinite(value)) return "—";
        var index = 0;
        // Promote a value that would otherwise round to 1024.00 KiB or 1000.00 Mbps.
        while (index < units.Length - 1 && Math.Round(value, 2) >= radix)
        {
            value /= radix;
            index++;
        }
        return $"{value:F2} {units[index]}{suffix}";
    }
}
