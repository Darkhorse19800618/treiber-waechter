using TreiberWaechter.Core;

namespace TreiberWaechter.Pruefdienst;

/// <summary>Eine Vorabversion eines Herstellers, automatisch gefunden oder von Hand in pruefdienst/beta.json eingetragen.</summary>
internal sealed record BetaPackage(string Vendor, string Title, string Version, string Url, DateTime? ReleasedUtc = null)
{
    /// <summary>
    /// Nur Vorabversionen, die neuer sind als jede fertige Version des Herstellers. Ist die fertige Version nachgezogen, braucht
    /// niemand mehr die Beta; ein alter Eintrag in beta.json schadet dann nicht.
    /// </summary>
    public static List<BetaPackage> Worthwhile(IEnumerable<BetaPackage> betas, IEnumerable<string> releasedVersions)
    {
        var newest = releasedVersions.Select(DriverVersion.Parse).Max();
        return betas.DistinctBy(b => b.Url, StringComparer.OrdinalIgnoreCase)
            .Where(b => DriverVersion.Parse(b.Version) is { } v && (newest is null || v > newest)).ToList();
    }
}
