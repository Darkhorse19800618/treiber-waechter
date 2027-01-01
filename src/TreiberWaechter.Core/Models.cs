namespace TreiberWaechter.Core;

/// <summary>Ein erkanntes Gerät (Hardware oder angeschlossene Peripherie).</summary>
public sealed record DeviceInfo
{
    /// <summary>Eindeutige Geräteinstanz, z. B. PCI\VEN_10DE&amp;DEV_2684\4&amp;...</summary>
    public required string InstanceId { get; init; }
    public required string Name { get; init; }
    /// <summary>Geräteklasse laut Windows, z. B. Display, Printer, Camera, HIDClass.</summary>
    public string DeviceClass { get; init; } = "";
    public string? Manufacturer { get; init; }
    public IReadOnlyList<string> HardwareIds { get; init; } = [];
    public IReadOnlyList<string> CompatibleIds { get; init; } = [];
    /// <summary>Windows-Problemcode (ConfigManagerErrorCode). 0 = Gerät arbeitet normal.</summary>
    public int ProblemCode { get; init; }
    public InstalledDriver? Driver { get; init; }

    public bool HasProblem => ProblemCode != 0;

    /// <summary>Wird erkannt und angezeigt, aber nie aktualisiert (Netzwerkdrucker, siehe NetworkPrinters).</summary>
    public bool DisplayOnly { get; init; }

    public bool Matches(string hardwareId) => !DisplayOnly && (
        HardwareIds.Any(h => string.Equals(h, hardwareId, StringComparison.OrdinalIgnoreCase)) ||
        CompatibleIds.Any(h => string.Equals(h, hardwareId, StringComparison.OrdinalIgnoreCase)));
}

/// <summary>Der aktuell installierte Treiber eines Geräts.</summary>
public sealed record InstalledDriver
{
    public string? Version { get; init; }
    public DateTime? Date { get; init; }
    public string? Provider { get; init; }
    /// <summary>INF-Name im Treiberspeicher, z. B. oem42.inf oder usbxhci.inf.</summary>
    public string? InfName { get; init; }
    public bool IsSigned { get; init; }
    /// <summary>Die Hardware-ID, über die Windows diesen Treiber zugeordnet hat.</summary>
    public string? MatchedHardwareId { get; init; }

    public bool IsThirdParty => InfName?.StartsWith("oem", StringComparison.OrdinalIgnoreCase) == true;
}

/// <summary>Ein in einer Treiberquelle gefundener Treiber.</summary>
public sealed record DriverOffer
{
    public required string SourceId { get; init; }
    /// <summary>Eindeutige Kennung innerhalb der Quelle (bei Windows Update die UpdateID).</summary>
    public required string OfferId { get; init; }
    public required string Title { get; init; }
    public required string HardwareId { get; init; }
    public string? Provider { get; init; }
    public string? Model { get; init; }
    public string? DriverClass { get; init; }
    public DateTime? DriverDate { get; init; }
    public string? DriverVersion { get; init; }
    /// <summary>Zeitpunkt, ab dem die Quelle diese Version verteilt. Grundlage der Wartezeit.</summary>
    public DateTime? PublishedAt { get; init; }
    public bool IsBeta { get; init; }

    /// <summary>Schlüssel, der eine bestimmte Treiberversion eines Geräts eindeutig benennt.</summary>
    public string Key => $"{SourceId}:{OfferId}";
}

public enum UpdateMode
{
    /// <summary>Updates werden nach der Wartezeit ohne Rückfrage installiert.</summary>
    Automatisch,
    /// <summary>Updates werden gemeldet und nach Klick installiert.</summary>
    NachFreigabe,
    /// <summary>Updates werden nur gemeldet.</summary>
    NurMelden,
}

public enum DecisionKind
{
    Installieren,
    FreigabeNoetig,
    NurMelden,
    Zurueckgehalten,
    Uebersprungen,
    /// <summary>Windows Update oder ein anderes Programm hat diese Version wieder ersetzt; der Nutzer entscheidet.</summary>
    Konflikt,
    /// <summary>Zu dieser Version ist ein Problem bekannt (F19); der Nutzer entscheidet.</summary>
    BekanntesProblem,
}

public sealed record UpdateDecision(DecisionKind Kind, string Reason, DateTime? HeldUntil = null);

/// <summary>Zustand eines Geräts, wie ihn die Oberfläche anzeigt.</summary>
public enum DeviceState
{
    Aktuell,
    UpdateVerfuegbar,
    Wartezeit,
    FreigabeNoetig,
    Problem,
    KeinTreiber,
    Ausgeschlossen,
    /// <summary>Ein anderer hat den installierten Treiber gegen einen älteren getauscht.</summary>
    Konflikt,
    /// <summary>Update gefunden, zu dem ein Problem bekannt ist.</summary>
    BekanntesProblem,
    /// <summary>Gerät wird angezeigt, aber nicht vom Treiber-Wächter aktualisiert (Netzwerkdrucker).</summary>
    NurAnzeige,
}

public enum InstallResult
{
    Installiert,
    NeustartNoetig,
    Fehlgeschlagen,
}

/// <param name="NotApplicable">Das Paket enthält für dieses Gerät gar keinen Treiber; ein neuer Versuch ist sinnlos.</param>
/// <param name="Rejected">Das Paket hat eine Prüfung nicht bestanden (Signatur, Prüfsumme, Sperrliste, Adresse) und wurde nicht installiert.</param>
public sealed record InstallOutcome(InstallResult Result, string Message, bool NotApplicable = false, bool Rejected = false)
{
    public static InstallOutcome Reject(string reason) => new(InstallResult.Fehlgeschlagen, reason, Rejected: true);
}

/// <summary>Gesicherter Treiberstand eines Geräts vor einer Installation.</summary>
public sealed record BackupRecord
{
    public required string BackupId { get; init; }
    public required string InstanceId { get; init; }
    public required string DeviceName { get; init; }
    public required string HardwareId { get; init; }
    /// <summary>Vollständiger Pfad zur gesicherten INF-Datei.</summary>
    public required string InfPath { get; init; }
    public string? Version { get; init; }
    public DateTime? Date { get; init; }
    public DateTime CreatedAt { get; init; }
    /// <summary>Welches Angebot diesen Stand ersetzt hat (für den Ausschluss nach einem Rollback).</summary>
    public string? ReplacedByOfferKey { get; init; }
    public string? ReplacedByVersion { get; init; }
    /// <summary>INF-Name des neuen Treibers im Treiberspeicher, falls bekannt.</summary>
    public string? ReplacedByInfName { get; init; }
}

/// <summary>Eine gerade laufende Installation. Steht sie beim Start des Dienstes noch da, wurde sie unterbrochen (Stromausfall, Absturz).</summary>
public sealed record RunningInstall(PendingVerification Check, BackupRecord? Backup);

/// <summary>Eine Kontrolle, die nach einem Neustart nachgeholt werden muss.</summary>
public sealed record PendingVerification
{
    public required string InstanceId { get; init; }
    public required string DeviceName { get; init; }
    public required string OfferKey { get; init; }
    public string? NewVersion { get; init; }
    public string? OldVersion { get; init; }
    public string? BackupId { get; init; }
    public bool WasWorkingBefore { get; init; }
    public DateTime InstalledAt { get; init; }
}
