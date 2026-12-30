using System.Text.Json.Nodes;
using OiGame.App;
using OiGame.Configuration;

var count = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new Exception("FAIL: " + message);
    count++;
    Console.WriteLine("PASS " + message);
}
bool Invalid(AppProfile profile, string code) => ProfileValidator.Validate(profile).Any(x => x.Code == code);
AutoStartChecks.Run(Check);
await AutoStartChecks.CheckAccessAsync(Check);
var profile = new AppProfile();
Check(ProfileValidator.Validate(profile).Count == 0, "new defaults conform to schema");
Check(!profile.Monitoring.StartOnLaunch && profile.Lighting.RestoreOnLaunch && profile.Lighting.Devices.Count == 0,
    "new profiles default to restoring a saved scene but start without bound devices");
var diskText = ProfileJson.Serialize(profile);
var legacyMonitoring = diskText.Replace("\"provider\": \"auto\"", "\"provider\": \"hwinfo\"");
Check(legacyMonitoring != diskText && ProfileValidator.ValidateJson(legacyMonitoring).Count == 0 &&
    ProfileJson.Deserialize(legacyMonitoring)?.Monitoring.Provider == "auto", "Legacy monitoring profiles select the current provider");
Check(diskText.Contains("\"sourceDeviceKey\": null") && diskText.Contains("\"intervalMs\": 1000") &&
      diskText.Contains("\"staleAfterMs\": 5000"), "v1 disk profile retains required null and legacy fields");
var temperature = profile.Lighting.TemperatureEffect with { SourceDeviceKey = "显卡 <温度> #1" };
var bound = profile with { Lighting = profile.Lighting with { TemperatureEffect = temperature } };
Check(ProfileJson.Deserialize(ProfileJson.Serialize(bound))?.Lighting.TemperatureEffect.SourceDeviceKey == temperature.SourceDeviceKey,
    "Non-ASCII temperature source survives generated JSON round trip");
var disabled = profile with { Lighting = profile.Lighting with { RestoreOnLaunch = false } };
Check(System.Text.Json.JsonSerializer.Deserialize<AppProfile>(ProfileJson.Serialize(disabled), ProfileJson.Options)?.Lighting.RestoreOnLaunch == false,
    "explicitly disabled lighting restoration survives a profile round trip");
Check(ProfileValidator.ValidateJson(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "config.example.json"))).Count == 0, "document reference example accepted");
var editorText = ProfileJson.Serialize(profile with { Monitoring = new() { IntervalMs = 5000, StaleAfterMs = 10000 } }, forEditor: true);
Check(!editorText.Contains("intervalMs") && !editorText.Contains("staleAfterMs") &&
      ProfileValidator.ValidateJson(editorText, forEditor: true).Count == 0, "editor hides both legacy sampling fields");
var edited = System.Text.Json.JsonSerializer.Deserialize<AppProfile>(editorText, ProfileJson.Options)!;
Check(edited.Monitoring is { IntervalMs: 1000, StaleAfterMs: 5000 } && ProfileValidator.Validate(edited).Count == 0 &&
      ProfileJson.Serialize(edited).Contains("staleAfterMs"), "editor round trip writes a compatible v1 file with defaults");
Check(ProfileValidator.ValidateJson(editorText.Replace("\"provider\": \"auto\",", ""), forEditor: true)
    .Any(d => d.Code == "Required" && d.Path == "$.monitoring.provider"), "only the two hidden fields may be omitted in the editor");
