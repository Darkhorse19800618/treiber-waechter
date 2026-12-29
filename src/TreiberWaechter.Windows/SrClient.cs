using System.Runtime.InteropServices;

namespace TreiberWaechter.Windows;

/// <summary>Systemwiederherstellung über srclient.dll (SRSetRestorePointW), mit echtem Fehlercode.</summary>
internal static class SrClient
{
    private const int BeginSystemChange = 100;
    private const int EndSystemChange = 101;
    private const int DeviceDriverInstall = 10;

    [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
    private struct RestorePointInfo
    {
        public int EventType;
        public int RestorePtType;
        public long SequenceNumber;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Description;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct StateMgrStatus
    {
        public uint Status;
        public long SequenceNumber;
    }

    [DllImport("srclient.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SRSetRestorePointW(ref RestorePointInfo info, out StateMgrStatus status);

    /// <summary>Legt einen Punkt an und schließt ihn ab. Status 0 = Erfolg, sonst Windows-Fehlercode.</summary>
    public static (bool Ok, uint Status) Create(string description)
    {
        try
        {
            var info = new RestorePointInfo { EventType = BeginSystemChange, RestorePtType = DeviceDriverInstall, Description = description };
            if (!SRSetRestorePointW(ref info, out var status)) return (false, status.Status);
            var end = new RestorePointInfo { EventType = EndSystemChange, RestorePtType = 0, SequenceNumber = status.SequenceNumber, Description = "" };
            SRSetRestorePointW(ref end, out _);
            return (true, 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return (false, uint.MaxValue);
        }
    }

    public static string Describe(uint status) => status switch
    {
        0 => "",
        uint.MaxValue => "Die Systemwiederherstellung ist auf diesem Windows nicht vorhanden.",
        1058 => "Der Dienst für Volumeschattenkopien oder die Systemwiederherstellung ist deaktiviert (Fehler 1058).",
        1460 => "Windows hat das Anlegen wegen Zeitüberschreitung abgebrochen (Fehler 1460).",
        112 => "Auf dem Laufwerk ist nicht genug Speicher für den Computerschutz (Fehler 112).",
        _ => $"Windows-Fehlercode der Systemwiederherstellung: {status} ({new System.ComponentModel.Win32Exception((int)status).Message}).",
    };
}
