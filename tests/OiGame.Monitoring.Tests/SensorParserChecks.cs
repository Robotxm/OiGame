using System.Text.Json.Nodes;
using OiGame.Monitoring;

internal static class SensorParserChecks
{
    public static string LowercaseKeys(string json) => RewriteKeys(JsonNode.Parse(json)!, key => key.ToLowerInvariant()).ToJsonString();

    private static JsonNode RewriteKeys(JsonNode node, Func<string, string> rewrite) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(rewrite(p.Key), p.Value == null ? null : RewriteKeys(p.Value, rewrite)))),
        JsonArray array => new JsonArray(array.Select(p => p == null ? null : RewriteKeys(p, rewrite)).ToArray()),
        _ => node.DeepClone()
    };

    public static void Run(HardwareInventory inventory, string fixture, DateTimeOffset time, Action<bool, string> check)
    {
        var lowercase = LowercaseKeys(fixture);
        var groups = RawSensorParser.Parse(lowercase);
        check(groups.Count == 4 && groups.Sum(g => g.Sensors.Count) == 9 && groups[0].Name == "cpu [#0]: synthetic",
            "Native lowercase JSON keys retain all groups and readings");
        var expected = Map(fixture);
        var actual = Map(lowercase);
        check(actual.Sensors.SequenceEqual(expected.Sensors), "Lowercase wire format maps identically to PascalCase fixture, preserving names and units");
        var mixed = RewriteKeys(JsonNode.Parse(fixture)!, key => string.Concat(key.Select((c, i) => i % 2 == 0 ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)))).ToJsonString();
        check(Map(mixed).Sensors.SequenceEqual(expected.Sensors), "Mixed-case JSON keys map without changing sensor text");
        check(actual.RawGroupCount == 4 && actual.RawSensorCount == 9 && actual.ValidMetricCount == 10 && actual.Error == null,
            "Source counts exclude placeholders and distinguish derived valid metrics");

        const string allCategories = """[{"name":"custom","temp":[{"name":"T","unit":"°C","value":40}],"volt":[{"name":"V","unit":"V","value":1.1}],"fan":[{"name":"F","unit":"RPM","value":0}],"power":[{"name":"P","unit":"W","value":20}],"clock":[{"name":"C","unit":"MHz","value":4000}],"usage":[{"name":"U","unit":"%","value":35}],"other":[{"name":"O","unit":"MiB","value":123}]}]""";
        var custom = RawSensorParser.Parse(allCategories).Single();
        check(custom.Sensors.Select(s => s.Category).SequenceEqual(new[] { "Temp", "Volt", "Fan", "Power", "Clock", "Usage", "Other" }) && custom.Sensors.Single(s => s.Category == "Fan").Value == 0,
            "All seven lowercase categories normalize while zero readings remain valid");
        var unmatched = Map(allCategories);
        check(unmatched.RawSensorCount == 7 && unmatched.ValidMetricCount == 6 && unmatched.Error == null && unmatched.Sensors.Any(s => s.RawName == "T" && s.Value == 40),
            "Unmapped groups retain usable raw readings");
        var empty = Map("[]");
        check(empty.RawGroupCount == 0 && empty.RawSensorCount == 0 && empty.ValidMetricCount == 0 && empty.Error != null,
            "Empty SDK array reports no readings instead of counting Missing placeholders");
        var unrecognized = Map("""[{"name":"cpu [#0]","readings":[]}]""");
        check(unrecognized.RawGroupCount == 1 && unrecognized.RawSensorCount == 0 && unrecognized.Error != null,
            "Unrecognized group shape produces an explicit no-readings diagnostic");
        var invalid = Map("""[{"name":"cpu [#0]","usage":[{"name":"Total CPU Usage","unit":"%","value":null}]}]""");
        check(invalid.RawSensorCount == 1 && invalid.Find("cpu.usage")?.Quality == SampleQuality.Error && invalid.Error != null,
            "Recognized but invalid readings are Error with diagnostics, not Missing");
        var stale = actual.AsStale("read failed");
        check(stale.IsStale && stale.RawSensorCount == 9 && stale.RawGroupCount == 4 && stale.ValidMetricCount == 0 && !actual.IsStale,
            "Retained sample counts are explicitly stale and do not mutate prior snapshots");

        MonitoringSnapshot Map(string json) => new SensorMapper().Map(inventory, json, time, "case regression", true);
    }
}
