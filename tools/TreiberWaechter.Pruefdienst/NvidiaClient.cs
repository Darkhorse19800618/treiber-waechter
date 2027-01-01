using System.Globalization;
using System.Text.Json;

namespace TreiberWaechter.Pruefdienst;

internal sealed record NvidiaDriver(string Name, string Version, string DownloadUrl, DateTime? ReleaseUtc, bool IsWhql, bool IsBeta);

/// <summary>
/// Fragt NVIDIA nach dem aktuellen Grafiktreiber für einen Grafikchip, über denselben Dienst, den NVIDIAs eigene
/// Software nutzt. Geladen wird das Paket ausschließlich von download.nvidia.com.
/// </summary>
internal sealed class NvidiaClient(HttpClient http)
{
    private const string Endpoint =
        "https://gfwsl.geforce.com/nvidia_web_services/controller.gfeclientcontent.NG.php/com.nvidia.services.GFEClientContent_NG.getDispDrvrByDevid/";

    public async Task<NvidiaDriver?> LookupAsync(string deviceId, bool laptop, CancellationToken ct)
    {
        var query = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["dIDa"] = new[] { $"{deviceId.ToUpperInvariant()}_10DE" },
            ["osC"] = "10.0", ["osB"] = "19041", ["is6"] = "1", ["lg"] = "1033",
            ["iLp"] = laptop ? "1" : "0", ["prvMd"] = "0", ["gcV"] = "3.25.1.27", ["gIsB"] = "0",
            ["dch"] = "1", ["upCRD"] = "0", ["isCRD"] = "0",
        });
        var json = await http.GetStringAsync(Endpoint + Uri.EscapeDataString(query), ct);
        return Parse(json);
    }

    /// <summary>
    /// Die Beta-Treiber aus der Treibersuche von nvidia.com (GeForce-Grafikkarten für Desktop-PCs, Windows 10 und 11). Meistens gibt es keine.
    /// </summary>
    public async Task<List<NvidiaDriver>> BetasAsync(CancellationToken ct) =>
        ParseSearch(await http.GetStringAsync("https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php" +
            "?func=DriverManualLookup&psid=120&pfid=929&osID=57&languageCode=1033&beta=1&isWHQL=0&dltype=-1&dch=1&upCRD=null&qnf=0&sort1=0&numberOfResults=5", ct))
            .Where(d => d.IsBeta).ToList();

    internal static List<NvidiaDriver> ParseSearch(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new List<NvidiaDriver>();
        if (!doc.RootElement.TryGetProperty("IDS", out var ids) || ids.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in ids.EnumerateArray())
        {
            if (!item.TryGetProperty("downloadInfo", out var i) || i.ValueKind != JsonValueKind.Object) continue;
            string S(string name) => i.TryGetProperty(name, out var v) ? Uri.UnescapeDataString(v.ToString()) : "";
            if (S("DownloadURL").Length == 0) continue;
            DateTime? release = DateTime.TryParse(S("ReleaseDateTime"), CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;
            result.Add(new NvidiaDriver(S("Name"), S("Version"), S("DownloadURL"), release, S("IsWHQL") == "1", S("IsBeta") == "1"));
        }
        return result;
    }

    internal static NvidiaDriver? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("DriverAttributes", out var a) || a.ValueKind != JsonValueKind.Object) return null;
        string S(string name) => a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        bool B(string name) => a.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.Number ? v.GetInt32() == 1 : v.ToString() == "1");
        var url = S("DownloadURLAdmin");
        if (url.Length == 0) url = S("DownloadURL");
        if (url.Length == 0) return null;
        DateTime? release = DateTime.TryParse(S("ReleaseDateTime"), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;
        return new NvidiaDriver(S("Name"), S("Version"), url.Replace("\\/", "/"), release, B("IsWHQL"), B("IsBeta"));
    }
}
