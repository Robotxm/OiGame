using System.Text.Json;
using OiGame.Lighting;

namespace OiGame.App;

// The editing scope is independent of the saved scene and its restore-on-launch setting.
internal sealed class LightingSelection
{
    private HashSet<DeviceKey>? remembered;
    private static string FilePath(string directory) => Path.Combine(directory, "lighting-selection.json");

    public void Load(string directory)
    {
        var path = FilePath(directory);
        if (!File.Exists(path)) return;
        var keys = JsonSerializer.Deserialize(File.ReadAllText(path), LightingJsonContext.Default.DeviceKeys);
        if (keys == null || keys.Any(k => !Enum.IsDefined(k.Family) || string.IsNullOrWhiteSpace(k.DeviceId)))
            throw new JsonException("灯效设备选择记录无效。");
        remembered = keys;
    }

    // No preference yet means all available devices. An explicitly empty set means none.
    public bool Includes(DeviceKey key) => remembered == null || remembered.Contains(key);
    public HashSet<DeviceKey> Restore(IEnumerable<DeviceKey> available) => available.Where(Includes).ToHashSet();

    public void Save(string directory, IReadOnlySet<DeviceKey> available, IReadOnlySet<DeviceKey> selected)
    {
        // Leave disconnected devices and temporarily unavailable channels untouched.
        remembered ??= [];
        remembered.ExceptWith(available);
        remembered.UnionWith(selected.Where(available.Contains));
        Directory.CreateDirectory(directory);
        var path = FilePath(directory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(remembered, LightingJsonContext.Default.DeviceKeys));
        File.Move(temporary, path, true);
    }
}
