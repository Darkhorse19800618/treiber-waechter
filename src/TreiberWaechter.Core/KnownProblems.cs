using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TreiberWaechter.Core;

/// <summary>Ein bekanntes Problem bestimmter Treiberversionen (F19), gepflegt in pruefdienst/probleme.json.</summary>
public sealed record KnownProblem
{
    /// <summary>Stabile Kennung, z. B. "nvidia-595.59".</summary>
    public required string Id { get; init; }
    /// <summary>Was passiert, in einem Satz ohne Fachwissen (N10).</summary>
    public required string Text { get; init; }
    /// <summary>Wo das Problem beschrieben ist (nur HTTPS).</summary>
    public required string Url { get; init; }
    /// <summary>true = Hersteller oder Microsoft bestätigt es, false = bisher nur Berichte von Nutzern.</summary>
    public bool Confirmed { get; init; }
    /// <summary>Name der Version, in der es behoben ist, z. B. "621.14".</summary>
    public string? FixedIn { get; init; }
    /// <summary>Anfänge der betroffenen Hardware-IDs, z. B. "PCI\VEN_10DE&amp;DEV_2B". So bleiben andere Geräte ohne falsche Warnung.</summary>
    public List<string> HardwareIds { get; init; } = [];
    /// <summary>Erste und letzte betroffene Treiberversion, beide eingeschlossen.</summary>
    public required string MinVersion { get; init; }
    public required string MaxVersion { get; init; }
    public int? MinOsBuild { get; init; }
    public int? MaxOsBuild { get; init; }

    public bool Affects(DeviceInfo device, string? driverVersion) =>
        DriverVersion.Parse(driverVersion) is { } v && v >= DriverVersion.Parse(MinVersion) && v <= DriverVersion.Parse(MaxVersion) &&
        device.HardwareIds.Concat(device.CompatibleIds).Any(id => HardwareIds.Any(p => id.StartsWith(p, StringComparison.OrdinalIgnoreCase)));

    public bool AffectsWindows(int osBuild) => osBuild >= (MinOsBuild ?? 0) && osBuild <= (MaxOsBuild ?? int.MaxValue);

    /// <summary>Grund, warum der Eintrag unbrauchbar ist, oder null.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || Id.Contains('|')) return "Ungültige Kennung.";
        if (string.IsNullOrWhiteSpace(Text)) return "Beschreibung fehlt.";
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return "Quelle ist keine HTTPS-Adresse.";
        // Mindestens Bus und Hersteller, sonst träfe der Eintrag fremde Geräte.
        if (HardwareIds.Count == 0 || HardwareIds.Any(h => h.Length < 12 || !h.Contains('\\'))) return "Hardware-IDs fehlen oder sind zu allgemein.";
        if (DriverVersion.Parse(MinVersion) is not { } min || DriverVersion.Parse(MaxVersion) is not { } max || min > max) return "Ungültiger Versionsbereich.";
        return null;
    }
}

public sealed record KnownProblemList
{
    public int SchemaVersion { get; init; } = 1;
    public DateTime CreatedUtc { get; init; }
    public List<KnownProblem> Problems { get; init; } = [];
    /// <summary>Kennungen gesperrter Treiberquellen, z. B. "hp", wenn eine Quelle wiederholt fehlerhafte Pakete liefert.</summary>
    public List<string> BlockedSources { get; init; } = [];
}

/// <summary>Kurzfassung für die Oberfläche. Nur einfache Felder, damit sich zwei Stände vergleichen lassen.</summary>
public sealed record ProblemNotice(string Id, string Text, string Url)
{
    public static ProblemNotice From(KnownProblem p) => new(p.Id,
        $"{p.Text.Trim()} ({(p.Confirmed ? "offiziell bestätigt" : "von Nutzern gemeldet, nicht offiziell bestätigt")}{(p.FixedIn is null ? "" : $"; behoben ab {p.FixedIn}")})", p.Url);
}

/// <summary>Liefert die bekannten Probleme, die für das Windows dieses PCs gelten.</summary>
public interface IKnownProblemSource
{
    /// <param name="online">false = nur die zuletzt geladene Liste, ohne Netzzugriff.</param>
    Task<IReadOnlyList<KnownProblem>> LoadAsync(bool online, CancellationToken ct);
    /// <summary>Gesperrte Treiberquellen laut der zuletzt geladenen Liste.</summary>
    IReadOnlyCollection<string> BlockedSources => [];
}

