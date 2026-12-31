namespace TreiberWaechter.Core;

/// <summary>Ein Treiber, den der Treiber-Wächter selbst installiert hat. Grundlage, um fremde Wechsel zu erkennen.</summary>
public sealed record InstalledRecord
{
    public required string InstanceId { get; init; }
    public required string OfferKey { get; init; }
    public required string Version { get; init; }
    public DateTime? Date { get; init; }
    /// <summary>Hardware-ID, über die Windows den Treiber zugeordnet hat.</summary>
    public string? MatchedHardwareId { get; init; }
    public DateTime InstalledAt { get; init; }
    /// <summary>Die ältere Version, die jemand anderes danach eingerichtet hat. Leer = kein Konflikt.</summary>
    public string? ReplacedByVersion { get; init; }
    public string? ConflictNote { get; init; }
}

public enum ExternalChange
{
    /// <summary>Der Treiber ist noch der vom Treiber-Wächter installierte.</summary>
    Keiner,
    /// <summary>Jemand anderes hat eine neuere oder besser passende Version eingerichtet; nichts zu entscheiden.</summary>
    Abgeloest,
    /// <summary>Jemand anderes ist auf eine ältere Version gewechselt. Ohne Entscheidung würden die Treiber hin und her wechseln.</summary>
    Konflikt,
}

/// <summary>Erkennt, wenn Windows Update oder ein anderes Programm einen Treiber wieder austauscht (Lastenheft Abschnitt 7, Risiken).</summary>
public static class DriverConflicts
{
    public static ExternalChange Classify(InstalledRecord ours, DeviceInfo device)
    {
        // Ohne Treiber gibt es keine fremde Version; das Gerät wird normal versorgt.
        if (device.Driver?.Version is not { } current || SameVersion(current, ours.Version)) return ExternalChange.Keiner;
        var asOffer = new DriverOffer
        {
            SourceId = "", OfferId = "", Title = "", DriverVersion = ours.Version, DriverDate = ours.Date,
            HardwareId = ours.MatchedHardwareId ?? device.Driver.MatchedHardwareId ?? "",
        };
        return DriverVersion.IsNewer(asOffer, device.Driver) && !UpdatePlanner.InstalledMatchesMoreSpecifically(device, asOffer)
            ? ExternalChange.Konflikt
            : ExternalChange.Abgeloest;
    }

    public static bool SameVersion(string? a, string? b) =>
        DriverVersion.Parse(a) is { } va && DriverVersion.Parse(b) is { } vb ? va == vb : string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
