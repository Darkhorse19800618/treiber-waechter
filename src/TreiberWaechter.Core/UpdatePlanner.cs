namespace TreiberWaechter.Core;

/// <summary>
/// Entscheidet für ein Gerät und ein gefundenes Angebot, was passieren soll.
/// Reine Logik ohne Systemzugriff, damit sie vollständig getestet werden kann.
/// </summary>
public static class UpdatePlanner
{
    public static UpdateDecision Decide(
        DeviceInfo device,
        DriverOffer offer,
        Settings settings,
        DateTime nowUtc,
        IReadOnlySet<string> approvedOfferKeys,
        DateTime? firstSeenUtc = null)
    {
        if (settings.IsDeviceExcluded(device.InstanceId))
            return new(DecisionKind.Uebersprungen, "Gerät ist von Updates ausgeschlossen.");

        if (settings.IsOfferExcluded(device.InstanceId, offer))
            return new(DecisionKind.Uebersprungen, "Diese Treiberversion ist ausgeschlossen.");

        if (offer.IsBeta && !settings.IsBetaAllowed(device.InstanceId))
            return new(DecisionKind.Uebersprungen, "Beta-Treiber sind für dieses Gerät nicht erlaubt.");

        if (!DriverVersion.IsNewer(offer, device.Driver))
            return new(DecisionKind.Uebersprungen, "Der installierte Treiber ist gleich alt oder neuer.");

        var approved = approvedOfferKeys.Contains(offer.Key);

        // Eine Vorabversion wird nie von selbst installiert, auch nicht im Automatikmodus (F18).
        if (offer.IsBeta && !approved)
            return new(DecisionKind.FreigabeNoetig, "Beta-Treiber (Vorabversion). Er wird nur installiert, wenn du auf „Jetzt installieren“ klickst.");

        // In den anderen Modi wird ohnehin nichts von selbst installiert; dort sofort melden statt eine Automatik anzukündigen.
        var mode = settings.ModeFor(device.DeviceClass);

        // Die Wartezeit gilt nur für die automatische Installation. Wer ausdrücklich freigibt, entscheidet selbst.
        // Sie läuft ab dem ersten Fund auf diesem PC, frühestens aber ab der Veröffentlichung des Treibers.
        if (!approved && mode == UpdateMode.Automatisch && settings.WaitDays > 0)
        {
            var since = new[] { offer.PublishedAt ?? offer.DriverDate, firstSeenUtc }.Max();
            if (since is null)
                return new(DecisionKind.Zurueckgehalten, "Veröffentlichungsdatum unbekannt, daher keine automatische Installation.");
            var until = since.Value.AddDays(settings.WaitDays);
            if (until > nowUtc)
                return new(DecisionKind.Zurueckgehalten,
                    $"Automatische Installation ab {until.ToLocalTime():dd.MM.yyyy HH:mm} Uhr, vorher über „Installieren“ selbst freigeben.", until);
        }

        if (approved) return new(DecisionKind.Installieren, "Vom Nutzer freigegeben.");

        return mode switch
        {
            UpdateMode.Automatisch => new(DecisionKind.Installieren, "Automatikmodus."),
            UpdateMode.NachFreigabe => new(DecisionKind.FreigabeNoetig, "Wartet auf Freigabe."),
            _ => new(DecisionKind.NurMelden, "Modus „Nur melden“."),
        };
    }

    /// <summary>
    /// Wählt aus mehreren Angeboten für ein Gerät das beste: ranghöchste Quelle zuerst,
    /// dann das neueste. Angebote, die nicht neuer sind, fallen weg.
    /// </summary>
    public static DriverOffer? PickBest(DeviceInfo device, IEnumerable<DriverOffer> offers, Func<string, int> sourceRank)
    {
        return offers
            .Where(o => device.Matches(o.HardwareId))
            .Where(o => DriverVersion.IsNewer(o, device.Driver))
            .Where(o => !InstalledMatchesMoreSpecifically(device, o))
            .OrderBy(o => sourceRank(o.SourceId))
            // Wie Windows: ein Treiber für die genauere Hardware-ID geht vor (Baugruppe vor allgemeinem Chip).
            .ThenBy(o => Specificity(device, o.HardwareId))
            .ThenByDescending(o => o.DriverDate ?? DateTime.MinValue)
            .ThenByDescending(o => DriverVersion.Parse(o.DriverVersion) ?? new Version(0, 0))
            .FirstOrDefault();
    }

    /// <summary>
    /// Passt der installierte Treiber über eine genauere ID als das Angebot (z. B. ein Lenovo-Treiber über die
    /// Baugruppe, der allgemeine Intel-Treiber nur über den Chip), behält Windows den installierten, auch wenn der
    /// neue jünger ist. Solche Angebote ließen sich nur erzwingen; das tut der Treiber-Wächter nicht.
    /// </summary>
    public static bool InstalledMatchesMoreSpecifically(DeviceInfo device, DriverOffer offer) =>
        device.Driver?.MatchedHardwareId is { Length: > 0 } installed &&
        Specificity(device, installed) < Specificity(device, offer.HardwareId);

    /// <summary>Das neueste neuere Angebot, das nur deshalb nicht angeboten wird, weil der installierte Treiber genauer passt.</summary>
    public static DriverOffer? NewerButLessSpecific(DeviceInfo device, IEnumerable<DriverOffer> offers) =>
        offers.Where(o => device.Matches(o.HardwareId) && DriverVersion.IsNewer(o, device.Driver) && InstalledMatchesMoreSpecifically(device, o))
            .OrderByDescending(o => DriverVersion.Parse(o.DriverVersion) ?? new Version(0, 0))
            .FirstOrDefault();

    private static int Specificity(DeviceInfo device, string hardwareId)
    {
        var i = 0;
        foreach (var id in CatalogRules.MatchIds(device))
        {
            if (string.Equals(id, hardwareId, StringComparison.OrdinalIgnoreCase)) return i;
            i++;
        }
        return int.MaxValue;
    }

    public static DeviceState StateFor(DeviceInfo device, UpdateDecision? decision, Settings settings)
    {
        if (settings.IsDeviceExcluded(device.InstanceId)) return DeviceState.Ausgeschlossen;
        if (device.DisplayOnly) return DeviceState.NurAnzeige;
        if (device.HasProblem && device.Driver is null) return DeviceState.KeinTreiber;
        if (device.HasProblem) return DeviceState.Problem;
        return decision?.Kind switch
        {
            DecisionKind.Installieren or DecisionKind.NurMelden => DeviceState.UpdateVerfuegbar,
            DecisionKind.FreigabeNoetig => DeviceState.FreigabeNoetig,
            DecisionKind.Zurueckgehalten => DeviceState.Wartezeit,
            DecisionKind.Konflikt => DeviceState.Konflikt,
            DecisionKind.BekanntesProblem => DeviceState.BekanntesProblem,
            _ => DeviceState.Aktuell,
        };
    }
}
