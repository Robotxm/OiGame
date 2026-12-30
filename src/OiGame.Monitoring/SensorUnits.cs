namespace OiGame.Monitoring;

public static class SensorUnits
{
    public static (double? Value, SampleQuality Quality) Convert(double? value, string rawUnit, string target)
        => Convert(value, rawUnit.AsSpan(), target);

    internal static (double? Value, SampleQuality Quality) Convert(double? value, ReadOnlySpan<char> rawUnit, string target)
    {
        if (value == null || !double.IsFinite(value.Value)) return (null, SampleQuality.Error);
        var unit = rawUnit.Trim();
        double? converted = target switch
        {
            "degC" => unit switch { "°C" or "℃" or "degC" or "C" => value, "°F" or "degF" => (value - 32) * 5 / 9, _ => null },
            "MHz" => unit switch { "MHz" => value, "GHz" => value * 1000, "kHz" => value / 1000, "Hz" => value / 1e6, _ => null },
            "V" => unit switch { "V" => value, "mV" => value / 1000, _ => null },
            "W" => unit switch { "W" => value, "mW" => value / 1000, "kW" => value * 1000, _ => null },
            "percent" => unit is "%" or "percent" ? value : null,
            "rpm" => unit.Equals("RPM", StringComparison.OrdinalIgnoreCase) ? value : null,
            "byte" => ByteValue(value.Value, unit),
            "byte/s" => unit.EndsWith("/s", StringComparison.Ordinal) ? ByteValue(value.Value, unit[..^2]) : null,
            _ => null
        };
        if (converted == null) return (null, SampleQuality.UnknownUnit);
        if (!double.IsFinite(converted.Value) || (target != "degC" && converted < 0) ||
            (target == "percent" && converted > 100) || (target == "degC" && converted < -273.15))
            return (null, SampleQuality.Error);
        return (converted, SampleQuality.Valid);
    }
    private static double? ByteValue(double value, ReadOnlySpan<char> unit) => unit switch
    {
        "B" or "byte" or "bytes" or "Bytes" => value,
        "KiB" => value * 1024, "MiB" => value * 1048576, "GiB" => value * 1073741824,
        "kB" or "KB" => value * 1000, "MB" => value * 1e6, "GB" or "GBytes" => value * 1e9,
        "b" or "bit" => value / 8, "kb" or "kbit" => value * 1000 / 8,
        "Mb" or "Mbit" => value * 1e6 / 8, "Gb" or "Gbit" => value * 1e9 / 8, _ => null
    };
}
