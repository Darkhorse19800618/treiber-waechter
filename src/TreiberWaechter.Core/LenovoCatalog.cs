using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TreiberWaechter.Core;

/// <summary>Ein Eintrag im Modellkatalog von Lenovo: Adresse der Paketbeschreibung und, falls angegeben, ihre SHA-256-Prüfsumme.</summary>
public sealed record LenovoCatalogItem(string Location, string Category, string Sha256);

/// <summary>Ein Lenovo-Treiberpaket laut Paketbeschreibung (dieselben Daten nutzt Lenovo System Update).</summary>
public sealed record LenovoPackage
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string DriverVersion { get; init; }
    public DateTime? DriverDate { get; init; }
    public DateTime? ReleaseDate { get; init; }
    public List<string> HardwareIds { get; init; } = [];
    public required string InstallerName { get; init; }
    public required string InstallerSha256 { get; init; }
    public long InstallerSize { get; init; }
    public required string InstallerUrl { get; init; }
    /// <summary>Argumente zum reinen Entpacken; null, wenn sich das Paket nicht nur entpacken lässt.</summary>
    public string? ExtractArguments { get; init; }
}

/// <summary>Liest den Modellkatalog (https://download.lenovo.com/catalog/&lt;Typ&gt;_Win10.xml) und die Paketbeschreibungen.</summary>
public static partial class LenovoCatalog
{
    public static bool IsAllowedUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort && string.IsNullOrEmpty(u.UserInfo) &&
        u.IdnHost.Equals("download.lenovo.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>Lenovo-Maschinentyp: die ersten vier Zeichen der Modellnummer, z. B. 81C3 aus 81C30017GE.</summary>
    public static string? MachineType(string? manufacturer, string? model)
    {
        if (manufacturer is null || !manufacturer.Contains("LENOVO", StringComparison.OrdinalIgnoreCase)) return null;
        var m = (model ?? "").Trim();
        return m.Length >= 4 && m[..4].All(char.IsAsciiLetterOrDigit) ? m[..4].ToUpperInvariant() : null;
    }

    /// <summary>Katalogadressen für ein Modell, passende Windows-Version zuerst.</summary>
    public static IEnumerable<string> CatalogUrls(string machineType, int osBuild)
    {
        if (osBuild >= 22000) yield return $"https://download.lenovo.com/catalog/{machineType}_Win11.xml";
        yield return $"https://download.lenovo.com/catalog/{machineType}_Win10.xml";
    }

    public static List<LenovoCatalogItem> ParseCatalog(string xml)
    {
        var doc = XDocument.Parse(xml);
        return doc.Descendants("package")
            .Select(p => new LenovoCatalogItem(
                ((string?)p.Element("location") ?? "").Trim(),
                ((string?)p.Element("category") ?? "").Trim(),
                ((string?)p.Elements("checksum").FirstOrDefault(c => ((string?)c.Attribute("type") ?? "").Equals("sha256", StringComparison.OrdinalIgnoreCase)) ?? "").Trim().ToLowerInvariant()))
            .Select(i => i with { Sha256 = i.Sha256.Length == 64 && i.Sha256.All(Uri.IsHexDigit) ? i.Sha256 : "" })
            .Where(i => IsAllowedUrl(i.Location) && i.Location.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>Nur reine Treiberpakete (PackageType 2) mit Hardware-IDs und Versionsangabe; Programme und BIOS fallen weg.</summary>
    public static LenovoPackage? ParseDescriptor(string xml, string descriptorUrl)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (System.Xml.XmlException) { return null; } // Lenovo führt im Katalog auch Dateien, die kein gültiges XML sind.
        var root = doc.Root;
        if (root is null || root.Name.LocalName != "Package") return null;
        if ((string?)root.Element("PackageType")?.Attribute("type") != "2") return null;

        var drivers = root.Element("DetectInstall")?.Descendants("_Driver").ToList() ?? [];
        var driver = drivers.FirstOrDefault();
        if (driver is null) return null;
        var ids = drivers.SelectMany(d => d.Elements("HardwareID")).Select(h => h.Value.Trim()).Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var version = ((string?)driver.Element("Version") ?? "").Trim().TrimEnd('^').Trim();
        if (ids.Count == 0 || DriverVersion.Parse(version) is null) return null;

        var file = root.Element("Files")?.Element("Installer")?.Element("File");
        var name = ((string?)file?.Element("Name") ?? "").Trim();
        var sha = ((string?)file?.Element("CRC") ?? "").Trim().ToLowerInvariant();
        if (!SafeFileName().IsMatch(name) || sha.Length != 64 || !sha.All(Uri.IsHexDigit)) return null;
        var baseUrl = descriptorUrl[..(descriptorUrl.LastIndexOf('/') + 1)];

        return new LenovoPackage
        {
            Id = ((string?)root.Attribute("id") ?? name).Trim(),
            Title = ((string?)root.Element("Title")?.Elements("Desc").FirstOrDefault() ?? name).Trim(),
            DriverVersion = version,
            DriverDate = Date((string?)driver.Element("Date")),
            ReleaseDate = Date((string?)root.Element("ReleaseDate")),
            HardwareIds = ids,
            InstallerName = name,
            InstallerSha256 = sha,
            InstallerSize = long.TryParse((string?)file?.Element("Size"), out var size) ? size : 0,
            InstallerUrl = baseUrl + name,
            ExtractArguments = ExtractArgs((string?)root.Element("ExtractCommand"), name),
        };
    }

    /// <summary>
    /// Erlaubt nur das übliche reine Entpacken eines Lenovo-Pakets (Inno Setup): „paket.exe /VERYSILENT /DIR=%PACKAGEPATH% /EXTRACT=YES“.
    /// Alles andere würde Programme installieren und wird nicht ausgeführt.
    /// </summary>
    public static string? ExtractArgs(string? command, string installerName)
    {
        if (command is null) return null;
        var m = ExtractRegex().Match(command.Trim());
        if (!m.Success || !m.Groups["exe"].Value.Equals(installerName, StringComparison.OrdinalIgnoreCase)) return null;
        return "/VERYSILENT /DIR=\"{0}\" /EXTRACT=\"YES\"";
    }

    private static DateTime? Date(string? text) =>
        DateTime.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null;

    [GeneratedRegex(@"^[A-Za-z0-9_\-]+\.exe$")]
    private static partial Regex SafeFileName();

    [GeneratedRegex(@"^(?<exe>[A-Za-z0-9_\-]+\.exe)\s+/VERYSILENT\s+/DIR=%PACKAGEPATH%\s+/EXTRACT=""?YES""?$", RegexOptions.IgnoreCase)]
    private static partial Regex ExtractRegex();
}
