using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace TreiberWaechter.Pruefdienst;

internal sealed record CatalogHit(string UpdateId, string Title, string Products, string Classification, DateTime? LastUpdated, string Version, string Size);

internal static class HitFilter
{
    /// <summary>
    /// Bei der Suche nach Herstellernamen führt der Katalog dasselbe Paket oft ein Dutzend Mal. Behalten wird je Titel
    /// (mit Version) das neueste für Windows 10 und das neueste für Windows 11, ohne Zusatzsoftware.
    /// </summary>
    public static IEnumerable<CatalogHit> Newest(IEnumerable<CatalogHit> hits, bool byName) => !byName ? hits : hits
        .Where(h => !h.Title.Contains("SoftwareComponent", StringComparison.OrdinalIgnoreCase) && !h.Title.Contains("Extension", StringComparison.OrdinalIgnoreCase))
        .Where(h => h.Products.Contains("Windows 1", StringComparison.OrdinalIgnoreCase))
        .GroupBy(h => (h.Title, Windows10: h.Products.Contains("Windows 10", StringComparison.OrdinalIgnoreCase)))
        .Select(g => g.OrderByDescending(h => h.LastUpdated).First());
}

/// <summary>
/// Sucht im Microsoft Update Catalog (catalog.update.microsoft.com). Dort veröffentlichen die Hersteller
/// ihre von Microsoft geprüften (WHQL) Treiber als reine Treiberpakete (cab), ohne Zusatzsoftware.
/// </summary>
internal sealed partial class UpdateCatalogClient(HttpClient http)
{
    private const string BaseUrl = "https://www.catalog.update.microsoft.com/";

    public async Task<List<CatalogHit>> SearchAsync(string query, CancellationToken ct, int page = 0)
    {
        var html = await http.GetStringAsync(BaseUrl + "Search.aspx?q=" + Uri.EscapeDataString(query) + (page > 0 ? $"&p={page}" : ""), ct);
        return ParseSearch(html);
    }

    public async Task<List<string>> GetDownloadUrlsAsync(string updateId, CancellationToken ct)
    {
        var payload = $"[{{\"size\":0,\"languages\":\"\",\"uidInfo\":\"{updateId}\",\"updateID\":\"{updateId}\"}}]";
        using var content = new FormUrlEncodedContent([new("updateIDs", payload)]);
        using var response = await http.PostAsync(BaseUrl + "DownloadDialog.aspx", content, ct);
        response.EnsureSuccessStatusCode();
        return ParseDownloadUrls(await response.Content.ReadAsStringAsync(ct));
    }

    internal static List<CatalogHit> ParseSearch(string html)
    {
        var hits = new List<CatalogHit>();
        foreach (Match row in RowRegex().Matches(html))
        {
            var id = row.Groups["id"].Value;
            var cells = new Dictionary<int, string>();
            foreach (Match cell in CellRegex().Matches(row.Groups["body"].Value))
            {
                if (!string.Equals(cell.Groups["id"].Value, id, StringComparison.OrdinalIgnoreCase)) continue;
                cells[int.Parse(cell.Groups["col"].Value, CultureInfo.InvariantCulture)] = Clean(cell.Groups["body"].Value);
            }
            if (!cells.TryGetValue(1, out var title)) continue;
            DateTime? date = DateTime.TryParseExact(cells.GetValueOrDefault(4), ["M/d/yyyy", "MM/dd/yyyy"], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null;
            hits.Add(new CatalogHit(id, title, cells.GetValueOrDefault(2, ""), cells.GetValueOrDefault(3, ""), date,
                cells.GetValueOrDefault(5, ""), cells.GetValueOrDefault(6, "")));
        }
        return hits;
    }

    internal static List<string> ParseDownloadUrls(string js) =>
        UrlRegex().Matches(js).Select(m => m.Groups["url"].Value).Distinct().ToList();

    private static string Clean(string html)
    {
        var text = TagRegex().Replace(html, " ");
        return WebUtility.HtmlDecode(SpaceRegex().Replace(text, " ")).Trim();
    }

    [GeneratedRegex(@"<tr[^>]*\bid=""(?<id>[0-9a-fA-F-]{36})_R\d+""[^>]*>(?<body>.*?)</tr>", RegexOptions.Singleline)]
    private static partial Regex RowRegex();

    [GeneratedRegex(@"<td[^>]*\bid=""(?<id>[0-9a-fA-F-]{36})_C(?<col>\d+)_R\d+""[^>]*>(?<body>.*?)</td>", RegexOptions.Singleline)]
    private static partial Regex CellRegex();

    [GeneratedRegex(@"files\[\d+\]\.url\s*=\s*'(?<url>https://[^']+)'")]
    private static partial Regex UrlRegex();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRegex();
}
