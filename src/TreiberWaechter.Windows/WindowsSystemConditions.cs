using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using TreiberWaechter.Core;
using Windows.Networking.Connectivity;

namespace TreiberWaechter.Windows;

/// <summary>Liest Akku, Netz, CPU-Last und (über die Infobereich-App) ob der Nutzer gerade spielt.</summary>
public sealed partial class WindowsSystemConditions : ISystemConditions
{
    private static readonly TimeSpan BusyReportValidity = TimeSpan.FromMinutes(3);
    private DateTime _busyReportedAt = DateTime.MinValue;
    private volatile bool _busy;

    /// <summary>Die Infobereich-App meldet regelmäßig, ob Vollbild/Spiel/Präsentation läuft.</summary>
    public void ReportUserBusy(bool busy)
    {
        _busy = busy;
        _busyReportedAt = DateTime.UtcNow;
    }

    public SystemSnapshot Read()
    {
        var (onBattery, percent) = Power();
        return new SystemSnapshot
        {
            IsOnline = NetworkInterface.GetIsNetworkAvailable(),
            OnBattery = onBattery,
            BatteryPercent = percent,
            IsMeteredConnection = IsMetered(),
            CpuLoadPercent = CpuLoad(),
            UserBusy = _busy && DateTime.UtcNow - _busyReportedAt < BusyReportValidity,
            WindowsUpdateBusy = WindowsUpdateActivity.IsInstalling(),
        };
    }

    private static (bool OnBattery, int? Percent) Power()
    {
        if (!GetSystemPowerStatus(out var s)) return (false, null);
        var hasBattery = s.BatteryFlag != 128 && s.BatteryFlag != 255; // 128 = kein Akku, 255 = unbekannt
        int? percent = hasBattery && s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : null;
        return (s.ACLineStatus == 0, percent);
    }

    private static bool IsMetered()
    {
        try
        {
            var cost = NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost();
            return cost is not null && (cost.NetworkCostType is NetworkCostType.Fixed or NetworkCostType.Variable || cost.OverDataLimit);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>CPU-Last über eine Sekunde gemessen.</summary>
    private static double CpuLoad()
    {
        if (!GetSystemTimes(out var idle1, out var kernel1, out var user1)) return 0;
        Thread.Sleep(1000);
        if (!GetSystemTimes(out var idle2, out var kernel2, out var user2)) return 0;
        var idle = idle2 - idle1;
        var total = (kernel2 - kernel1) + (user2 - user1); // Kernelzeit enthält die Leerlaufzeit.
        return total <= 0 ? 0 : Math.Clamp(100.0 * (total - idle) / total, 0, 100);
    }

    /// <summary>Zeitpunkt des letzten Systemstarts (für die Kontrolle nach Neustart).</summary>
    public static DateTime BootTimeUtc() => DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);
}
