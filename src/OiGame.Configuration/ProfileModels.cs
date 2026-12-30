namespace OiGame.Configuration;

/// <summary>Version 1. A new profile starts with no devices bound to its lighting scene.</summary>
public sealed record AppProfile
{
    public const int CurrentVersion = 1;
    public int SchemaVersion { get; init; } = CurrentVersion;
    public MonitoringSettings Monitoring { get; init; } = new();
    public LightingSettings Lighting { get; init; } = new();
}

public sealed record MonitoringSettings
{
    // v1 profiles written before the monitoring backend changed still load.
    public string Provider { get; init => field = value == "hwinfo" ? "auto" : value; } = "auto";
    public int IntervalMs { get; init; } = 1000;
    public int StaleAfterMs { get; init; } = 5000;
    public bool StartOnLaunch { get; init; } = false;
}

public sealed record LightingSettings
{
    public bool RestoreOnLaunch { get; init; } = true;
    public int FrameRate { get; init; } = 40;
    public EasyEffectSettings EasyEffect { get; init; } = new();
    public SpaceEffectSettings SpaceEffect { get; init; } = new();
    public TemperatureEffectSettings TemperatureEffect { get; init; } = new();
    public List<DeviceSettings> Devices { get; init; } = [];
}

public sealed record EasyEffectSettings
{
    public string Type { get; init; } = "Rainbow";
    public int[] Color { get; init; } = [255, 0, 0];
    public double Brightness { get; init; } = 1;
    public int Sensitivity { get; init; } = 10;
    public int Speed { get; init; } = 5;
    public int Direction { get; init; }
    public int LedCount { get; init; } = 100;
}

public sealed record SpaceEffectSettings
{
    public string Type { get; init; } = "Rainbow";
    public int[] Color { get; init; } = [255, 0, 0];
    public double Brightness { get; init; } = 1;
    public int Sensitivity { get; init; } = 10;
    public int Speed { get; init; } = 5;
    public int Direction { get; init; }
}

public sealed record TemperatureEffectSettings
{
    public string? SourceDeviceKey { get; init; }
    public double MinimumCelsius { get; init; } = 40;
    public double MaximumCelsius { get; init; } = 75;
    public int[] LowColor { get; init; } = [20, 255, 212];
    public int[] NormalColor { get; init; } = [255, 206, 10];
    public int[] HighColor { get; init; } = [255, 0, 0];
    public string OnStale { get; init; } = "hold_last";
}

public sealed record DeviceSettings
{
    public string Family { get; init; } = "GCard";
    public string DeviceId { get; init; } = "";
    public string Mode { get; init; } = "DeviceCalc";
    public List<ChannelSettings> Channels { get; init; } = [];
    public EasyEffectSettings? DeviceEffect { get; init; }
}

public sealed record ChannelSettings
{
    public int Index { get; init; }
    public bool Enabled { get; init; } = true;
    public int Length { get; init; }
    public string[] RgbOrder { get; init; } = ["R", "G", "B"];
    public CalibrationSettings Calibration { get; init; } = new();
    public List<SpacePoint> Points { get; init; } = [];
}

public sealed record CalibrationSettings
{
    public double R { get; init; } = 1;
    public double G { get; init; } = 1;
    public double B { get; init; } = 1;
}

public sealed record SpacePoint(int X, int Y);
public enum DiagnosticSeverity { Information, Warning, Error }
public sealed record ConfigurationDiagnostic(string Code, string Path, string Message, DiagnosticSeverity Severity = DiagnosticSeverity.Error)
{
    public long? LineNumber { get; init; }
}
public enum ProfileLoadStatus { CreatedDefaults, Loaded, RecoveredBackup, Migrated, Invalid, UnsupportedVersion, Unavailable }
public closed record ProfileLoadResult(IReadOnlyList<ConfigurationDiagnostic> Diagnostics)
{
    public closed record Available(AppProfile Value, IReadOnlyList<ConfigurationDiagnostic> Diagnostics) : ProfileLoadResult(Diagnostics);
    public sealed record CreatedDefaults() : Available(new AppProfile(), []);
    public sealed record Loaded(AppProfile Value) : Available(Value, []);
    public sealed record RecoveredBackup(AppProfile Value, IReadOnlyList<ConfigurationDiagnostic> Diagnostics) : Available(Value, Diagnostics);
    public sealed record Migrated(AppProfile Value, IReadOnlyList<ConfigurationDiagnostic> Diagnostics) : Available(Value, Diagnostics);
    public sealed record Invalid(IReadOnlyList<ConfigurationDiagnostic> Diagnostics) : ProfileLoadResult(Diagnostics);
    public sealed record UnsupportedVersion(IReadOnlyList<ConfigurationDiagnostic> Diagnostics) : ProfileLoadResult(Diagnostics);
    public sealed record Unavailable(IReadOnlyList<ConfigurationDiagnostic> Diagnostics) : ProfileLoadResult(Diagnostics);

    public AppProfile? Profile => this is Available available ? available.Value : null;
    public ProfileLoadStatus Status => this switch
    {
        CreatedDefaults => ProfileLoadStatus.CreatedDefaults,
        Loaded => ProfileLoadStatus.Loaded,
        RecoveredBackup => ProfileLoadStatus.RecoveredBackup,
        Migrated => ProfileLoadStatus.Migrated,
        Invalid => ProfileLoadStatus.Invalid,
        UnsupportedVersion => ProfileLoadStatus.UnsupportedVersion,
        Unavailable => ProfileLoadStatus.Unavailable
    };
}

public closed record ProfileSaveResult(IReadOnlyList<ConfigurationDiagnostic> Diagnostics)
{
    public sealed record Saved() : ProfileSaveResult([]);
    public sealed record Failed(IReadOnlyList<ConfigurationDiagnostic> Diagnostics) : ProfileSaveResult(Diagnostics);
    public bool Success => this is Saved;
}

/// <summary>Adapters supply capabilities only after enumeration. This never turns a static ABI observation into hardware support.</summary>
public sealed record DeviceCapability(string Family, string DeviceId, IReadOnlySet<string> Modes,
    IReadOnlyDictionary<int, int> ChannelMaximumLengths, IReadOnlySet<string>? DeviceEffects = null);

public interface IProfileMigration
{
    int FromVersion { get; }
    int ToVersion { get; }
    string Migrate(string json);
}
