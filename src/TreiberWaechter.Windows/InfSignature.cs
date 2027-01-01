using System.Runtime.InteropServices;

namespace TreiberWaechter.Windows;

/// <summary>Prüft die Signatur eines installierten Treibers, wenn WMI dazu nichts meldet.</summary>
internal static class InfSignature
{
    // Gültig signiert, nur nicht von Microsoft selbst, sondern vom Hersteller.
    private const int AuthenticodeTrustedPublisher = unchecked((int)0xE0000241);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SignerInfo
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string CatalogFile;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Signer;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string SignerVersion;
        public int Score;
    }

    public static bool IsSigned(string infName)
    {
        var info = new SignerInfo { Size = Marshal.SizeOf<SignerInfo>() };
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", infName);
        return SetupVerifyInfFileW(path, IntPtr.Zero, ref info) || Marshal.GetLastPInvokeError() == AuthenticodeTrustedPublisher;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupVerifyInfFileW(string infName, IntPtr alternatePlatformInfo, ref SignerInfo signerInfo);
}
