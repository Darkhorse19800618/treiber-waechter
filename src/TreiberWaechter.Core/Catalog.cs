using System.Security.Cryptography;
using System.Text.Json;

namespace TreiberWaechter.Core;

/// <summary>
/// Die signierte Treiberliste für Herstellertreiber (Lastenheft Abschnitt 6, N11).
/// Ein Prüfdienst sucht bei den Herstellern, prüft die Pakete und veröffentlicht diese Liste.
/// Der Treiber-Wächter liest nur die Liste und lädt Pakete ausschließlich von den Herstellerservern.
/// </summary>
public sealed record DriverCatalog
{
    public int SchemaVersion { get; init; } = 1;
    public DateTime CreatedUtc { get; init; }
    /// <summary>Ältere Listen werden abgelehnt, damit niemand eine veraltete Liste unterschieben kann.</summary>
    public DateTime ExpiresUtc { get; init; }
    public List<CatalogEntry> Entries { get; init; } = [];
    /// <summary>Paket-Prüfsummen, die nie installiert werden dürfen (z. B. zurückgezogene Treiber).</summary>
    public List<string> BlockedSha256 { get; init; } = [];
}

public sealed record CatalogEntry
{
    /// <summary>Stabile Kennung, z. B. "nvidia-display-32.0.15.6636".</summary>
    public required string Id { get; init; }
    public required string Vendor { get; init; }
    public required string Title { get; init; }
    /// <summary>Hardware-IDs, für die das Paket laut seiner INF-Datei gedacht ist.</summary>
    public List<string> HardwareIds { get; init; } = [];
    public required string DriverVersion { get; init; }
    public DateTime DriverDate { get; init; }
    public DateTime PublishedUtc { get; init; }
    /// <summary>Download direkt beim Hersteller (nur HTTPS, nur freigegebene Server).</summary>
    public required string Url { get; init; }
    public required string Sha256 { get; init; }
    public long Size { get; init; }
    /// <summary>zip oder cab.</summary>
    public string PackageType { get; init; } = "zip";
    /// <summary>Pfad der INF-Datei innerhalb des Pakets.</summary>
    public required string InfPath { get; init; }
    public bool IsBeta { get; init; }
    /// <summary>Kleinste Windows-Build-Nummer (19045 = Windows 10 22H2).</summary>
    public int MinOsBuild { get; init; } = 19045;

    /// <summary>Letzter passender Windows-Build, wenn der Hersteller für neuere Windows-Versionen eine eigene Fassung liefert.</summary>
    public int? MaxOsBuild { get; init; }
    public string Architecture { get; init; } = "x64";
}

public static class CatalogRules
{
    /// <summary>zip, cab, oder 7z-exe: 7-Zip-Archiv mit Startprogramm (NVIDIA), das nur entpackt und nie ausgeführt wird.</summary>
    public static readonly string[] SupportedPackageTypes = ["zip", "cab", "7z-exe"];

    /// <summary>
    /// Nur offizielle Downloadserver der Hersteller. Eine Liste mit anderen Adressen wird abgelehnt,
    /// auch wenn sie richtig signiert ist (N03: keine Treiberportale, keine Spiegelserver).
    /// </summary>
    public static readonly string[] AllowedHosts =
    [
        "nvidia.com", "amd.com", "intel.com", "realtek.com", "logitech.com", "tp-link.com",
        "hp.com", "canon.com", "epson.com", "brother.com", "lenovo.com", "dell.com", "asus.com", "msi.com",
        "download.windowsupdate.com", "catalog.update.microsoft.com",
    ];

