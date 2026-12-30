using System.Runtime.Versioning;
using Microsoft.Win32;
using OiGame.Sdk;

[SupportedOSPlatform("windows")]
internal static class PawnIoDetectionTests
{
    public static void Run(Action<bool, string> check)
    {
        var versions = new Dictionary<RegistryView, object?>();
        var reads = new List<RegistryView>();
        bool Detect()
        {
            reads.Clear();
            return PawnIoDriver.HasRegisteredVersion(view =>
            {
                reads.Add(view);
                return versions.GetValueOrDefault(view);
            });
        }

        check(!Detect() && reads.SequenceEqual([RegistryView.Default, RegistryView.Registry64]),
            "Missing DisplayVersion checks both registry views and reports absent");
        versions[RegistryView.Default] = "invalid";
        versions[RegistryView.Registry64] = "2.1.0.0";
        check(Detect() && reads.SequenceEqual([RegistryView.Default, RegistryView.Registry64]),
            "Invalid default version falls back to the 64-bit uninstall entry");
        versions.Clear();
        versions[RegistryView.Default] = "2.2";
        check(Detect() && reads.SequenceEqual([RegistryView.Default]),
            "Valid default version needs no fallback or minimum driver version");
        foreach (var invalid in new object?[] { null, "", "2", "2.2-beta", 22, new Version(2, 2) })
        {
            versions[RegistryView.Default] = invalid;
            check(!Detect(), $"Reject missing, malformed or non-string DisplayVersion ({invalid ?? "null"})");
        }
        versions.Clear();
        var before = Detect();
        versions[RegistryView.Default] = "2.2.0.0";
        var afterSetup = PawnIoDriver.CheckResult(0, Detect());
        versions.Clear();
        check(!before && afterSetup == InstallationResult.Installed && !Detect(),
            "Install and uninstall are detected without restarting the process");
    }
}
