using System.Text.Json;
using System.Text.Json.Serialization;
using OiGame.Lighting;

namespace OiGame.App;

[JsonSerializable(typeof(LightingPreferences))]
[JsonSerializable(typeof(HashSet<DeviceKey>), TypeInfoPropertyName = "DeviceKeys")]
internal sealed partial class LightingJsonContext : JsonSerializerContext;

// Local hardware preferences must survive scene imports and SDK replacement.
internal sealed record LightingPreferences
{
    public bool LoadDramLighting { get; init; } = true;
    public bool GpuPerformanceMode { get; init; }
    public bool ConflictTipShown { get; init; }

    public bool Allows(DeviceFamily family) => family != DeviceFamily.DRAM || LoadDramLighting;

    public DeviceFamily[] EnabledFamilies() => Enum.GetValues<DeviceFamily>().Where(Allows).ToArray();

    private static string FilePath(string directory) => Path.Combine(directory, "lighting-preferences.json");

    public static LightingPreferences Load(string directory)
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(FilePath(directory)), LightingJsonContext.Default.LightingPreferences)
                ?? throw new JsonException("灯效设置无效。");
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = FilePath(directory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, LightingJsonContext.Default.LightingPreferences));
        File.Move(temporary, path, true);
    }
}
