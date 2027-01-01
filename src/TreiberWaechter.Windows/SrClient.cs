using System.Runtime.InteropServices;

namespace TreiberWaechter.Windows;

/// <summary>
/// Systemwiederherstellung über srclient.dll (SRSetRestorePointW), mit echtem Fehlercode.
/// Windows ruft dabei in den aufrufenden Prozess zurück. Das muss dieser vor jeder anderen COM-Nutzung erlauben,
/// deshalb läuft der Aufruf in einem eigenen kurzen Prozess (Argument --wiederherstellungspunkt) statt im Dienst.
/// </summary>
public static class SrClient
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

    public const string Argument = "--wiederherstellungspunkt";
    /// <summary>So lange darf die Schattenkopie dauern, z. B. auf einer vollen oder langsamen Festplatte.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5);
    /// <summary>Eigener Code: Windows meldet Erfolg, der Punkt ist aber nicht da.</summary>
    private const uint Vanished = 0x20000001;

    /// <summary>Einstieg des Hilfsprozesses. Rückgabe ist der Windows-Fehlercode, 0 = angelegt.</summary>
    public static int RunHelper(string description)
    {
        // Administratoren, SYSTEM, LocalService, NetworkService und der Prozess selbst, wie von Microsoft vorgegeben.
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW("O:BAG:BAD:(A;;0x3;;;LS)(A;;0x3;;;NS)(A;;0x3;;;PS)(A;;0x3;;;SY)(A;;0x3;;;BA)", 1, out var relative, out _))
        {
            // CoInitializeSecurity nimmt nur absolute Beschreibungen an.
            int sd = 0, dacl = 0, sacl = 0, owner = 0, group = 0;
            MakeAbsoluteSD(relative, 0, ref sd, 0, ref dacl, 0, ref sacl, 0, ref owner, 0, ref group);
            nint Buffer(int size) => Marshal.AllocHGlobal(Math.Max(size, 1));
            var absolute = Buffer(sd);
            var hr = MakeAbsoluteSD(relative, absolute, ref sd, Buffer(dacl), ref dacl, Buffer(sacl), ref sacl, Buffer(owner), ref owner, Buffer(group), ref group)
                ? CoInitializeSecurity(absolute, -1, 0, 0, 6, 2, 0, 0x3000, 0) // PKT_PRIVACY, IDENTIFY, DISABLE_AAA | NO_CUSTOM_MARSHAL
                : Marshal.GetLastPInvokeError();
            if (hr != 0) Console.Error.WriteLine($"COM-Sicherheit: 0x{hr:X8}");
        }
        var (ok, status, sequence) = Create(description);
        if (!ok) return unchecked((int)(status == 0 ? 1 : status));

        // Windows meldet Erfolg, während die Schattenkopie noch entsteht. Endet dieser Prozess vorher, verwirft Windows
        // den Punkt stillschweigend (im Protokoll steht dann VSS 8193, QueryFullProcessImageNameW). Also hier warten.
        var until = DateTime.UtcNow + MaxWait;
        while (DateTime.UtcNow < until)
        {
            if (DriverBackup.RestorePointExists(sequence)) return 0;
            Thread.Sleep(2000);
        }
        return unchecked((int)Vanished);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeSecurity(nint securityDescriptor, int authServices, nint services, nint reserved1,
        uint authnLevel, uint impLevel, nint authList, uint capabilities, nint reserved3);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out nint descriptor, out uint size);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MakeAbsoluteSD(nint relative, nint absolute, ref int absoluteSize, nint dacl, ref int daclSize,
        nint sacl, ref int saclSize, nint owner, ref int ownerSize, nint group, ref int groupSize);

    /// <summary>Legt einen Punkt an und schließt ihn ab. Status 0 = Erfolg, sonst Windows-Fehlercode.</summary>
    private static (bool Ok, uint Status, long Sequence) Create(string description)
    {
        try
        {
            var info = new RestorePointInfo { EventType = BeginSystemChange, RestorePtType = DeviceDriverInstall, Description = description };
            if (!SRSetRestorePointW(ref info, out var status)) return (false, status.Status, 0);
            var end = new RestorePointInfo { EventType = EndSystemChange, RestorePtType = 0, SequenceNumber = status.SequenceNumber, Description = "" };
            SRSetRestorePointW(ref end, out _);
            return (true, 0, status.SequenceNumber);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return (false, uint.MaxValue, 0);
        }
    }

    public static string Describe(uint status) => status switch
    {
        0 => "",
        uint.MaxValue => "Die Systemwiederherstellung ist auf diesem Windows nicht vorhanden.",
        0x80042306 or 0x8004230F => "Der Anbieter für Volumeschattenkopien hat einen Fehler gemeldet (oft ein Backup-Programm).",
        Vanished => "Windows hat den Auftrag angenommen, aber keinen Wiederherstellungspunkt angelegt.",
        1260 => "Die Systemwiederherstellung ist durch eine Richtlinie abgeschaltet (Fehler 1260).",
        1058 => "Der Dienst für Volumeschattenkopien oder die Systemwiederherstellung ist deaktiviert (Fehler 1058).",
        1460 => "Windows hat das Anlegen wegen Zeitüberschreitung abgebrochen (Fehler 1460).",
        112 => "Auf dem Laufwerk ist nicht genug Speicher für den Computerschutz (Fehler 112).",
        _ => $"Windows-Fehlercode der Systemwiederherstellung: {status} ({new System.ComponentModel.Win32Exception((int)status).Message}).",
    };
}
