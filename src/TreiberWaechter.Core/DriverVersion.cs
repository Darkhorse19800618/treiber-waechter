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
    /// Ist das Angebot neuer als der installierte Treiber? Maßgeblich ist die höhere Versionsnummer;
    /// ein älteres Datum oder dieselbe Version zählt nicht als neuer.
    /// Im Zweifel (fehlende Angaben) gilt "nicht neuer", damit nie ungewollt ein Downgrade passiert (N06).
    /// </summary>
    public static bool IsNewer(DriverOffer offer, InstalledDriver? installed)
    {
        if (installed is null) return true; // Gerät ohne Treiber: jeder passende Treiber ist ein Gewinn.

        // Der Standard-Monitortreiber von Windows trägt die Windows-Version (10.0.…) und wäre damit immer „neuer“ als jede
        // Hersteller-INF. Diese passt aber nur zu genau dem Modell und bringt nur Name, Auflösungen und Farbprofil mit.
        if (string.Equals(installed.InfName, "monitor.inf", StringComparison.OrdinalIgnoreCase) &&
            offer.HardwareId.StartsWith("MONITOR\\", StringComparison.OrdinalIgnoreCase)) return true;

        var offerVersion = Parse(offer.DriverVersion);
        var installedVersion = Parse(installed.Version);

        // Gleiche Versionsnummer = derselbe Treiber, auch wenn das Paket ein neueres Datum trägt (neu verpackt).
        if (offerVersion is not null && installedVersion is not null)
        {
            if (offerVersion <= installedVersion) return false;
            // Höhere Version, aber eindeutig älteres Datum: lieber nicht.
            return offer.DriverDate is not { } od || installed.Date is not { } id || od.Date >= id.Date;
        }

        // Ohne lesbare Versionen entscheidet nur ein neueres Datum.
        return offer.DriverDate is { } offerDate && installed.Date is { } installedDate && offerDate.Date > installedDate.Date;
    }

    [GeneratedRegex(@"\d+\.\d+(\.\d+){1,2}")]
    private static partial Regex VersionInText();
}
