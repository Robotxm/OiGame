using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;

namespace OiGame.Sdk;

[SupportedOSPlatform("windows")]
internal static class InstallerSignature
{
    // Match the publisher from the signer Windows verified, not a specific
    // release, certificate fingerprint, or the executable's unsigned filename.
    internal static bool IsTrusted(FileStream file)
    {
        var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE"); // GENERIC_VERIFY_V2
        var info = new FileInfo
        {
            Size = Marshal.SizeOf<FileInfo>(), Path = Marshal.StringToCoTaskMemUni(file.Name),
            Handle = file.SafeFileHandle.DangerousGetHandle()
        };
        var data = new TrustData
        {
            Size = Marshal.SizeOf<TrustData>(), UiChoice = 2, UnionChoice = 1, StateAction = 1,
            File = Marshal.AllocCoTaskMem(info.Size)
        };
        try
        {
            Marshal.StructureToPtr(info, data.File, false);
            if (WinVerifyTrust(-1, ref action, ref data) != 0) return false;
            var provider = WTHelperProvDataFromStateData(data.State);
            var signer = provider == 0 ? 0 : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            var cert = signer == 0 ? 0 : WTHelperGetProvCertFromChain(signer, 0);
            if (cert == 0) return false;
            var context = Marshal.PtrToStructure<ProviderCert>(cert).Certificate;
            if (context == 0) return false;
            using var publisher = new X509Certificate2(context);
            return publisher.GetNameInfo(X509NameType.SimpleName, false).Equals("namazso.eu", StringComparison.OrdinalIgnoreCase)
                && FileVersionInfo.GetVersionInfo(file.Name).ProductName == "PawnIO";
        }
        finally
        {
            data.StateAction = 2; // WTD_STATEACTION_CLOSE
            WinVerifyTrust(-1, ref action, ref data);
            Marshal.FreeCoTaskMem(data.File);
            Marshal.FreeCoTaskMem(info.Path);
            GC.KeepAlive(file);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo { public int Size; public nint Path, Handle, Subject; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public int Size;
        public nint Policy, Sip;
        public int UiChoice, RevocationChecks, UnionChoice;
        public nint File;
        public int StateAction;
        public nint State, Url;
        public int Flags, Context;
        public nint SignatureSettings;
    }

    // Only the first two fields of CRYPT_PROVIDER_CERT are needed.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCert { public int Size; public nint Certificate; }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(nint hwnd, ref Guid action, ref TrustData data);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperProvDataFromStateData(nint state);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvSignerFromChain(nint provider, int index, bool counter, int counterIndex);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvCertFromChain(nint signer, int index);
}
