using System.Security.Cryptography;
using OiGame.Sdk;

var passed = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new Exception("FAIL: " + message);
    passed++;
    Console.WriteLine("PASS " + message);
}
void Throws<T>(Action action, string message) where T : Exception
{
    try { action(); } catch (T) { Check(true, message); return; }
    throw new Exception("FAIL: " + message);
}
static byte[] Pe(ushort machine = 0x8664)
{
    var bytes = new byte[128];
    BitConverter.GetBytes((ushort)0x5a4d).CopyTo(bytes, 0);
    BitConverter.GetBytes(64).CopyTo(bytes, 0x3c);
    BitConverter.GetBytes(0x4550).CopyTo(bytes, 64);
    BitConverter.GetBytes(machine).CopyTo(bytes, 68);
    return bytes;
}
static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
static void Verify(byte[] bytes)
{
    using var stream = new MemoryStream(bytes);
    SdkCatalog.Verify(stream, Hash(bytes), "example.dll");
}

Check(SdkCatalog.InstallerName == "PawnIO_setup.exe" &&
    SdkCatalog.InstallerUrl == "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe",
    "Bundled name and latest official download are version independent");
if (OperatingSystem.IsWindows()) PawnIoDetectionTests.Run(Check);
Check(PawnIoDriver.CheckResult(0, true) == InstallationResult.Installed, "Any installed version succeeds");
Check(PawnIoDriver.CheckResult(0, false) == InstallationResult.NotInstalled, "Setup exit alone cannot claim installation");
Check(PawnIoDriver.CheckResult(1602, false) == InstallationResult.NotInstalled &&
      PawnIoDriver.CheckResult(1223, false) == InstallationResult.NotInstalled, "Cancellation keeps basic monitoring");
Check(PawnIoDriver.CheckResult(3010, true) == InstallationResult.RestartRequired, "Recognize pending reboot");
Throws<InvalidOperationException>(() => PawnIoDriver.CheckResult(5, false), "Unexpected setup errors are reported");
Throws<ArgumentException>(() => SdkCatalog.OpenPawnIoInstaller("relative"), "Never resolve against the working directory");
Verify(Pe());
Throws<BadImageFormatException>(() => Verify(Pe(0x14c)), "A matching hash cannot allow an x86 DLL");
Throws<BadImageFormatException>(() => Verify(new byte[128]), "Reject a missing DOS signature");
var corrupt = Pe();
BitConverter.GetBytes(int.MaxValue).CopyTo(corrupt, 0x3c);
Throws<BadImageFormatException>(() => Verify(corrupt), "Reject an invalid PE offset");
var root = Directory.CreateTempSubdirectory("OiGame.Sdk.Tests-");
try
{
    var app = root.CreateSubdirectory("app");
    const string name = SdkCatalog.InstallerName;
    string VerifyApp()
    {
        using var installer = SdkCatalog.OpenPawnIoInstaller(app.FullName);
        return installer.Name;
    }
    Throws<FileNotFoundException>(() => VerifyApp(), "A missing bundled file fails without importing anything");
    Check(await PawnIoDriver.InstallFromAsync(app.FullName) == InstallationResult.DownloadRequired,
        "A missing file requests the official download without running setup");
    Check(!app.EnumerateFileSystemInfos().Any(), "Verification leaves the application directory untouched");

    var original = Path.Combine(AppContext.BaseDirectory, name);
    File.Copy(original, Path.Combine(root.FullName, name));
    var legacy = app.CreateSubdirectory("HardwareSdk");
    File.WriteAllText(Path.Combine(legacy.FullName, "current.json"), "invalid legacy state");
    File.Copy(original, Path.Combine(legacy.FullName, name));
    Throws<FileNotFoundException>(() => VerifyApp(), "No fallback to parent, old SDK state or working directory");

    var library = Path.Combine(app.FullName, name);
    File.WriteAllBytes(library, Pe());
    Throws<InvalidDataException>(() => VerifyApp(), "Reject a substituted installer");
    File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), library, overwrite: true);
    Throws<InvalidDataException>(() => VerifyApp(), "A different publisher is rejected even with a valid signature");
    File.Copy(original, library, overwrite: true);
    using (var edited = new FileStream(library, FileMode.Open, FileAccess.ReadWrite))
    {
        edited.Position = 8192;
        var originalByte = edited.ReadByte();
        edited.Position--;
        edited.WriteByte((byte)(originalByte ^ 1));
    }
    Throws<InvalidDataException>(() => VerifyApp(), "Tampering invalidates the original signature");
    File.Copy(original, library, overwrite: true);
    Check(VerifyApp() == library, "Use the signed file next to the app despite broken legacy state");
    using (var locked = SdkCatalog.OpenPawnIoInstaller(app.FullName))
    {
        Throws<IOException>(() => File.OpenWrite(library).Dispose(), "Signed installer cannot be replaced during launch");
    }
    app.MoveTo(Path.Combine(root.FullName, "relocated app"));
    Check(VerifyApp() == Path.Combine(app.FullName, name), "The installer follows the application when moved");
}
finally { root.Delete(recursive: true); }
Console.WriteLine($"SDK: {passed} assertions passed. No hardware APIs called.");
