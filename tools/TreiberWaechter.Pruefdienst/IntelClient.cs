using System.IO.Compression;
using System.Text.Json;

namespace TreiberWaechter.Pruefdienst;

internal sealed record IntelPackage(string Name, string Version, DateTime? ReleaseUtc, string Url, string Sha1);

/// <summary>Liest den Katalog des Intel-Treiberassistenten (Intel Driver &amp; Support Assistant).</summary>
internal sealed class IntelClient(HttpClient http)
{
    private const string CatalogUrl = "https://dsadata.intel.com/data/en";

    /// <summary>Netzwerktreiber, die Intel als zip mit reinen Treiberdateien anbietet.</summary>
    public async Task<List<IntelPackage>> NetworkPackagesAsync(CancellationToken ct)
    {
        using var zip = new ZipArchive(new MemoryStream(await http.GetByteArrayAsync(CatalogUrl, ct)));
        var entry = zip.GetEntry("software-configurations.json") ?? throw new InvalidDataException("software-configurations.json fehlt im Intel-Katalog.");
        using var reader = new StreamReader(entry.Open());
        return Parse(await reader.ReadToEndAsync(ct));
    }

    internal static List<IntelPackage> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new List<IntelPackage>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (!Categories(item).Contains("LAN") || !item.TryGetProperty("Files", out var files) || files.ValueKind != JsonValueKind.Array) continue;
            foreach (var file in files.EnumerateArray())
            {
                var url = Text(file, "Url");
                if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https" || u.Host != "downloadmirror.intel.com" ||
                    !u.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(new IntelPackage(Text(item, "Name") ?? "Intel", Text(item, "Version") ?? "",
                    item.TryGetProperty("DisplayReleaseDate", out var d) && d.ValueKind == JsonValueKind.String && d.TryGetDateTime(out var date) ? date.ToUniversalTime() : null,
                    url, Text(file, "Sha1") ?? Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(url)))));
            }
        }
        // Dasselbe zip steht je einmal für Windows 10 und 11 im Katalog.
        return result.OrderByDescending(p => p.ReleaseUtc).DistinctBy(p => Path.GetFileName(new Uri(p.Url).AbsolutePath)).Take(1).ToList();
    }

    private static IEnumerable<string> Categories(JsonElement item) =>
        item.TryGetProperty("Components", out var c) && c.ValueKind == JsonValueKind.Array ? c.EnumerateArray().Select(x => Text(x, "Category")).OfType<string>() : [];

    private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// Intel legt dieselbe INF je Windows-Version in einen eigenen Ordner: NDIS68 für Windows 10, W11 für Windows 11, WS… für
    /// Windows Server. Nur die ersten beiden sind für PCs; null heißt überspringen.
    /// </summary>
    public static (int Min, int? Max)? WindowsRange(string infPath)
    {
        var folders = infPath.Split('/', '\\');
        if (folders.Contains("W11", StringComparer.OrdinalIgnoreCase)) return (22000, null);
        if (folders.Contains("NDIS68", StringComparer.OrdinalIgnoreCase)) return (19045, 21999);
        return null;
    }
}
