using System.Security.AccessControl;
using System.Security.Principal;

namespace TreiberWaechter.Windows;

public static class AppPaths
{
    public static string DataRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TreiberWaechter");

    public static string Settings => Path.Combine(DataRoot, "einstellungen.json");
    public static string State => Path.Combine(DataRoot, "zustand.json");
    public static string History => Path.Combine(DataRoot, "verlauf.jsonl");
    public static string Backups => Path.Combine(DataRoot, "Sicherungen");
    public static string ProgramUpdate => Path.Combine(DataRoot, "programm-update.json");
    /// <summary>Hinterlässt das Hilfsprogramm, wenn es zur alten Version zurückwechseln musste.</summary>
    public static string ProgramUpdateFailure => Path.Combine(DataRoot, "programm-update-fehler.txt");
    public static string ProgramUpdateLog => Path.Combine(DataRoot, "programm-update.log");
    public static string Vendor => Path.Combine(DataRoot, "Hersteller");

    /// <summary>
    /// Nur SYSTEM und Administratoren dürfen schreiben, normale Nutzer nur lesen.
    /// Sonst könnte jemand eine Sicherung austauschen, die der Dienst später mit Systemrechten installiert.
    /// </summary>
    public static void SecureDataRoot()
    {
        var dir = Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(Backups);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        dir.SetAccessControl(security);
    }
}