var node = JsonNode.Parse(ProfileJson.Serialize(profile))!;
node["lighting"]!["easyEffect"]!["color"]![0] = 256;
Check(ProfileValidator.ValidateJson(node.ToJsonString()).Any(x => x.Code == "Range"), "RGB 256 rejected");
node = JsonNode.Parse(ProfileJson.Serialize(profile))!;
node["unknown"] = true;
Check(ProfileValidator.ValidateJson(node.ToJsonString()).Any(x => x.Code == "UnknownProperty"), "unknown field rejected");
node = JsonNode.Parse(ProfileJson.Serialize(profile))!;
node["monitoring"]!.AsObject().Remove("intervalMs");
Check(ProfileValidator.ValidateJson(node.ToJsonString()).Any(x => x.Code == "Required"), "missing required field rejected rather than defaulted");
Check(ProfileValidator.ValidateJson(ProfileJson.Serialize(profile).Replace("\"schemaVersion\": 1", "\"schemaVersion\": 1, \"schemaVersion\": 1")).Any(x => x.Code == "DuplicateProperty"), "duplicate JSON field rejected");
Check(Invalid(profile with { Monitoring = profile.Monitoring with { StaleAfterMs = 1000 } }, "StaleInterval"), "stale threshold exceeds interval");
Check(Invalid(profile with { Lighting = profile.Lighting with { EasyEffect = profile.Lighting.EasyEffect with { Brightness = double.NaN } } }, "InvalidModel"), "non-finite values rejected");
Check(Invalid(profile with { Lighting = profile.Lighting with { TemperatureEffect = new() { MinimumCelsius = 80, MaximumCelsius = 40 } } }, "TemperatureRange"), "temperature thresholds ordered");
var device = new DeviceSettings { Family = "USBLED", DeviceId = "a/../../b", Mode = "SpaceCalc", Channels = [new() { Index = 0, Length = 2, Points = [new(0, 0), new(99, 99)] }] };
var withDevice = profile with { Lighting = profile.Lighting with { Devices = [device] } };
Check(ProfileValidator.Validate(withDevice).Count == 0, "space corner coordinates and raw path-like device ID accepted safely");
Check(Invalid(profile with { Lighting = profile.Lighting with { Devices = [device, device] } }, "DuplicateIdentity"), "duplicate family and device ID blocked");
Check(Invalid(profile with { Lighting = profile.Lighting with { Devices = [device with { Mode = "DeviceCalc" }] } }, "MissingEffect"), "device mode needs own effect");
Check(Invalid(profile with { Lighting = profile.Lighting with { Devices = [device with { Channels = [device.Channels[0] with { RgbOrder = ["R", "R", "B"] }] }] } }, "RgbPermutation"), "RGB order must be a permutation");
Check(Invalid(profile with { Lighting = profile.Lighting with { Devices = [device with { Channels = [device.Channels[0] with { Points = [new(0, 0)] }] }] } }, "MissingCoordinates"), "space points cover enabled LEDs");
Check(Invalid(profile with { Lighting = profile.Lighting with { Devices = [device with { Channels = [device.Channels[0] with { Points = [new(100, 0), new(0, 0)] }] }] } }, "Range"), "point 100 rejected");
Check(Invalid(profile with { Lighting = profile.Lighting with { Devices = [device with { Channels = [device.Channels[0], device.Channels[0]] }] } }, "DuplicateChannel"), "duplicate channels blocked");
Check(ProfileValidator.Validate(withDevice, [new("USBLED", device.DeviceId, new HashSet<string> { "SpaceCalc" }, new Dictionary<int, int> { [0] = 1 })]).Any(x => x.Code == "ChannelCapability"), "current device maximum enforced");
Check(ProfileValidator.Validate(withDevice, []).Any(x => x.Code == "DeviceNotUnique"), "missing devices cannot restore");
Check(ProfileStore.DeviceStorageKey("USBLED", "GPU <测试>/1") ==
      "4d73149d77fdfada30e97dfcbf2d2cfec4cd026cb944c8148ff70abae5bf2196", "Device storage key matches the original compact JSON encoding");
var key = ProfileStore.DeviceStorageKey("USBLED", "../../../../escape");
Check(key.Length == 64 && key.All(Uri.IsHexDigit), "file key hashes raw ID");
Check(ProfileStore.DeviceStorageKey("a", "b:c") != ProfileStore.DeviceStorageKey("a:b", "c"), "structured identity hash cannot confuse separators");

