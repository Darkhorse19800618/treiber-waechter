using System.Text.RegularExpressions;

namespace TreiberWaechter.Core;

public static partial class DriverVersion
{
    /// <summary>
    /// Liest eine Treiberversion wie "31.0.15.3623" (2 bis 4 Teile). Gibt null zurück, wenn nicht lesbar.
    /// </summary>
    public static Version? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Trim().Split('.');
        if (parts.Length is < 2 or > 4) return null;
        var numbers = new int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out numbers[i]) || numbers[i] < 0) return null;
        }
        return new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
    }

    /// <summary>Sucht die letzte Versionsnummer in einem Titel wie "NVIDIA - Display - 32.0.15.6094".</summary>
    public static string? FromTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var matches = VersionInText().Matches(title);
        return matches.Count == 0 ? null : matches[^1].Value;
    }

    /// <summary>
    /// Ist das Angebot neuer als der installierte Treiber? Wie Windows selbst wird zuerst
    /// das Treiberdatum verglichen, bei gleichem Datum die Versionsnummer.
    /// Im Zweifel (fehlende Angaben) gilt "nicht neuer", damit nie ungewollt ein Downgrade passiert (N06).
    /// </summary>
    public static bool IsNewer(DriverOffer offer, InstalledDriver? installed)
    {
        if (installed is null) return true; // Gerät ohne Treiber: jeder passende Treiber ist ein Gewinn.

        var offerVersion = Parse(offer.DriverVersion);
        var installedVersion = Parse(installed.Version);

        if (offer.DriverDate is { } offerDate && installed.Date is { } installedDate)
        {
            if (offerDate.Date > installedDate.Date)
                // Neueres Datum, aber eindeutig kleinere Version: das ist ein Downgrade in neuer Verpackung.
                return offerVersion is null || installedVersion is null || offerVersion >= installedVersion;
            if (offerDate.Date < installedDate.Date) return false;
            return offerVersion is not null && installedVersion is not null && offerVersion > installedVersion;
        }

        return offerVersion is not null && installedVersion is not null && offerVersion > installedVersion;
    }

    [GeneratedRegex(@"\d+\.\d+(\.\d+){1,2}")]
    private static partial Regex VersionInText();
}
