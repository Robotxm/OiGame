using System.Text.Json;
using System.Text.Json.Serialization;

namespace OiGame.App;

[JsonConverter(typeof(JsonStringEnumConverter<AppTheme>))]
internal enum AppTheme { System, Light, Dark }

[JsonSerializable(typeof(AppearancePreferences))]
internal sealed partial class AppearanceJsonContext : JsonSerializerContext;

// Window preferences belong to the local user and stay outside exported hardware profiles.
internal sealed record AppearancePreferences(AppTheme Theme = AppTheme.System,
    bool MinimizeToTrayOnClose = true, bool MinimizeToTrayOnAutoStart = true)
{
    private static string FilePath(string directory) => Path.Combine(directory, "appearance.json");

    public static AppearancePreferences Load(string directory)
    {
        try
        {
            var settings = JsonSerializer.Deserialize(File.ReadAllText(FilePath(directory)), AppearanceJsonContext.Default.AppearancePreferences);
            return settings != null && Enum.IsDefined(settings.Theme) ? settings : new();
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
        catch (JsonException) { return new(); }
    }

    public void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = FilePath(directory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, AppearanceJsonContext.Default.AppearancePreferences));
        File.Move(temporary, path, overwrite: true);
    }
}
