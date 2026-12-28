using System.Text.RegularExpressions;

namespace TreiberWaechter.Pruefdienst;

/// <summary>
/// Macht aus den Gerätekennungsdateien, die der Testlauf auf weiteren PCs schreibt
/// (Klasse, Version, Hardware-IDs), Suchbegriffe für den Microsoft Update Catalog.
/// </summary>
internal static partial class DeviceIdQueries
{
    public static List<string> FromFile(IEnumerable<string> lines)
    {
        var queries = new List<string>();
        foreach (var line in lines)
        {
            var parts = line.Split('\t');
            if (parts.Length < 3) continue;
            foreach (var id in parts[2].Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                foreach (var q in FromHardwareId(id))
                    if (!queries.Contains(q, StringComparer.OrdinalIgnoreCase)) queries.Add(q);
        }
        return queries;
    }

    /// <summary>Genaue Baugruppe (mit SUBSYS) und allgemeiner Chip; bei USB/HID Hersteller und Produkt; bei ACPI die Kennung.</summary>
    public static IEnumerable<string> FromHardwareId(string id)
    {
        if (PciRegex().Match(id) is { Success: true } pci)
        {
            if (pci.Groups["sub"].Success) yield return $"{pci.Groups["chip"].Value}&SUBSYS_{pci.Groups["sub"].Value}".ToUpperInvariant();
            yield return pci.Groups["chip"].Value.ToUpperInvariant();
        }
        else if (UsbRegex().Match(id) is { Success: true } usb)
            yield return usb.Groups["chip"].Value.ToUpperInvariant();
        // PNPxxxx sind allgemeine Windows-Geräteklassen (z. B. PCI-Bus), dafür gibt es keine Herstellertreiber.
        else if (AcpiRegex().Match(id) is { Success: true } acpi && !acpi.Groups["id"].Value.StartsWith("PNP", StringComparison.OrdinalIgnoreCase))
            yield return acpi.Groups["id"].Value.ToUpperInvariant();
    }

    [GeneratedRegex(@"^(?:PCI|HDAUDIO|VIDEO)\\(?:FUNC_[0-9A-F]{2}&)?(?<chip>VEN_[0-9A-F]{4}&DEV_[0-9A-F]{4})(?:&SUBSYS_(?<sub>[0-9A-F]{8}))?", RegexOptions.IgnoreCase)]
    private static partial Regex PciRegex();

    [GeneratedRegex(@"^(?:USB|HID)\\(?<chip>VID_[0-9A-F]{4}&PID_[0-9A-F]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex UsbRegex();

    [GeneratedRegex(@"^ACPI\\(?<id>[A-Z]{3}[A-Z0-9]?[0-9A-F]{4})$", RegexOptions.IgnoreCase)]
    private static partial Regex AcpiRegex();
}
