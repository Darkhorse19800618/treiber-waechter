using System.Globalization;
using System.Xml.Linq;

namespace TreiberWaechter.Core;

/// <summary>Ein HP-Treiber (SoftPaq) laut HP-Referenzdatei des Modells, mit den Geräten, für die er gedacht ist.</summary>
public sealed record HpPackage
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string DriverVersion { get; init; }
    public DateTime? DriverDate { get; init; }
    public DateTime? ReleaseDate { get; init; }
    public required string Url { get; init; }
    public required string Sha256 { get; init; }
    public long Size { get; init; }
    public List<string> HardwareIds { get; init; } = [];
}

/// <summary>
/// Liest die HP-Referenzdatei eines Modells (https://hpia.hpcloud.hp.com/ref/&lt;SystemID&gt;/&lt;SystemID&gt;_64_&lt;10.0|11.0&gt;.&lt;Version&gt;.cab),
/// dieselbe Quelle wie HP Image Assistant. Nur Kategorien „Driver - …“.
/// </summary>
public static class HpCatalog
{
    public static bool IsHp(string? manufacturer) =>
        manufacturer is not null && (manufacturer.Equals("HP", StringComparison.OrdinalIgnoreCase) || manufacturer.StartsWith("HP ", StringComparison.OrdinalIgnoreCase) ||
                                     manufacturer.StartsWith("Hewlett", StringComparison.OrdinalIgnoreCase));

    public static bool IsAllowedUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort && string.IsNullOrEmpty(u.UserInfo) &&
        (u.IdnHost.Equals("ftp.hp.com", StringComparison.OrdinalIgnoreCase) || u.IdnHost.Equals("hpia.hpcloud.hp.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>Die HP-Systemkennung ist die Produktnummer der Hauptplatine, vier Hex-Zeichen wie 8549.</summary>
    public static string? SystemId(string? baseBoard)
    {
        var b = baseBoard?.Trim();
        return b is { Length: 4 } && b.All(Uri.IsHexDigit) ? b.ToUpperInvariant() : null;
    }

    /// <summary>Adressen der Referenzdatei, die eigene Windows-Version zuerst, dann neuere und ältere.</summary>
    public static IEnumerable<string> ReferenceUrls(string systemId, int osBuild, string? displayVersion)
    {
        var win11 = osBuild >= 22000;
        var prefix = win11 ? "11.0" : "10.0";
        string[] known = win11 ? ["25h2", "24h2", "23h2", "22h2", "21h2"] : ["22h2", "21h2"];
        var own = displayVersion?.Trim().ToLowerInvariant();
        var order = (own is { Length: 4 } && own.All(char.IsAsciiLetterOrDigit) ? new[] { own } : []).Concat(known).Distinct();
        foreach (var v in order)
            yield return $"https://hpia.hpcloud.hp.com/ref/{systemId}/{systemId}_64_{prefix}.{v}.cab";
    }

    public static List<HpPackage> Parse(string xml)
    {
        var doc = XDocument.Parse(xml);
        var root = doc.Root!;
        var updates = root.Descendants("UpdateInfo")
            .Where(u => u.Element("Id") is not null && ((string?)u.Element("Category") ?? "").StartsWith("Driver", StringComparison.OrdinalIgnoreCase))
            .GroupBy(u => ((string)u.Element("Id")!).Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var result = new List<HpPackage>();
        var devices = root.Element("Devices")?.Elements("Device") ?? [];
        var byPackage = devices
            .Select(d => (Id: ((string?)d.Element("DeviceId") ?? "").Trim(),
                          Version: ((string?)d.Element("DriverVersion") ?? "").Trim(),
                          Date: Date((string?)d.Element("DriverDate"), "MM/dd/yyyy"),
                          Ref: d.Element("Solutions")?.Elements("UpdateInfo").Select(u => (string?)u.Attribute("IdRef")).FirstOrDefault()))
            .Where(d => d.Id.Length > 0 && d.Ref is not null && updates.ContainsKey(d.Ref) && DriverVersion.Parse(d.Version) is not null)
            .GroupBy(d => (d.Ref!, d.Version));

        foreach (var group in byPackage)
        {
            var u = updates[group.Key.Item1];
            var url = "https://" + ((string?)u.Element("Url") ?? "").Trim().Replace("http://", "").Replace("https://", "").Replace("ftp://", "");
            var sha = ((string?)u.Element("SHA256") ?? "").Trim().ToLowerInvariant();
            if (!IsAllowedUrl(url) || !url.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || sha.Length != 64 || !sha.All(Uri.IsHexDigit)) continue;
            result.Add(new HpPackage
            {
                Id = group.Key.Item1 + "-" + group.Key.Version,
                Title = ((string?)u.Element("Name") ?? group.Key.Item1).Trim(),
                DriverVersion = group.Key.Version,
                DriverDate = group.Select(g => g.Date).Max(),
                ReleaseDate = Date((string?)u.Element("DateReleased"), "yyyy-MM-dd"),
                Url = url,
                Sha256 = sha,
                Size = long.TryParse((string?)u.Element("Size"), out var size) ? size : 0,
                HardwareIds = group.Select(g => g.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            });
        }
        return result;
    }

    private static DateTime? Date(string? text, string format) =>
        DateTime.TryParseExact(text?.Trim(), format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null;
}
