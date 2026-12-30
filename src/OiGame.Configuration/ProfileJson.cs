using System.Text.Json;
using System.Text.Json.Serialization;

namespace OiGame.Configuration;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    MaxDepth = 64)]
[JsonSerializable(typeof(AppProfile))]
internal sealed partial class ProfileJsonContext : JsonSerializerContext;

public static class ProfileJson
{
    public static JsonSerializerOptions Options => ProfileJsonContext.Default.Options;

    public static AppProfile? Deserialize(string json) =>
        JsonSerializer.Deserialize(json, ProfileJsonContext.Default.AppProfile);

    public static string Serialize(AppProfile profile, bool forEditor = false)
    {
        // sourceDeviceKey is a required nullable property in the schema.
        var node = JsonSerializer.SerializeToNode(profile, ProfileJsonContext.Default.AppProfile)!;
        node["lighting"]!["temperatureEffect"]!["sourceDeviceKey"] = profile.Lighting.TemperatureEffect.SourceDeviceKey;
        // Keep the v1 format on disk. These legacy fields are no longer user settings.
        if (forEditor)
        {
            var monitoring = node["monitoring"]!.AsObject();
            monitoring.Remove("intervalMs");
            monitoring.Remove("staleAfterMs");
        }
        return node.ToJsonString(Options);
    }
}
