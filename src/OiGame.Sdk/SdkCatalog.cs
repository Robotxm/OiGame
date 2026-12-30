using System.Security.Cryptography;

namespace OiGame.Sdk;

public static class SdkCatalog
{
    public const string InstallerName = "PawnIO_setup.exe";
    public const string InstallerUrl = "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";

    // Keep the verified file locked against replacement through process launch.
    public static FileStream OpenPawnIoInstaller(string applicationDirectory)
    {
        if (!Path.IsPathFullyQualified(applicationDirectory))
            throw new ArgumentException("应用目录必须是绝对路径。", nameof(applicationDirectory));
        var path = Path.Combine(Path.GetFullPath(applicationDirectory), InstallerName);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("请使用发布包中的原始安装程序。");
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!OperatingSystem.IsWindows() || !InstallerSignature.IsTrusted(file))
                throw new InvalidDataException("PawnIO 安装程序签名无效，请从官方发布页重新下载。");
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    public static void VerifyFile(string path, string expectedHash)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Verify(stream, expectedHash, Path.GetFileName(path));
    }

    public static void Verify(Stream stream, string expectedHash, string name)
    {
        stream.Position = 0;
        var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (!actual.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{name} 与支持的 SDK 版本不符（SHA-256：{actual}）。");
        stream.Position = 0;
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        if (stream.Length < 64 || reader.ReadUInt16() != 0x5A4D) throw new BadImageFormatException($"{name} 不是有效的 PE 文件。");
        stream.Position = 0x3C;
        var pe = reader.ReadInt32();
        if (pe < 0 || pe > stream.Length - 6) throw new BadImageFormatException($"{name} 的 PE 头无效。");
        stream.Position = pe;
        if (reader.ReadUInt32() != 0x00004550 || reader.ReadUInt16() != 0x8664)
            throw new BadImageFormatException($"{name} 必须是 x64 文件。");
        stream.Position = 0;
    }
}
