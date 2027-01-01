using TreiberWaechter.Core;

namespace TreiberWaechter.Pruefdienst;

/// <summary>Was der Prüfdienst sich über ein Paket von Lauf zu Lauf merkt (gesehen.json im Zweig „liste“).</summary>
internal sealed record PackageRecord
{
    /// <summary>Wann der Hersteller oder die Katalogsuche das Paket zuletzt genannt hat.</summary>
    public DateTime LastSeenUtc { get; init; }
    /// <summary>Kennung der Microsoft-Sperrliste, gegen die das Paket geprüft wurde.</summary>
    public string Blocklist { get; init; } = "";
    public int MaxAgeYears { get; init; } = 2;
    /// <summary>Listeneinträge anderer Pakete mit demselben Inhalt. Solange es sie gibt, braucht dieses Paket keine eigenen.</summary>
    public List<string> DuplicateOf { get; init; } = [];
}

/// <summary>
/// Entscheidet, was aus der vorigen Liste übernommen wird. Die Katalogsuche liefert an manchen Tagen ohne Fehlermeldung
/// weniger Treffer; solche Pakete bleiben, solange es sie nachweislich noch gibt, höchstens aber <see cref="KeepUnseen"/>.
/// </summary>
internal sealed class PackageMemory(IReadOnlyDictionary<string, PackageRecord> previous, IEnumerable<CatalogEntry> previousEntries,
    DateTime previousListUtc, string blocklist, DateTime now)
{
    public static readonly TimeSpan KeepUnseen = TimeSpan.FromDays(14);

    private readonly Dictionary<string, PackageRecord> _previous = new(previous, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _previousMinOsBuild = previousEntries.GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First().MinOsBuild, StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, PackageRecord> Current { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Wurde das Paket gegen die heutige Sperrliste geprüft? Sonst wird es neu geladen und geprüft.</summary>
    public bool IsChecked(string key) => _previous.TryGetValue(key, out var r) && r.Blocklist == blocklist;

    /// <summary>Gleicher Inhalt für dieselben Windows-Versionen wie ein anderes Paket, das noch auf der Liste steht.</summary>
    public bool IsCoveredDuplicate(string key, int minOsBuild) => IsDuplicate(key, out var r) && Covers(r, minOsBuild);

    /// <summary>Das Paket, dessen Inhalt hier fehlt, weil ein anderes ihn mitbrachte, ist weg: neu laden.</summary>
    public bool LostItsDuplicate(string key, int minOsBuild) => IsDuplicate(key, out var r) && !Covers(r, minOsBuild);

    private bool IsDuplicate(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PackageRecord? record) =>
        _previous.TryGetValue(key, out record) && record.DuplicateOf.Count > 0;

    private bool Covers(PackageRecord record, int minOsBuild) =>
        record.DuplicateOf.All(id => _previousMinOsBuild.TryGetValue(id, out var build) && build == minOsBuild);

    public bool MayKeepUnseen(string key) =>
        now - (_previous.TryGetValue(key, out var r) ? r.LastSeenUtc : previousListUtc) <= KeepUnseen;

    public int MaxAgeYears(string key) => _previous.TryGetValue(key, out var r) ? r.MaxAgeYears : 2;

    /// <param name="seen">Heute von der Quelle genannt; sonst läuft die Frist weiter.</param>
    /// <param name="checkedNow">Heute geladen und gegen die Sperrliste geprüft; sonst gilt die frühere Prüfung.</param>
    public void Remember(string key, bool seen, bool checkedNow, int maxAgeYears)
    {
        var old = Current.GetValueOrDefault(key) ?? _previous.GetValueOrDefault(key);
        Current[key] = new PackageRecord
        {
            LastSeenUtc = seen ? now : old?.LastSeenUtc ?? previousListUtc,
            Blocklist = checkedNow ? blocklist : old?.Blocklist ?? "",
            MaxAgeYears = Current.ContainsKey(key) ? Math.Max(maxAgeYears, Current[key].MaxAgeYears) : maxAgeYears,
            DuplicateOf = checkedNow ? [] : old?.DuplicateOf ?? [],
        };
    }

    public void MarkDuplicate(string key, IEnumerable<string> coveredBy)
    {
        if (Current.TryGetValue(key, out var r)) Current[key] = r with { DuplicateOf = r.DuplicateOf.Union(coveredBy, StringComparer.OrdinalIgnoreCase).ToList() };
    }

    /// <summary>
    /// Woran doppelte Einträge zu erkennen sind. Die Windows-Version gehört dazu: Der Katalog führt dasselbe Paket oft
    /// einmal für Windows 10 und einmal für Windows 11, und ohne den ersten Eintrag fehlt der Treiber unter Windows 10.
    /// </summary>
    public static (string Sha256, string InfPath, int MinOsBuild) ContentKey(CatalogEntry entry) =>
        (entry.Sha256, entry.InfPath.ToLowerInvariant(), entry.MinOsBuild);

    public static int MinOsBuildOf(string products) => products.Contains("Windows 10", StringComparison.OrdinalIgnoreCase) ? 19045 : 22000;

    /// <summary>Kennung des Katalogpakets in einem Listeneintrag („muc2-{Kennung}-{INF}“), sonst null.</summary>
    public static string? UpdateIdOf(CatalogEntry entry) =>
        entry.Id.StartsWith("muc2-", StringComparison.OrdinalIgnoreCase) && entry.Id.Length > 41 ? entry.Id[5..41] : null;
}
