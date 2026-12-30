using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OiGame.Configuration;

// Storage keys use compact JSON even though the profile itself is indented.
[JsonSerializable(typeof(string[]))]
internal sealed partial class DeviceIdentityJsonContext : JsonSerializerContext;

public sealed class ProfileStore
{
    public const int MaximumBytes = 4 * 1024 * 1024;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly IReadOnlyDictionary<int, IProfileMigration> migrations;
    public string DataDirectory { get; }
    public string ProfilePath => Path.Combine(DataDirectory, "profile.json");
    public string BackupPath => ProfilePath + ".bak";

    public ProfileStore(string? dataDirectory = null, IEnumerable<IProfileMigration>? migrations = null)
    {
        DataDirectory = Path.GetFullPath(dataDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OiGame"));
        this.migrations = (migrations ?? []).ToDictionary(m => m.FromVersion);
    }

    /// <summary>A structured ID is never concatenated into a filesystem path.</summary>
    public static string DeviceStorageKey(string family, string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(family);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var identity = JsonSerializer.SerializeToUtf8Bytes([family, deviceId], DeviceIdentityJsonContext.Default.StringArray);
        return Convert.ToHexStringLower(SHA256.HashData(identity));
    }

    public async Task<ProfileLoadResult> LoadAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(ProfilePath))
            {
                if (!File.Exists(BackupPath)) return new ProfileLoadResult.CreatedDefaults();
                var orphan = await ReadAsync(BackupPath, cancellationToken).ConfigureAwait(false);
                return orphan is ProfileLoadResult.Available valid
                    ? new ProfileLoadResult.RecoveredBackup(valid.Value,
                        [new("RecoveredBackup", BackupPath, "主配置不存在，已读取备份；尚未回写。", DiagnosticSeverity.Warning)])
                    : orphan;
            }

