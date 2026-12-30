using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TreiberWaechter.Core;

/// <summary>Ein ASUS-Treiberpaket mit den Geräten einer Treiberversion, für die es laut ASUS gedacht ist.</summary>
public sealed record AsusPackage
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string DriverVersion { get; init; }
    public DateTime? DriverDate { get; init; }
    public DateTime? ReleaseDate { get; init; }
    public required string Url { get; init; }
    public required string Sha256 { get; init; }
    public List<string> HardwareIds { get; init; } = [];
}

/// <summary>
/// Liest die Treiberliste eines ASUS-Modells, dieselbe Quelle wie die ASUS-Supportseite. Verwendet werden nur Einträge
/// mit Gerätekennung, Treiberversion und SHA-256. Das trifft auf Notebooks zu; bei Mainboards fehlen die Gerätekennungen.
/// </summary>
public static partial class AsusCatalog
{
    private const string DownloadHost = "dlcdnets.asus.com";
    private static readonly byte[] SevenZipSignature = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00];

    public static bool IsAsus(string? manufacturer) => manufacturer?.StartsWith("ASUS", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Mögliche Modellnamen. ASUS schreibt z. B. „X515EA“ auf die Hauptplatine und
    /// „VivoBook_ASUSLaptop X515EA_X515EA“ in den Modellnamen.
    /// </summary>
    public static IEnumerable<string> ModelNames(string? baseBoard, string? model) =>
        new[] { baseBoard?.Trim(), model?.Split('_')[^1].Trim() }.OfType<string>().Where(m => ModelRegex().IsMatch(m))
            .Distinct(StringComparer.OrdinalIgnoreCase);

    public static string CatalogUrl(string model, int osBuild) =>
        $"https://www.asus.com/support/webapi/ProductV2/GetPDDrivers?website=global&model={Uri.EscapeDataString(model)}&cpu=&osid={(osBuild >= 22000 ? 52 : 45)}";

    public static bool IsAllowedUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort && string.IsNullOrEmpty(u.UserInfo) &&
        u.IdnHost.Equals(DownloadHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>Pakete des Modells; leer, wenn ASUS das Modell nicht kennt.</summary>
    public static List<AsusPackage> Parse(string json)
    {
        var result = new List<AsusPackage>();
        using var doc = JsonDocument.Parse(json);
        if (!TryGet(doc.RootElement, "Result", JsonValueKind.Object, out var root) || !TryGet(root, "Obj", JsonValueKind.Array, out var groups)) return result;
        foreach (var group in groups.EnumerateArray())
        {
            if (!TryGet(group, "Files", JsonValueKind.Array, out var files)) continue;
            foreach (var file in files.EnumerateArray())
            {
                if (Text(file, "IsRelease") is "0" || !TryGet(file, "HardwareInfoList", JsonValueKind.Array, out var devices)) continue;
                var path = TryGet(file, "DownloadUrl", JsonValueKind.Object, out var download) ? Text(download, "Global") : null;
                var url = path?.StartsWith('/') == true ? $"https://{DownloadHost}{path}" : path;
                var sha = Text(file, "sha256")?.Trim().ToLowerInvariant();
                if (url is null || !IsAllowedUrl(url) || sha is not { Length: 64 } || !sha.All(Uri.IsHexDigit)) continue;
                if (!new Uri(url).AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;

                // Ein Paket kann mehrere Treiber enthalten (WLAN und Bluetooth); jeder bekommt seine eigene Version.
                var byVersion = devices.EnumerateArray()
                    .Select(d => (Id: Text(d, "hardwareid")?.Trim() ?? "", Version: Text(d, "version")?.Trim() ?? "", Date: Date(Text(d, "date"), "MM-dd-yyyy")))
                    // UEFI\… ist Firmware und gehört nicht zum Programm.
                    .Where(d => d.Id.Contains('\\') && !d.Id.StartsWith("UEFI\\", StringComparison.OrdinalIgnoreCase) && DriverVersion.Parse(d.Version) is not null)
                    .GroupBy(d => d.Version);
                foreach (var g in byVersion)
                    result.Add(new AsusPackage
                    {
                        Id = $"{sha[..16]}-{g.Key}",
                        Title = $"ASUS {Text(file, "Title")?.Trim()}",
                        DriverVersion = g.Key,
                        DriverDate = g.Max(d => d.Date),
                        ReleaseDate = Date(Text(file, "ReleaseDate"), "yyyy/MM/dd"),
                        Url = url,
                        Sha256 = sha,
                        HardwareIds = g.Select(d => d.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    });
            }
        }
        return result;
    }

    /// <summary>
    /// ASUS-Pakete sind Startprogramme mit angehängtem 7-Zip-Archiv. Liefert dessen Anfang oder -1; so lässt sich das
    /// Archiv herausschneiden und mit Windows entpacken, ohne das Startprogramm auszuführen.
    /// </summary>
    public static long FindArchive(Stream stream)
    {
        var buffer = new byte[1 << 20];
        var keep = SevenZipSignature.Length - 1;
        var have = 0;
        long start = stream.Position;
        while (true)
        {
            var read = stream.Read(buffer, have, buffer.Length - have);
            if (read == 0) return -1;
            have += read;
            var at = buffer.AsSpan(0, have).IndexOf(SevenZipSignature);
            if (at >= 0) return start + at;
            var tail = Math.Min(keep, have);
            buffer.AsSpan(have - tail, tail).CopyTo(buffer);
            start += have - tail;
            have = tail;
        }
    }

    private static bool TryGet(JsonElement e, string name, JsonValueKind kind, out JsonElement value)
    {
        value = default;
        return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out value) && value.ValueKind == kind;
    }

    private static string? Text(JsonElement e, string name) => TryGet(e, name, JsonValueKind.String, out var v) ? v.GetString() : null;

    private static DateTime? Date(string? text, string format) =>
        DateTime.TryParseExact(text?.Trim(), format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 .+()/-]{2,59}$")]
    private static partial Regex ModelRegex();
}
