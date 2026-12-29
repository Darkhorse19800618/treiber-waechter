using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;

namespace TreiberWaechter.Core;

/// <summary>Ein Dell-Treiberpaket (Dell Update Package, DUP) laut CatalogPC.</summary>
public sealed record DellPackage
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string DriverVersion { get; init; }
    public DateTime? ReleaseDate { get; init; }
    public required string Url { get; init; }
    public required string Md5 { get; init; }
    public long Size { get; init; }
    public List<string> HardwareIds { get; init; } = [];
}

/// <summary>
/// Liest den offiziellen Dell-Katalog (https://downloads.dell.com/catalog/CatalogPC.cab, entpackt eine UTF-16-XML-Datei)
/// und nimmt nur Treiber (ComponentType DRVR) für das Modell dieses PCs (SystemSKUNumber = systemID) und seine Windows-Version.
/// </summary>
public static partial class DellCatalog
{
    public const string CatalogUrl = "https://downloads.dell.com/catalog/CatalogPC.cab";

    public static bool IsDell(string? manufacturer) =>
        manufacturer is not null && (manufacturer.StartsWith("Dell", StringComparison.OrdinalIgnoreCase) || manufacturer.StartsWith("Alienware", StringComparison.OrdinalIgnoreCase));

    public static bool IsAllowedUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort && string.IsNullOrEmpty(u.UserInfo) &&
        u.IdnHost.Equals("downloads.dell.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>Dell-Betriebssystemkennungen: W10… für Windows 10, W11…/W21… für Windows 11.</summary>
    public static bool OsFits(string osCode, string? arch, int osBuild)
    {
        if (arch is not null && !arch.Equals("x64", StringComparison.OrdinalIgnoreCase)) return false;
        return osBuild >= 22000
            ? osCode.StartsWith("W11", StringComparison.OrdinalIgnoreCase) || osCode.StartsWith("W21", StringComparison.OrdinalIgnoreCase)
            : osCode.StartsWith("W10", StringComparison.OrdinalIgnoreCase);
    }

    public static List<DellPackage> Parse(TextReader text, string systemId, int osBuild)
    {
        var result = new List<DellPackage>();
        var sku = systemId.Trim();
        using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true, IgnoreComments = true });
        var baseLocation = "downloads.dell.com";
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element) continue;
            if (reader.Name == "Manifest") baseLocation = reader.GetAttribute("baseLocation") ?? baseLocation;
            if (reader.Name != "SoftwareComponent") continue;
            using var sub = reader.ReadSubtree();
            var package = ReadComponent(sub, baseLocation, sku, osBuild);
            if (package is not null) result.Add(package);
        }
        return result;
    }

    private static DellPackage? ReadComponent(XmlReader sub, string baseLocation, string sku, int osBuild)
    {
        sub.Read();
        var path = sub.GetAttribute("path") ?? "";
        var md5 = (sub.GetAttribute("hashMD5") ?? "").ToLowerInvariant();
        var version = sub.GetAttribute("vendorVersion") ?? "";
        var id = sub.GetAttribute("releaseID") ?? sub.GetAttribute("packageID") ?? path;
        var size = long.TryParse(sub.GetAttribute("size"), out var s) ? s : 0;
        DateTime? released = DateTime.TryParse(sub.GetAttribute("releaseDate"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var r) ? r : null;

        var isDriver = false;
        var modelFits = false;
        var osFits = false;
        string? title = null;
        var ids = new List<string>();
        var stack = new Stack<string>();
        while (sub.Read())
        {
            if (sub.NodeType == XmlNodeType.EndElement) { if (stack.Count > 0) stack.Pop(); continue; }
            if (sub.NodeType == XmlNodeType.CDATA || sub.NodeType == XmlNodeType.Text)
            {
                if (title is null && stack.Count >= 2 && stack.ElementAt(1) == "Name") title = sub.Value.Trim();
                continue;
            }
            if (sub.NodeType != XmlNodeType.Element) continue;
            switch (sub.Name)
            {
                case "ComponentType": isDriver = sub.GetAttribute("value") == "DRVR"; break;
                case "Model": modelFits |= string.Equals(sub.GetAttribute("systemID"), sku, StringComparison.OrdinalIgnoreCase); break;
                case "OperatingSystem": osFits |= OsFits(sub.GetAttribute("osCode") ?? "", sub.GetAttribute("osArch"), osBuild); break;
                case "PCIInfo":
                    var ven = Hex4(sub.GetAttribute("vendorID"));
                    var dev = Hex4(sub.GetAttribute("deviceID"));
                    if (ven is null || dev is null) break;
                    var subVen = Hex4(sub.GetAttribute("subVendorID"));
                    var subDev = Hex4(sub.GetAttribute("subDeviceID"));
                    ids.Add(subVen is not null && subDev is not null ? $@"PCI\VEN_{ven}&DEV_{dev}&SUBSYS_{subDev}{subVen}" : $@"PCI\VEN_{ven}&DEV_{dev}");
                    break;
            }
            if (!sub.IsEmptyElement) stack.Push(sub.Name);
        }

        if (!isDriver || !modelFits || !osFits || ids.Count == 0) return null;
        if (DriverVersion.Parse(version) is null || md5.Length != 32 || !md5.All(Uri.IsHexDigit)) return null;
        if (!SafePath().IsMatch(path)) return null;
        var url = $"https://{baseLocation.Trim().TrimEnd('/')}/{path}";
        if (!IsAllowedUrl(url)) return null;
        return new DellPackage
        {
            Id = id,
            Title = title is { Length: > 0 } ? title.Split(',')[0] : Path.GetFileNameWithoutExtension(path),
            DriverVersion = version,
            ReleaseDate = released,
            Url = url,
            Md5 = md5,
            Size = size,
            HardwareIds = ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    private static string? Hex4(string? value)
    {
        value = value?.Trim();
        return value is { Length: 4 } && value.All(Uri.IsHexDigit) ? value.ToUpperInvariant() : null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_\-./]+\.(exe|EXE)$")]
    private static partial Regex SafePath();
}
