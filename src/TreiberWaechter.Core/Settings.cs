namespace TreiberWaechter.Core;

/// <summary>Ein Ausschluss: ein ganzes Gerät oder nur eine bestimmte Treiberversion.</summary>
public sealed record Exclusion
{
    public required string InstanceId { get; init; }
    public string DeviceName { get; init; } = "";
    /// <summary>Leer = ganzes Gerät ausgeschlossen. Sonst nur dieses Angebot (Quelle:ID).</summary>
    public string? OfferKey { get; init; }
    public string? Version { get; init; }
    public string Reason { get; init; } = "";
    public DateTime CreatedAt { get; init; }
}

public sealed record Settings
{
    /// <summary>Standard laut Lastenheft: automatische Installation.</summary>
    public UpdateMode Mode { get; init; } = UpdateMode.Automatisch;

    /// <summary>Abweichender Modus je Geräteklasse (Schlüssel = Windows-Geräteklasse).</summary>
    public Dictionary<string, UpdateMode> ModeByClass { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Neue Versionen erst nach so vielen Tagen installieren (F12, Vorschlag 7).</summary>
    public int WaitDays { get; init; } = 7;

    /// <summary>Prüfintervall in Stunden (F04, Standard täglich).</summary>
    public int CheckIntervalHours { get; init; } = 24;

    /// <summary>Ohne Wiederherstellungspunkt nichts installieren (F07).</summary>
    public bool RequireRestorePoint { get; init; } = true;

    /// <summary>Suche und Download unterhalb dieses Akkustands pausieren (N08).</summary>
    public int MinBatteryPercentForSearch { get; init; } = 20;

    /// <summary>Im Akkubetrieb nur installieren, solange der Akku mindestens so voll ist (Pascal: 25 %). 101 = nie im Akkubetrieb.</summary>
    public int MinBatteryPercentForInstall { get; init; } = 25;

    /// <summary>Bei getakteten Verbindungen nicht suchen oder laden (N08).</summary>
    public bool PauseOnMeteredConnection { get; init; } = true;

    /// <summary>
    /// Bietet der PC-Hersteller für ein Gerät einen Treiber an, gilt nur dieser (Abschnitt 6: angepasste Treiber für Notebooks).
    /// </summary>
    public bool PreferPcManufacturer { get; init; }

    /// <summary>Der Treiber-Wächter hält sich selbst aktuell (F20).</summary>
    public bool AutoUpdateProgram { get; init; } = true;

    /// <summary>Geräte (Instanz-IDs), für die der Nutzer Beta-Treiber ausdrücklich erlaubt hat (F18). Sonst werden keine angeboten.</summary>
    public List<string> BetaDevices { get; init; } = [];

    public List<Exclusion> Exclusions { get; init; } = [];

    public UpdateMode ModeFor(string deviceClass) =>
        ModeByClass.TryGetValue(deviceClass ?? "", out var mode) ? mode : Mode;

    public bool IsBetaAllowed(string instanceId) => BetaDevices.Any(i => Same(i, instanceId));

    public bool IsDeviceExcluded(string instanceId) =>
        Exclusions.Any(e => e.OfferKey is null && Same(e.InstanceId, instanceId));

    public bool IsOfferExcluded(string instanceId, DriverOffer offer) =>
        Exclusions.Any(e => e.OfferKey is not null && Same(e.InstanceId, instanceId) &&
                            (string.Equals(e.OfferKey, offer.Key, StringComparison.OrdinalIgnoreCase) ||
                             // Dieselbe Version steht oft mehrfach in der Liste (ein Paket je Windows-Version).
                             (e.Version is { Length: > 0 } v && DriverVersion.Parse(v) is { } ev && ev == DriverVersion.Parse(offer.DriverVersion))));

    /// <summary>Bereinigt unsinnige Werte, damit eine kaputte Einstellungsdatei nichts Gefährliches bewirkt.</summary>
    public Settings Normalized() => this with
    {
        WaitDays = Math.Clamp(WaitDays, 0, 90),
        CheckIntervalHours = Math.Clamp(CheckIntervalHours, 1, 24 * 30),
        MinBatteryPercentForSearch = Math.Clamp(MinBatteryPercentForSearch, 0, 100),
        MinBatteryPercentForInstall = Math.Clamp(MinBatteryPercentForInstall, 10, 101),
        ModeByClass = new Dictionary<string, UpdateMode>(ModeByClass ?? [], StringComparer.OrdinalIgnoreCase),
        Exclusions = Exclusions ?? [],
        BetaDevices = BetaDevices ?? [],
    };

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
