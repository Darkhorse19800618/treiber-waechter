using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TreiberWaechter.Core;

/// <summary>Der Schlüssel, dem das Programm vertraut (Treiberliste und eigene Updates).</summary>
public static class TrustedKeys
{
    /// <summary>Öffentlicher Schlüssel (ECDSA P-256). Der private Schlüssel liegt nur als GitHub-Secret TW_SIGNING_KEY.</summary>
    public const string PublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAENoIyzYS7riQmhc2IPh7yiOeAp783
        w3dnlR13s/TMigBlSTAW/zwCk69IAMWttPrTPOwp7bt1S+EyadtH9r4EDQ==
        -----END PUBLIC KEY-----
        """;
}

/// <summary>Wo neue Versionen des Treiber-Wächters liegen (F20).</summary>
public static class ProgramUpdateConfig
{
    public const string ManifestUrl = "https://raw.githubusercontent.com/Darkhorse19800618/treiber-waechter/programm/programm.json";

    /// <summary>Programmpakete kommen nur von hier.</summary>
    public const string DownloadPrefix = "https://github.com/Darkhorse19800618/treiber-waechter/releases/download/";
}

/// <summary>Beschreibung einer neuen Programmversion.</summary>
public sealed record ProgramRelease
{
    public required string Version { get; init; }
    public required string Url { get; init; }
    public required string Sha256 { get; init; }
    public long Size { get; init; }
    public DateTime PublishedUtc { get; init; }
    public int MinOsBuild { get; init; } = 19045;
}

/// <summary>Beschreibung und Signatur in einer Datei, damit beide immer zusammenpassen.</summary>
public sealed record SignedProgramRelease(string Data, string Signature);

public static class ProgramReleaseSignature
{
    // Eigener Vorspann: Eine signierte Treiberliste lässt sich so nie als Programm-Update ausgeben und umgekehrt.
    private static readonly byte[] Context = Encoding.UTF8.GetBytes("TreiberWaechter-Programm-v1\n");

    public static string Sign(ProgramRelease release, ECDsa privateKey)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(release, Json.Compact);
        var signature = privateKey.SignData((byte[])[.. Context, .. data], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return JsonSerializer.Serialize(new SignedProgramRelease(Convert.ToBase64String(data), Convert.ToBase64String(signature)), Json.Options);
    }

    /// <summary>Gibt die Beschreibung nur zurück, wenn die Signatur stimmt und alle Angaben zulässig sind.</summary>
    public static ProgramRelease Verify(string signedJson, string publicKeyPem, string downloadPrefix)
    {
        try
        {
            var signed = JsonSerializer.Deserialize<SignedProgramRelease>(signedJson, Json.Options);
            if (signed?.Data is null || signed.Signature is null) throw new CatalogException("Die Update-Beschreibung ist unvollständig.");
            var data = Convert.FromBase64String(signed.Data);
            using var key = ECDsa.Create();
            key.ImportFromPem(publicKeyPem);
            if (!key.VerifyData((byte[])[.. Context, .. data], Convert.FromBase64String(signed.Signature), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                throw new CatalogException("Die Signatur des Programm-Updates ist ungültig.");

            var release = JsonSerializer.Deserialize<ProgramRelease>(data, Json.Compact) ?? throw new CatalogException("Die Update-Beschreibung ist leer.");
            if (SelfUpdateRules.ParseVersion(release.Version) is null) throw new CatalogException("Ungültige Versionsnummer.");
            if (!release.Url.StartsWith(downloadPrefix, StringComparison.Ordinal) || release.Url.Contains("..")) throw new CatalogException("Unzulässige Downloadadresse.");
            if (release.Sha256.Length != 64 || !release.Sha256.All(Uri.IsHexDigit)) throw new CatalogException("Ungültige Prüfsumme.");
            if (release.Size is <= 0 or > SelfUpdateRules.MaxPackageBytes) throw new CatalogException("Ungültige Paketgröße.");
            return release;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new CatalogException("Die Update-Beschreibung ist nicht lesbar.");
        }
    }
}

/// <summary>Was der Dienst sich über Neustarts hinweg zur Selbstaktualisierung merkt.</summary>
public sealed record SelfUpdateState
{
    public DateTime? NextCheckUtc { get; init; }
    /// <summary>Auf diese Version wird gerade gewechselt.</summary>
    public string? PendingVersion { get; init; }
    public string? PendingFrom { get; init; }
    /// <summary>Fehlgeschlagene Wechsel je Version.</summary>
    public Dictionary<string, int> FailedAttempts { get; init; } = [];
    public string? LastMessage { get; init; }
}

public static class SelfUpdateRules
{
    public const long MaxPackageBytes = 500_000_000;
    public const int MaxAttempts = 2;
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(12);
    public static readonly TimeSpan RetryInterval = TimeSpan.FromHours(2);

    /// <summary>Nur genau drei Zahlen, z. B. 0.6.1.</summary>
    public static Version? ParseVersion(string? text) =>
        text is { Length: <= 20 } && text.Split('.') is { Length: 3 } parts && parts.All(p => p.Length > 0 && p.All(char.IsAsciiDigit)) &&
        Version.TryParse(text, out var v) ? v : null;

    /// <summary>Null = installieren, sonst der Grund dagegen. Ältere Versionen werden nie installiert.</summary>
    public static string? WhyNot(ProgramRelease release, string currentVersion, SelfUpdateState state, int osBuild, bool manual)
    {
        if (ParseVersion(currentVersion) is not { } current || ParseVersion(release.Version) is not { } offered) return "Versionsnummer nicht lesbar.";
        if (offered <= current) return $"Der Treiber-Wächter ist aktuell ({currentVersion}).";
        if (osBuild < release.MinOsBuild) return $"Version {release.Version} braucht ein neueres Windows.";
        if (!manual && state.FailedAttempts.GetValueOrDefault(release.Version) >= MaxAttempts)
            return $"Version {release.Version} ließ sich nicht einrichten und wird übersprungen.";
        return null;
    }

    /// <summary>
    /// Wertet beim Dienststart einen begonnenen Wechsel aus. <paramref name="failure"/> hat das Hilfsprogramm hinterlassen, wenn es zurückwechseln musste.
    /// </summary>
    public static (SelfUpdateState State, HistoryEntry? Entry) Reconcile(SelfUpdateState state, string currentVersion, string? failure)
    {
        if (state.PendingVersion is not { } target)
            return (state, null);
        var done = state with { PendingVersion = null, PendingFrom = null };
        var entry = new HistoryEntry { DeviceName = "Treiber-Wächter", OldVersion = state.PendingFrom, NewVersion = target, Source = "Selbstaktualisierung" };
        if (failure is null && currentVersion == target)
        {
            var ok = $"Auf Version {target} aktualisiert.";
            return (done with { LastMessage = ok, FailedAttempts = [] }, entry with { Kind = HistoryKind.Installiert, Message = ok });
        }
        var attempts = new Dictionary<string, int>(state.FailedAttempts) { [target] = state.FailedAttempts.GetValueOrDefault(target) + 1 };
        var message = $"Das Update auf Version {target} hat nicht geklappt, Version {currentVersion} läuft weiter. {failure}".Trim();
        return (done with { LastMessage = message, FailedAttempts = attempts }, entry with { Kind = HistoryKind.Fehlgeschlagen, Message = message });
    }
}