            var primary = await ReadAsync(ProfilePath, cancellationToken).ConfigureAwait(false);
            // Do not silently downgrade a newer profile by loading its older backup.
            if (primary is ProfileLoadResult.Available or ProfileLoadResult.UnsupportedVersion || !File.Exists(BackupPath))
                return primary;
            var backup = await ReadAsync(BackupPath, cancellationToken).ConfigureAwait(false);
            return backup is ProfileLoadResult.Available recovered
                ? new ProfileLoadResult.RecoveredBackup(recovered.Value,
                    [.. primary.Diagnostics, new("RecoveredBackup", BackupPath, "主配置不可用，已读取上一个有效备份；原文件保留。", DiagnosticSeverity.Warning)])
                : primary with { Diagnostics = [.. primary.Diagnostics, .. backup.Diagnostics] };
        }
        finally { gate.Release(); }
    }

    public Task<ProfileSaveResult> SaveAsync(AppProfile profile, CancellationToken cancellationToken = default) =>
        SaveCoreAsync(profile, automatic: false, cancellationToken);

    public Task<ProfileSaveResult> AutoSaveAsync(AppProfile profile, CancellationToken cancellationToken = default) =>
        SaveCoreAsync(profile, automatic: true, cancellationToken);

    // An invalid edit has no profile. A valid edit still belongs to the current
    // session if the file is locked or cannot be replaced.
    public async Task<(AppProfile? Profile, ProfileSaveResult Result)> AutoSaveEditorAsync(
        string text, CancellationToken cancellationToken = default)
    {
        var errors = ProfileValidator.ParseJson(text, out var profile, forEditor: true);
        if (profile == null) return (null, new ProfileSaveResult.Failed(errors));
        var json = ProfileJson.Serialize(profile);
        return (profile, await SaveJsonAsync(json, automatic: true, cancellationToken).ConfigureAwait(false));
    }

    private Task<ProfileSaveResult> SaveCoreAsync(AppProfile profile, bool automatic, CancellationToken cancellationToken)
    {
        var errors = ProfileValidator.ValidateForSave(profile, out var json);
        return errors.Count == 0 ? SaveJsonAsync(json, automatic, cancellationToken)
            : Task.FromResult<ProfileSaveResult>(new ProfileSaveResult.Failed(errors));
    }

    private async Task<ProfileSaveResult> SaveJsonAsync(string json, bool automatic, CancellationToken cancellationToken)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaximumBytes) return new ProfileSaveResult.Failed([new("TooLarge", ProfilePath, "配置超过 4 MiB 上限。")]);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temporary = null;
        try
        {
            Directory.CreateDirectory(DataDirectory);
            await using var ownership = new FileStream(Path.Combine(DataDirectory, "profile.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            // A separate store/process also cannot silently replace an unsupported newer schema.
            var validPrimary = false;
            var hasPrimary = File.Exists(ProfilePath);
            if (hasPrimary || (automatic && File.Exists(BackupPath)))
            {
                var path = hasPrimary ? ProfilePath : BackupPath;
                var existing = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
                if (existing is ProfileLoadResult.UnsupportedVersion or ProfileLoadResult.Unavailable)
                    return new ProfileSaveResult.Failed(existing.Diagnostics);
                // An unattended write must not destroy a file the user may still be able to repair.
                if (automatic && existing is ProfileLoadResult.Invalid)
                    return new ProfileSaveResult.Failed([new("InvalidOriginal", path, "原配置损坏，自动保存已暂停。"), .. existing.Diagnostics]);
                validPrimary = hasPrimary && existing is ProfileLoadResult.Available;
                // Reapplying the same scene should not rotate away the last distinct backup.
                if (automatic && hasPrimary && existing is ProfileLoadResult.Loaded loaded &&
                    ProfileJson.Serialize(loaded.Value) == json) return new ProfileSaveResult.Saved();
            }
            temporary = Path.Combine(DataDirectory, ".profile-" + Guid.NewGuid().ToString("N") + ".tmp");
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (hasPrimary) File.Replace(temporary, ProfilePath, validPrimary ? BackupPath : null, ignoreMetadataErrors: true);
            else File.Move(temporary, ProfilePath);
            temporary = null;
            return new ProfileSaveResult.Saved();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return new ProfileSaveResult.Failed([new("SaveFailed", ProfilePath, "保存失败，原配置保留：" + ex.Message)]); }
        finally
        {
            if (temporary is not null) { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            gate.Release();
        }
    }

    private async Task<ProfileLoadResult> ReadAsync(string path, CancellationToken ct)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaximumBytes) return new ProfileLoadResult.Invalid([new("TooLarge", path, "配置超过 4 MiB 上限。")]);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var json = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            var migrated = false;
            for (var steps = 0; ; steps++)
            {
                using var document = JsonDocument.Parse(json, new() { MaxDepth = 64 });
                if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("schemaVersion", out var field) || !field.TryGetInt32(out var version))
                    return new ProfileLoadResult.Invalid([new("MissingVersion", path, "缺少有效 schemaVersion；旧版 CCData 请使用显式导入。")]);
                if (version == AppProfile.CurrentVersion) break;
                if (version > AppProfile.CurrentVersion || !migrations.TryGetValue(version, out var migration) || migration.ToVersion <= version || steps >= 16)
                    return new ProfileLoadResult.UnsupportedVersion([new("UnsupportedVersion", path, $"不支持配置版本 {version}；保留原文件且禁止覆盖。")]);
                json = migration.Migrate(json);
                if (Encoding.UTF8.GetByteCount(json) > MaximumBytes) throw new JsonException("迁移后的配置超过大小限制。");
                using var migratedDocument = JsonDocument.Parse(json);
                if (migratedDocument.RootElement.GetProperty("schemaVersion").GetInt32() != migration.ToVersion) throw new JsonException("迁移程序没有生成声明的目标版本。");
                migrated = true;
            }
            var diagnostics = ProfileValidator.ParseJson(json, out var profile);
            if (profile == null) return new ProfileLoadResult.Invalid(diagnostics);
            return migrated
                ? new ProfileLoadResult.Migrated(profile, [new("Migrated", path, "已在内存中迁移配置；显式保存前不更改原文件。", DiagnosticSeverity.Information)])
                : new ProfileLoadResult.Loaded(profile);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        { return new ProfileLoadResult.Invalid([new("InvalidJson", path, ex.Message)]); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return new ProfileLoadResult.Unavailable([new("ReadFailed", path, ex.Message)]); }
    }
}
