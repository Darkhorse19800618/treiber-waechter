using System.Runtime.InteropServices;

namespace TreiberWaechter.Windows;

/// <summary>Fragt Windows Update, ob es gerade installiert und was es installiert hat. Ändert nichts daran.</summary>
public static class WindowsUpdateActivity
{
    private const int OperationInstallation = 1;
    private const int ResultSucceeded = 2, ResultSucceededWithErrors = 3;
    private const int EntriesToRead = 200;

    /// <summary>Läuft gerade eine Installation durch Windows Update? Im Zweifel nein, damit nichts dauerhaft wartet.</summary>
    public static bool IsInstalling()
    {
        try
        {
            dynamic installer = Session().CreateUpdateInstaller();
            return (bool)installer.IsBusy;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return false;
        }
    }

    /// <summary>Steht im Updateverlauf von Windows seit <paramref name="sinceUtc"/> ein Treiber mit dieser Version, der nicht von uns kam?</summary>
    public static bool Installed(string version, DateTime sinceUtc)
    {
        dynamic searcher = Session().CreateUpdateSearcher();
        int total = searcher.GetTotalHistoryCount();
        if (total == 0) return false;
        dynamic history = searcher.QueryHistory(0, Math.Min(total, EntriesToRead));
        int count = history.Count;
        for (var i = 0; i < count; i++)
        {
            dynamic entry = history[i];
            if ((int)entry.Operation != OperationInstallation || (int)entry.ResultCode is not (ResultSucceeded or ResultSucceededWithErrors)) continue;
            if ((DateTime)entry.Date < sinceUtc) continue;
            if ((string?)entry.ClientApplicationID == WindowsUpdateDriverSource.ClientId) continue;
            if (Core.DriverConflicts.SameVersion(Core.DriverVersion.FromTitle((string?)entry.Title), version)) return true;
        }
        return false;
    }

    private static dynamic Session()
    {
        dynamic session = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.Session", throwOnError: true)!)!;
        session.ClientApplicationID = WindowsUpdateDriverSource.ClientId;
        return session;
    }
}