    public static bool IsAllowedUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort) return false;
        var host = uri.IdnHost.ToLowerInvariant();
        return AllowedHosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal));
    }

    /// <summary>Verhindert, dass ein Pfad im Paket aus dem Entpackordner herausführt.</summary>
    public static bool IsSafeRelativePath(string path) =>
        !string.IsNullOrWhiteSpace(path) && !Path.IsPathRooted(path) && !path.Contains(':') && path[0] is not ('\\' or '/') &&
        !path.Replace('\\', '/').Split('/').Any(p => p is ".." or "") && path.EndsWith(".inf", StringComparison.OrdinalIgnoreCase);

    /// <summary>Gibt den Grund zurück, warum ein Eintrag unbrauchbar ist, oder null.</summary>
    public static string? Validate(CatalogEntry e, int osBuild, ISet<string> blocked)
    {
        if (!IsAllowedUrl(e.Url)) return "Downloadadresse ist kein freigegebener Herstellerserver.";
        if (e.Sha256.Length != 64 || !e.Sha256.All(Uri.IsHexDigit)) return "Ungültige Prüfsumme.";
        if (blocked.Contains(e.Sha256.ToLowerInvariant())) return "Paket ist gesperrt.";
        if (!SupportedPackageTypes.Contains(e.PackageType, StringComparer.OrdinalIgnoreCase)) return "Pakettyp wird nicht unterstützt.";
        if (!IsSafeRelativePath(e.InfPath)) return "Ungültiger INF-Pfad.";
        if (!string.Equals(e.Architecture, "x64", StringComparison.OrdinalIgnoreCase)) return "Falsche Architektur.";
        if (osBuild < e.MinOsBuild) return "Windows-Version zu alt.";
        if (osBuild > e.MaxOsBuild) return "Nur für ältere Windows-Versionen.";
        if (DriverVersion.Parse(e.DriverVersion) is null) return "Ungültige Versionsnummer.";
        if (e.HardwareIds.Count == 0) return "Keine Hardware-IDs.";
        return null;
    }

    /// <summary>Macht aus der Liste Angebote für die Geräte dieses PCs.</summary>
    public static List<DriverOffer> ToOffers(string sourceId, DriverCatalog catalog, IReadOnlyList<DeviceInfo> devices, int osBuild, Action<string>? log = null)
    {
        var blocked = catalog.BlockedSha256.Select(h => h.ToLowerInvariant()).ToHashSet();
        var offers = new List<DriverOffer>();
        foreach (var entry in catalog.Entries)
        {
            // Je Gerät zählt seine genaueste ID, die in der INF steht. Allgemeine Klassen-IDs zählen nicht (siehe MatchIds).
            var ids = new HashSet<string>(entry.HardwareIds, StringComparer.OrdinalIgnoreCase);
            var matching = devices.Select(d => (Device: d, Id: MatchIds(d).FirstOrDefault(ids.Contains)))
                .Where(x => x.Id is not null && !IsMeantForOtherSubsystems(x.Id, ids)).ToList();
            if (matching.Count == 0) continue;
            if (Validate(entry, osBuild, blocked) is { } problem)
            {
                log?.Invoke($"Eintrag {entry.Id} verworfen: {problem}");
                continue;
            }
            foreach (var id in matching.Select(m => m.Id!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                offers.Add(new DriverOffer
                {
                    SourceId = sourceId,
                    OfferId = entry.Id,
                    Title = entry.Title,
                    HardwareId = id,
                    Provider = entry.Vendor,
                    DriverDate = entry.DriverDate,
                    DriverVersion = entry.DriverVersion,
                    PublishedAt = entry.PublishedUtc,
                    IsBeta = entry.IsBeta,
                });
            }
        }
        return offers;
    }

    /// <summary>
    /// Die IDs eines Geräts, über die ein Listeneintrag passen darf, genaueste zuerst: alle Hardware-IDs und von den
    /// kompatiblen IDs nur die des Chips selbst. Windows führt z. B. PCI\VEN_8086&amp;DEV_5916 (ohne SUBSYS) nur als
    /// kompatible ID; allgemeine Klassen-IDs wie PCI\CC_0300 oder HID_DEVICE_SYSTEM_MOUSE passen dagegen auf viele
    /// fremde Geräte und zählen nie.
    /// </summary>
    public static IEnumerable<string> MatchIds(DeviceInfo device) =>
        device.HardwareIds.Concat(device.CompatibleIds.Where(IsChipSpecific));

    public static bool IsChipSpecific(string id) =>
        (id.Contains("VEN_", StringComparison.OrdinalIgnoreCase) && id.Contains("DEV_", StringComparison.OrdinalIgnoreCase)) ||
        (id.Contains("VID_", StringComparison.OrdinalIgnoreCase) && id.Contains("PID_", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Ein Paket, das eine Chip-ID nur für bestimmte Baugruppen anderer Hersteller nennt (SUBSYS_…), ist für deren
    /// Geräte angepasst, zum Beispiel ein Dell-Soundtreiber. Passt es auf dieses Gerät nur über die allgemeine Chip-ID,
    /// wird es nicht angeboten.
    /// </summary>
    public static bool IsMeantForOtherSubsystems(string matchedId, ISet<string> entryIds)
    {
        if (matchedId.Contains("&SUBSYS_", StringComparison.OrdinalIgnoreCase)) return false;
        var rev = matchedId.IndexOf("&REV_", StringComparison.OrdinalIgnoreCase);
        var chip = (rev >= 0 ? matchedId[..rev] : matchedId) + "&SUBSYS_";
        return entryIds.Any(h => h.StartsWith(chip, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Prüft die Signatur der Treiberliste (ECDSA P-256 mit SHA-256).</summary>
public static class CatalogSignature
{
    public static DriverCatalog Verify(byte[] catalogBytes, byte[] signature, string publicKeyPem, DateTime nowUtc)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(publicKeyPem);
        if (!key.VerifyData(catalogBytes, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence) &&
            !key.VerifyData(catalogBytes, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CatalogException("Die Signatur der Treiberliste ist ungültig.");

        var catalog = JsonSerializer.Deserialize<DriverCatalog>(catalogBytes, Json.Options)
                      ?? throw new CatalogException("Die Treiberliste ist leer.");
        if (catalog.SchemaVersion != 1) throw new CatalogException($"Unbekanntes Listenformat {catalog.SchemaVersion}.");
        if (catalog.ExpiresUtc < nowUtc) throw new CatalogException("Die Treiberliste ist abgelaufen.");
        if (catalog.CreatedUtc > nowUtc.AddDays(1)) throw new CatalogException("Die Treiberliste hat ein Datum in der Zukunft.");
        return catalog;
    }

    public static byte[] Sign(byte[] catalogBytes, ECDsa privateKey) =>
        privateKey.SignData(catalogBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
}

public sealed class CatalogException(string message) : Exception(message);