public static class KnownProblemConfig
{
    public const string Url = "https://raw.githubusercontent.com/Darkhorse19800618/treiber-waechter/probleme/bekannte-probleme.json";
}

public static class KnownProblemSignature
{
    // Eigener Vorspann, damit sich signierte Dateien nicht gegeneinander austauschen lassen (siehe ProgramReleaseSignature).
    private static readonly byte[] Context = Encoding.UTF8.GetBytes("TreiberWaechter-Probleme-v1\n");

    public static string Sign(KnownProblemList list, ECDsa privateKey)
    {
        foreach (var p in list.Problems)
            if (p.Validate() is { } error) throw new CatalogException($"{p.Id}: {error}");
        if (list.Problems.DistinctBy(p => p.Id).Count() != list.Problems.Count) throw new CatalogException("Eine Kennung kommt doppelt vor.");
        var data = JsonSerializer.SerializeToUtf8Bytes(list, Json.Compact);
        var signature = privateKey.SignData((byte[])[.. Context, .. data], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return JsonSerializer.Serialize(new SignedProgramRelease(Convert.ToBase64String(data), Convert.ToBase64String(signature)), Json.Options);
    }

    public static KnownProblemList Verify(string signedJson, string publicKeyPem)
    {
        try
        {
            var signed = JsonSerializer.Deserialize<SignedProgramRelease>(signedJson, Json.Options);
            if (signed?.Data is null || signed.Signature is null) throw new CatalogException("Die Problemliste ist unvollständig.");
            var data = Convert.FromBase64String(signed.Data);
            using var key = ECDsa.Create();
            key.ImportFromPem(publicKeyPem);
            if (!key.VerifyData((byte[])[.. Context, .. data], Convert.FromBase64String(signed.Signature), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                throw new CatalogException("Die Signatur der Problemliste ist ungültig.");
            var list = JsonSerializer.Deserialize<KnownProblemList>(data, Json.Compact) ?? throw new CatalogException("Die Problemliste ist leer.");
            if (list.SchemaVersion != 1) throw new CatalogException($"Unbekanntes Format {list.SchemaVersion} der Problemliste.");
            // Ein einzelner unbrauchbarer Eintrag soll die übrigen Warnungen nicht verhindern.
            return list with { Problems = list.Problems.Where(p => p.Validate() is null).ToList() };
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new CatalogException("Die Problemliste ist nicht lesbar.");
        }
    }
}

/// <summary>Lädt die signierte Problemliste und behält die letzte gültige Fassung für Zeiten ohne Netz.</summary>
public sealed class KnownProblemStore(string cachePath, int osBuild, Func<CancellationToken, Task<string>> download, string publicKeyPem, Action<string>? log = null) : IKnownProblemSource
{
    public IReadOnlyCollection<string> BlockedSources { get; private set; } = [];

    public async Task<IReadOnlyList<KnownProblem>> LoadAsync(bool online, CancellationToken ct)
    {
        var list = ReadCache();
        if (online)
        {
            try
            {
                var text = await download(ct);
                var fresh = KnownProblemSignature.Verify(text, publicKeyPem);
                // Eine ältere, ebenfalls gültig signierte Liste darf neuere Warnungen nicht verdrängen.
                if (list is null || fresh.CreatedUtc > list.CreatedUtc)
                {
                    AtomicFile.WriteAllText(cachePath, text);
                    list = fresh;
                }
            }
            catch (Exception ex) when (list is not null && !ct.IsCancellationRequested &&
                                       ex is HttpRequestException or TaskCanceledException or CatalogException or IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"Liste bekannter Probleme nicht erneuert ({ex.Message}), nutze die zuletzt geladene.");
            }
        }
        BlockedSources = list?.BlockedSources ?? [];
        return list?.Problems.Where(p => p.AffectsWindows(osBuild)).ToList() ?? [];
    }

    private KnownProblemList? ReadCache()
    {
        try { return File.Exists(cachePath) ? KnownProblemSignature.Verify(File.ReadAllText(cachePath), publicKeyPem) : null; }
        catch (Exception ex) when (ex is CatalogException or IOException or UnauthorizedAccessException) { return null; }
    }
}
