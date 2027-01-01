using System.Text.Json;

namespace TreiberWaechter.Core;

/// <summary>Anzeige-Daten eines Geräts für die Oberfläche.</summary>
public sealed record DeviceStatusDto
{
    public required string InstanceId { get; init; }
    public required string Name { get; init; }
    public string DeviceClass { get; init; } = "";
    public string? Manufacturer { get; init; }
    public string? Version { get; init; }
    public DateTime? DriverDate { get; init; }
    public string? Provider { get; init; }
    public string? HardwareId { get; init; }
    /// <summary>Ist der installierte Treiber gültig signiert? null = kein Treiber.</summary>
    public bool? IsSigned { get; init; }
    public DeviceState State { get; init; }
    public string? OfferKey { get; init; }
    public string? OfferTitle { get; init; }
    public string? OfferVersion { get; init; }
    public DateTime? OfferDate { get; init; }
    /// <summary>Das Angebot ist eine Vorabversion (F18).</summary>
    public bool OfferIsBeta { get; init; }
    /// <summary>Der Nutzer hat für dieses Gerät Beta-Treiber erlaubt.</summary>
    public bool BetaAllowed { get; init; }
    public string? Note { get; init; }
    /// <summary>Bekanntes Problem der angebotenen Version (F19).</summary>
    public ProblemNotice? OfferProblem { get; init; }
    /// <summary>Bekanntes Problem der installierten Version.</summary>
    public ProblemNotice? InstalledProblem { get; init; }
}

/// <summary>Was ein Prüflauf ergeben hat: Zusammenfassung und je Gerät installiert, fehlgeschlagen, zurückgesetzt …</summary>
public sealed record RunResultDto
{
    public DateTime FinishedUtc { get; init; }
    public bool Manual { get; init; }
    public string Summary { get; init; } = "";
    public List<HistoryEntry> Items { get; init; } = [];
}

public sealed record StatusDto
{
    public DateTime? LastCheckUtc { get; init; }
    public string? LastCheckResult { get; init; }
    public DateTime? NextCheckUtc { get; init; }
    public bool IsBusy { get; init; }
    public string? Activity { get; init; }
    /// <summary>Fortschritt der Installationen in Prozent, null wenn gerade nicht installiert wird.</summary>
    public int? ProgressPercent { get; init; }
    /// <summary>Warum Installationen gerade warten (z. B. „Akkubetrieb.“), sonst null.</summary>
    public string? InstallWaitReason { get; init; }
    /// <summary>Ergebnis des letzten Laufs, damit die Oberfläche eine deutliche Rückmeldung zeigen kann.</summary>
    public RunResultDto? LastRun { get; init; }
    public int PendingReboots { get; init; }
    /// <summary>Letzte Meldung der Selbstaktualisierung.</summary>
    public string? ProgramUpdateMessage { get; init; }
    public string ServiceVersion { get; init; } = "";
    public List<DeviceStatusDto> Devices { get; init; } = [];
}

/// <summary>Befehle der Oberfläche an den Dienst über die Named Pipe.</summary>
public static class Commands
{
    public const string Status = "status";
    public const string History = "verlauf";
    public const string GetSettings = "einstellungen-lesen";
    public const string SaveSettings = "einstellungen-speichern";
    public const string CheckNow = "jetzt-pruefen";
    public const string Approve = "freigeben";
    public const string ApproveAll = "alle-freigeben";
    public const string Backups = "sicherungen";
    public const string Rollback = "zuruecksetzen";
    public const string ExcludeDevice = "geraet-ausschliessen";
    public const string ExcludeOffer = "version-ausschliessen";
    public const string RemoveExclusion = "ausschluss-entfernen";
    public const string AllowBeta = "beta-erlauben";
    public const string UpdateProgram = "programm-aktualisieren";
    public const string UserBusy = "nutzer-beschaeftigt";
}

public sealed record PipeRequest(string Command, JsonElement? Data = null);

public sealed record PipeResponse(bool Ok, string? Message = null, JsonElement? Data = null)
{
    public static PipeResponse Success(object? data = null, string? message = null) =>
        new(true, message, data is null ? null : JsonSerializer.SerializeToElement(data, Json.Compact));

    public static PipeResponse Failure(string message) => new(false, message);
}

public sealed record ExcludeRequest(string InstanceId, string? OfferKey);

public sealed record BetaRequest(string InstanceId, bool Allowed);

public static class PipeNames
{
    public const string Service = "TreiberWaechter.Dienst";
}
