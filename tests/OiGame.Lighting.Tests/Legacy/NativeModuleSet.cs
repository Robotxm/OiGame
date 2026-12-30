using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using OiGame.Sdk;

namespace OiGame.Lighting;

/// <summary>Locks and stages only pinned DLLs. Dependencies search this private folder and System32.</summary>
internal sealed class NativeModuleSet : IDisposable
{
    private readonly Dictionary<string, nint> modules = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileStream> pinnedFiles = [];
    private readonly string stagingDirectory;
    // The retired DLL loader has no approved modules in OiGame.
    private static readonly Dictionary<string, string> Hashes = new(StringComparer.OrdinalIgnoreCase);
    internal static HashSet<string> RequiredFiles(IReadOnlyList<DeviceFamily> families)
    {
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "iGameEasyCalc.dll", "iGameSpaceCalc.dll", "iGameTransfer.dll", "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll" };
        foreach (var family in families) required.Add($"iGame{family}.dll");
        if (families.Any(f => f != DeviceFamily.ControlBox)) required.Add("iGameRGBDevice.dll");
        if (families.Contains(DeviceFamily.GCard)) required.Add("iGameAPI.NVAPI.dll");
        if (families.Any(f => f is DeviceFamily.MBoard or DeviceFamily.KeyBoard or DeviceFamily.USBLED)) required.Add("iGameUSBHID.dll");
        return required;
    }
    public NativeModuleSet(string sourceRoot, IReadOnlyList<DeviceFamily> families)
    {
        var directory = Path.Combine(Path.GetFullPath(sourceRoot), "iGameAPI");
        var required = RequiredFiles(families);
        stagingDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OiGame", "NativeSessions", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stagingDirectory);
            // A known module from another directory (notably the headset HID DLL) must never be reused.
            foreach (var name in required.Where(n => n.StartsWith("iGame", StringComparison.Ordinal)))
                if (GetModuleHandleW(name) != 0) throw new InvalidOperationException($"进程已加载同名模块 {name}，需要隔离的 SDK 宿主。");
            foreach (var name in required)
            {
                using var source = new FileStream(Path.Combine(directory, name), FileMode.Open, FileAccess.Read, FileShare.Read);
                VerifyFile(source, Hashes[name], name);
                source.Position = 0;
                var destination = Path.Combine(stagingDirectory, name);
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None)) source.CopyTo(output);
                var pin = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
                pinnedFiles.Add(pin);
                VerifyFile(pin, Hashes[name], name);
            }
            // The explicit absolute path and flags exclude cwd/PATH/app directory dependency lookup.
            foreach (var name in required.OrderBy(n => n.StartsWith("iGame", StringComparison.Ordinal) ? 1 : 0))
            {
                var module = LoadLibraryExW(Path.Combine(stagingDirectory, name), 0, 0x100 | 0x800);
                if (module == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), $"无法加载 {name}；检查 VC 运行库、驱动和 SDK 依赖。");
                modules.Add(Path.GetFileNameWithoutExtension(name), module);
                var actual = new StringBuilder(32768);
                if (GetModuleFileNameW(module, actual, actual.Capacity) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                // VC runtime can already be loaded by WinUI. SDK modules must use our staged bytes.
                if (name.StartsWith("iGame", StringComparison.Ordinal) && !string.Equals(Path.GetFullPath(actual.ToString()), Path.Combine(stagingDirectory, name), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"SDK 模块装载路径不符：{name}");
            }
        }
        catch { Dispose(); throw; }
    }
    private static void VerifyFile(FileStream file, string expectedHash, string name)
        => SdkCatalog.Verify(file, expectedHash, name);
    public T Get<T>(string library, string suffix) where T : Delegate
    {
        if (!modules.TryGetValue(library, out var module)) throw new DllNotFoundException(library);
        var name = library + "_" + suffix;
        if (!NativeLibrary.TryGetExport(module, name, out var pointer)) throw new EntryPointNotFoundException($"缺少已声明导出 {name}；不会猜测别名。");
        return Marshal.GetDelegateForFunctionPointer<T>(pointer);
    }
    public void Dispose()
    {
        foreach (var handle in modules.Values.Reverse()) FreeLibrary(handle);
        modules.Clear();
        foreach (var file in pinnedFiles) file.Dispose();
        pinnedFiles.Clear();
        // Only our freshly generated session directory is removed; never touch the supplied SDK root.
        if (Directory.Exists(stagingDirectory)) { try { Directory.Delete(stagingDirectory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint LoadLibraryExW(string fileName, nint file, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetModuleFileNameW(nint module, StringBuilder path, int size);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FreeLibrary(nint module);
}
