# OiGame.Configuration

Independent .NET 11 configuration library. Its embedded `profile.schema.json` is copied from `analysis/reimplementation/config.schema.json`; all keywords used by that specific schema are checked without a third-party dependency. It is not a general-purpose JSON Schema validator.

`AppProfile` and nested records serialize as the documented v1 contract. New profiles have no bound devices and default to restoring saved lighting after a successful connection. Existing bound scenes retain an explicit opt-out. The desktop app connects monitoring on launch independently of the legacy `startOnLaunch` field. The editor omits the legacy intervalMs and staleAfterMs fields. Saving fills their defaults to keep the v1 file readable by earlier builds. The desktop monitor polls every second independently of both fields. Persisting a profile never applies hardware settings.

`ProfileValidator.Validate(profile, capabilities)` optionally checks a fresh enumeration against family + raw DeviceId, modes, channel indices, maximum lengths and per-device effects. Without that optional enumeration, validation proves document consistency only. SDK speed, sensitivity, frame-rate limits and physical ABI compatibility remain the adapter's responsibility.

`ProfileStore` uses `%LOCALAPPDATA%/OiGame/profile.json` unless given a data directory. Saves validate before writing, flush a same-directory temporary file, then atomically replace the primary and retain its prior valid content as `.bak`. A damaged primary cannot overwrite a good backup. Load reports recovery instead of silently rewriting files. A file lock prevents two store writers from racing. A profile with a newer or unregistered older schema is preserved and cannot be overwritten. Migrations are explicit `IProfileMigration` implementations; there is no invented pre-v1 format. Migration occurs in memory until save.

The C# API models load and save outcomes as closed record hierarchies. Match `ProfileLoadResult.Available` to access a validated profile through `Value`, including defaults, migrations and recovered backups. `Invalid`, `Unavailable` and `UnsupportedVersion` carry diagnostics without a profile. Match `ProfileSaveResult.Saved` or `ProfileSaveResult.Failed` for writes. The existing `Profile`, `Status`, `Success` and `Diagnostics` projections remain available to readers. These result types are outside the v1 JSON contract.

`AutoSaveAsync` shares the same validation, lock and atomic replacement as `SaveAsync`. It skips unchanged profiles to retain the last distinct backup and refuses to replace a damaged or unreadable file. Explicit `SaveAsync` can repair a damaged primary while preserving the valid backup.

`DeviceStorageKey` hashes a JSON-encoded pair of family and raw ID. Original IDs never become path components and remain unchanged in the JSON profile.

`LegacyProfileImporter.ImportAsync(configsDirectory, deviceBindings)` reads the original `CCData/Configs` only. It maps NormalConfig, GlobalLightingConfig and SpaceLightConfig; selected per-device LightingConfig files require explicit `LegacyDeviceBinding` records based on current enumeration. It maps numeric effect enums, original UI defaults and brightness / 255. It never infers a device family from a directory or assumes `ConnectedDevices=127` includes USB. Imported profiles require explicit apply. Original spaces, ordering and calibration that lack an explicit current-device mapping are not guessed; diagnostics expose that limitation. Absolute, escaping and reparse-point import paths are rejected.

Evidence: `analysis/reimplementation/integration-spec.txt`, section 5, plus `iGameEasyCalc_LEDType.cs`, `iGameSpaceCalc_LEDType.cs` and `GlobalLightingConfig.cs` in `analysis/decompiled`. These are static contract evidence, not proof of hardware compatibility.

Run the offline harness:

```powershell
dotnet run --project tests/OiGame.Configuration.Tests/OiGame.Configuration.Tests.csproj
```

57 assertions cover the reference sample, malformed documents, cross-field and capability checks, automatic saves, future versions, migration, damaged-file recovery, identity hashing and read-only legacy import. They do not load native SDKs.
