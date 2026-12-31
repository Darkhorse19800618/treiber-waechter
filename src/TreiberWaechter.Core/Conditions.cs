namespace TreiberWaechter.Core;

/// <summary>Momentaufnahme des Systems, die bestimmt, ob jetzt gesucht oder installiert werden darf.</summary>
public sealed record SystemSnapshot
{
    public bool IsOnline { get; init; } = true;
    public bool OnBattery { get; init; }
    /// <summary>0 bis 100, null wenn kein Akku vorhanden.</summary>
    public int? BatteryPercent { get; init; }
    public bool IsMeteredConnection { get; init; }
    /// <summary>CPU-Auslastung in Prozent.</summary>
    public double CpuLoadPercent { get; init; }
    /// <summary>Der Nutzer spielt, schaut Vollbild oder präsentiert (meldet die Infobereich-App).</summary>
    public bool UserBusy { get; init; }
    /// <summary>Windows installiert gerade selbst Updates.</summary>
    public bool WindowsUpdateBusy { get; init; }
}

public static class ConditionsGuard
{
    public const double HighCpuPercent = 85;

    /// <summary>Darf jetzt gesucht und geladen werden? (N08)</summary>
    public static (bool Allowed, string Reason) CanSearch(SystemSnapshot s, Settings settings)
    {
        if (!s.IsOnline) return (false, "Keine Internetverbindung.");
        if (s.OnBattery && s.BatteryPercent is { } p && p < settings.MinBatteryPercentForSearch)
            return (false, $"Akkustand unter {settings.MinBatteryPercentForSearch} %.");
        if (s.IsMeteredConnection && settings.PauseOnMeteredConnection)
            return (false, "Getaktete Verbindung.");
        if (s.CpuLoadPercent >= HighCpuPercent) return (false, "Der PC ist gerade stark ausgelastet.");
        return (true, "");
    }

    /// <summary>Darf jetzt installiert werden? (F12: nie beim Spielen, im Vollbild oder bei knappem Akku)</summary>
    public static (bool Allowed, string Reason) CanInstall(SystemSnapshot s, Settings settings)
    {
        var search = CanSearch(s, settings);
        if (!search.Allowed) return search;
        if (s.OnBattery && (s.BatteryPercent is not { } level || level < settings.MinBatteryPercentForInstall))
            return (false, settings.MinBatteryPercentForInstall > 100 || s.BatteryPercent is null
                ? "Akkubetrieb."
                : $"Akkubetrieb mit weniger als {settings.MinBatteryPercentForInstall} % Akku.");
        if (s.UserBusy) return (false, "Vollbild, Spiel oder Präsentation läuft.");
        // Nie gleichzeitig mit Windows Update: sonst gewinnt zufällig, wer zuletzt fertig wird.
        if (s.WindowsUpdateBusy) return (false, "Windows Update installiert gerade etwas.");
        return (true, "");
    }
}