var root = Path.Combine(Path.GetTempPath(), "OiGame.Configuration.Tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var editStore = new ProfileStore(Path.Combine(root, "editor"));
    var (editedProfile, editResult) = await editStore.AutoSaveEditorAsync(editorText);
    Check(editResult.Success && editedProfile?.Monitoring is { IntervalMs: 1000, StaleAfterMs: 5000 } &&
        await File.ReadAllTextAsync(editStore.ProfilePath) == ProfileJson.Serialize(editedProfile),
        "Editor save returns the parsed profile and persists the canonical disk format");
    var (invalidProfile, invalidResult) = await editStore.AutoSaveEditorAsync("{");
    Check(invalidProfile == null && invalidResult.Diagnostics is [{ Code: "InvalidJson", LineNumber: not null }] &&
        !File.Exists(editStore.BackupPath), "Invalid editor JSON keeps the last save and reports the source line");
    var wrongTemperature = profile with { Lighting = profile.Lighting with
        { TemperatureEffect = new() { MinimumCelsius = 80, MaximumCelsius = 40 } } };
    var (invalidRange, failedRange) = await editStore.AutoSaveEditorAsync(ProfileJson.Serialize(wrongTemperature, forEditor: true));
    Check(invalidRange == null && failedRange.Diagnostics is [{ Code: "TemperatureRange" }] &&
        await File.ReadAllTextAsync(editStore.ProfilePath) == diskText, "Invalid editor values are never applied or written");
    var boundText = ProfileJson.Serialize(bound, forEditor: true);
    using (var busy = File.Open(Path.Combine(editStore.DataDirectory, "profile.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
    {
        var (unsaved, busyResult) = await editStore.AutoSaveEditorAsync(boundText);
        Check(unsaved?.Lighting.TemperatureEffect.SourceDeviceKey == temperature.SourceDeviceKey &&
            busyResult.Diagnostics is [{ Code: "SaveFailed" }] && !File.Exists(editStore.BackupPath),
            "Valid editor state remains available for retry after a failed write");
    }
    Check((await editStore.AutoSaveEditorAsync(boundText)).Result.Success &&
        (await editStore.AutoSaveEditorAsync(boundText)).Result.Success &&
        await File.ReadAllTextAsync(editStore.BackupPath) == diskText, "Retry and identical editor saves preserve the last distinct backup");
    await File.WriteAllTextAsync(editStore.ProfilePath, "{broken");
    var (protectedEdit, protectedResult) = await editStore.AutoSaveEditorAsync(editorText);
    Check(protectedEdit != null && protectedResult.Diagnostics.First().Code == "InvalidOriginal" &&
        await File.ReadAllTextAsync(editStore.ProfilePath) == "{broken", "Editor cannot overwrite a damaged original");
    var store = new ProfileStore(Path.Combine(root, "store"));
    Check(AppearancePreferences.Load(store.DataDirectory).Theme == AppTheme.System, "first launch follows the system");
    Check(AppearancePreferences.Load(store.DataDirectory).MinimizeToTrayOnClose, "close to tray defaults to on");
    Check(AppearancePreferences.Load(store.DataDirectory).MinimizeToTrayOnAutoStart, "start in tray defaults to on");
    foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark, AppTheme.System })
    {
        new AppearancePreferences(theme).Save(store.DataDirectory);
        Check(AppearancePreferences.Load(store.DataDirectory).Theme == theme, $"theme survives restart: {theme}");
    }
    var appearancePath = Path.Combine(store.DataDirectory, "appearance.json");
    foreach (var invalid in new[] { "{}", "null", """{"Theme":999}""", """{"Theme":"Other"}""", "{bad" })
    {
        File.WriteAllText(appearancePath, invalid);
        Check(AppearancePreferences.Load(store.DataDirectory).Theme == AppTheme.System &&
            File.ReadAllText(appearancePath) == invalid, $"invalid appearance settings fall back without overwriting: {invalid}");
    }
    File.WriteAllText(appearancePath, """{"Theme":"Light"}""");
    var appearance = AppearancePreferences.Load(store.DataDirectory);
    Check(appearance is { Theme: AppTheme.Light, MinimizeToTrayOnClose: true }, "theme-only settings default to close to tray");
    File.WriteAllText(appearancePath, """{"Theme":"Light","MinimizeToTrayOnClose":false}""");
    appearance = AppearancePreferences.Load(store.DataDirectory);
    Check(appearance is { Theme: AppTheme.Light, MinimizeToTrayOnClose: false, MinimizeToTrayOnAutoStart: true },
        "older settings default to start in tray even when close to tray is off");
    (appearance with { MinimizeToTrayOnClose = true, MinimizeToTrayOnAutoStart = false }).Save(store.DataDirectory);
    appearance = AppearancePreferences.Load(store.DataDirectory);
    Check(appearance is { Theme: AppTheme.Light, MinimizeToTrayOnClose: true, MinimizeToTrayOnAutoStart: false },
        "disabling start in tray survives restart and preserves theme and close behavior");
    (appearance with { MinimizeToTrayOnClose = false }).Save(store.DataDirectory);
    appearance = AppearancePreferences.Load(store.DataDirectory);
    Check(appearance is { Theme: AppTheme.Light, MinimizeToTrayOnClose: false, MinimizeToTrayOnAutoStart: false },
        "disabling close to tray survives restart and preserves theme and auto-start behavior");
    (appearance with { Theme = AppTheme.Dark }).Save(store.DataDirectory);
    var defaults = await store.LoadAsync();
    Check(defaults is ProfileLoadResult.CreatedDefaults { Value.SchemaVersion: 1 } && defaults.Status == ProfileLoadStatus.CreatedDefaults,
        "missing profile returns defaults");
    Check(await store.SaveAsync(profile) is ProfileSaveResult.Saved { Success: true, Diagnostics.Count: 0 }, "first save succeeds");
    Check(await store.LoadAsync() is ProfileLoadResult.Loaded { Value.Monitoring.IntervalMs: 1000 },
        "successful load supplies the validated profile");
    using (var lockedProfile = File.Open(store.ProfilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        Check(await store.LoadAsync() is ProfileLoadResult.Unavailable { Profile: null, Diagnostics: [{ Code: "ReadFailed" }] },
            "unavailable profile is distinct from invalid JSON and new defaults");
        Check(await store.AutoSaveAsync(profile) is ProfileSaveResult.Failed { Success: false, Diagnostics: [{ Code: "ReadFailed" }] },
            "unavailable profile cannot be overwritten");
    }
    Check(AppearancePreferences.Load(store.DataDirectory).Theme == AppTheme.Dark, "profile saves preserve local theme");
    Check(!AppearancePreferences.Load(store.DataDirectory).MinimizeToTrayOnClose, "theme and profile changes preserve close behavior");
    Check(!AppearancePreferences.Load(store.DataDirectory).MinimizeToTrayOnAutoStart, "theme and profile changes preserve auto-start behavior");
    var second = profile with { Monitoring = profile.Monitoring with { IntervalMs = 2000 } };
    Check((await store.SaveAsync(second)).Success && File.Exists(store.BackupPath), "replacement retains previous profile backup");
    Check((await store.LoadAsync()).Profile!.Monitoring.IntervalMs == 2000, "saved settings loaded");
    Check((await store.AutoSaveAsync(second)).Success && await File.ReadAllTextAsync(store.BackupPath) == ProfileJson.Serialize(profile),
        "autosave skips unchanged profiles without losing the last distinct backup");
    using (var locked = File.Open(Path.Combine(store.DataDirectory, "profile.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Check((await store.AutoSaveAsync(profile)).Diagnostics.Single().Code == "SaveFailed" &&
            (await store.LoadAsync()).Profile!.Monitoring.IntervalMs == 2000, "busy profile writer cannot lose previous settings");
    await File.WriteAllTextAsync(store.ProfilePath, "{interrupted");
    var recovered = await store.LoadAsync();
    Check(recovered is ProfileLoadResult.RecoveredBackup { Value.Monitoring.IntervalMs: 1000, Status: ProfileLoadStatus.RecoveredBackup }, "corruption recovers valid backup with explicit status");
    Check(await File.ReadAllTextAsync(store.ProfilePath) == "{interrupted", "load leaves corrupt original available for diagnosis");
    Check((await store.AutoSaveAsync(second)).Diagnostics.First().Code == "InvalidOriginal" &&
        await File.ReadAllTextAsync(store.ProfilePath) == "{interrupted" && await File.ReadAllTextAsync(store.BackupPath) == ProfileJson.Serialize(profile),
        "autosave preserves both damaged primary and good backup");
    Check((await store.SaveAsync(second)).Success, "explicit save can replace damaged primary");
    Check((await File.ReadAllTextAsync(store.BackupPath)).Contains("\"intervalMs\": 1000"), "repair preserves good backup instead of copying corruption");
    var prior = await File.ReadAllTextAsync(store.ProfilePath);
    Check(!(await store.SaveAsync(profile with { Monitoring = new() { IntervalMs = -1 } })).Success && await File.ReadAllTextAsync(store.ProfilePath) == prior, "invalid save leaves existing file untouched");
    await File.WriteAllTextAsync(store.ProfilePath, prior.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 99"));
    Check(await store.LoadAsync() is ProfileLoadResult.UnsupportedVersion { Profile: null, Status: ProfileLoadStatus.UnsupportedVersion }, "future schema blocks downgrade to backup");
    Check(!(await store.SaveAsync(profile)).Success && (await File.ReadAllTextAsync(store.ProfilePath)).Contains("99"), "future profile cannot be overwritten");
    Check(!(await store.AutoSaveAsync(second)).Success && (await File.ReadAllTextAsync(store.ProfilePath)).Contains("99"), "autosave cannot downgrade a newer profile");
    var oldStore = new ProfileStore(Path.Combine(root, "old"), [new ZeroMigration()]);
    Directory.CreateDirectory(oldStore.DataDirectory);
    await File.WriteAllTextAsync(oldStore.ProfilePath, ProfileJson.Serialize(profile).Replace("\"schemaVersion\": 1", "\"schemaVersion\": 0"));
    Check(await oldStore.LoadAsync() is ProfileLoadResult.Migrated { Value.SchemaVersion: 1, Status: ProfileLoadStatus.Migrated }, "registered migration validates its result");
    Check((await File.ReadAllTextAsync(oldStore.ProfilePath)).Contains("\"schemaVersion\": 0"), "migration is in memory until explicit save");
    var orphanStore = new ProfileStore(Path.Combine(root, "orphan"));
    Directory.CreateDirectory(orphanStore.DataDirectory);
    await File.WriteAllTextAsync(orphanStore.BackupPath, "null");
    Check(await orphanStore.LoadAsync() is ProfileLoadResult.Invalid { Profile: null, Status: ProfileLoadStatus.Invalid }, "invalid orphan backup not silently discarded");
    Check(!(await orphanStore.AutoSaveAsync(profile)).Success && !File.Exists(orphanStore.ProfilePath), "autosave cannot hide an unreadable orphan backup");
    await File.WriteAllTextAsync(orphanStore.BackupPath, ProfileJson.Serialize(profile));
    Check(await orphanStore.LoadAsync() is ProfileLoadResult.RecoveredBackup { Value.SchemaVersion: 1, Diagnostics: [{ Code: "RecoveredBackup" }] } &&
        !File.Exists(orphanStore.ProfilePath), "orphan recovery supplies a profile without rewriting the primary");
    Check((await orphanStore.AutoSaveAsync(second)).Success && (await orphanStore.LoadAsync()).Profile!.Monitoring.IntervalMs == 2000 &&
        await File.ReadAllTextAsync(orphanStore.BackupPath) == ProfileJson.Serialize(profile), "autosave after orphan recovery recreates the primary without replacing the backup");
    var legacy = Path.Combine(root, "legacy");
    Directory.CreateDirectory(legacy);
    var normal = "{\"MonitorRefreshType\":3,\"MonitorRefreshInterval\":2500,\"WriteSpeed\":30}";
    await File.WriteAllTextAsync(Path.Combine(legacy, "NormalConfig.json"), normal);
    await File.WriteAllTextAsync(Path.Combine(legacy, "GlobalLightingConfig.json"), "{\"SelectEffect\":1,\"Bri\":128,\"Speed\":2,\"EffectColors\":{\"Static\":{\"R\":20,\"G\":30,\"B\":40}}}");
    var importer = new LegacyProfileImporter();
    var import = await importer.ImportAsync(legacy);
    Check(import.Profile is not null && import.Profile.Monitoring.IntervalMs == 2500 && import.Profile.Lighting.FrameRate == 30, "legacy refresh and original FPS defaults mapped");
    Check(import.Profile!.Lighting.EasyEffect.Type == "Static" && import.Profile.Lighting.EasyEffect.Color.SequenceEqual([20, 30, 40]) && Math.Abs(import.Profile.Lighting.EasyEffect.Brightness - 128d / 255) < 0.0001, "legacy numeric enum color and brightness converted");
    Check(!import.Profile.Lighting.RestoreOnLaunch && !import.Profile.Monitoring.StartOnLaunch, "import requires explicit apply");
    Check(await File.ReadAllTextAsync(Path.Combine(legacy, "NormalConfig.json")) == normal, "legacy import is read-only");
    Check((await importer.ImportAsync(legacy, [new("GCard", "abc", "../outside")])).Profile is null, "legacy relative path traversal rejected");
    await File.WriteAllTextAsync(Path.Combine(legacy, "GlobalLightingConfig.json"), "{\"SelectEffect\":999}");
    Check((await importer.ImportAsync(legacy)).Profile is null, "unknown legacy effect blocks import");
}
finally
{
    var expected = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "OiGame.Configuration.Tests")) + Path.DirectorySeparatorChar;
    if (Path.GetFullPath(root).StartsWith(expected, StringComparison.OrdinalIgnoreCase)) Directory.Delete(root, recursive: true);
}
Console.WriteLine($"Configuration: {count} assertions passed.");

sealed class ZeroMigration : IProfileMigration
{
    public int FromVersion => 0;
    public int ToVersion => 1;
    public string Migrate(string json)
    {
        var node = JsonNode.Parse(json)!;
        node["schemaVersion"] = 1;
        return node.ToJsonString();
    }
}
