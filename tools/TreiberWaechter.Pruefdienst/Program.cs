using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using TreiberWaechter.Core;
using TreiberWaechter.Pruefdienst;

// Prüfdienst: erstellt die signierte Treiberliste für den Treiber-Wächter.
// Aufruf: TreiberWaechter.Pruefdienst <suchbegriffe.json> <ausgabeordner> [vorherige-treiberliste.json]
// Der private Schlüssel kommt aus der Umgebungsvariable TW_SIGNING_KEY (PEM, ECDSA P-256).

if (args.Length < 2)
{
    Console.Error.WriteLine("Aufruf: TreiberWaechter.Pruefdienst <suchbegriffe.json> <ausgabeordner> [vorherige-treiberliste.json]");
    return 2;
}

var keyPem = Environment.GetEnvironmentVariable("TW_SIGNING_KEY");
if (string.IsNullOrWhiteSpace(keyPem))
{
    Console.Error.WriteLine("TW_SIGNING_KEY fehlt.");
    return 2;
}
if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Der Prüfdienst braucht Windows (Entpacken und Signaturprüfung der Treiberpakete).");
    return 2;
}

var queries = JsonSerializer.Deserialize<List<SearchTerm>>(File.ReadAllText(args[0]), Json.Options) ?? [];
var output = Directory.CreateDirectory(args[1]).FullName;
var previous = args.Length > 2 && File.Exists(args[2])
    ? JsonSerializer.Deserialize<DriverCatalog>(File.ReadAllBytes(args[2]), Json.Options)
    : null;

using var http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = TimeSpan.FromMinutes(20) };
http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TreiberWaechter-Pruefdienst", "1.0"));
var client = new UpdateCatalogClient(http);
var work = Directory.CreateTempSubdirectory("pruefdienst").FullName;
var now = DateTime.UtcNow;

var entries = new List<CatalogEntry>();
var report = new List<string> { "| Suche | Ergebnis |", "|---|---|" };
var failures = 0;

foreach (var term in queries)
{
    try
    {
        var hits = (await client.SearchAsync(term.Query, CancellationToken.None))
            .Where(h => h.Classification.Contains("Driver", StringComparison.OrdinalIgnoreCase))
            .Where(h => h.Products.Contains("Windows 11", StringComparison.OrdinalIgnoreCase) || h.Products.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))
            .Where(h => !h.Title.Contains("ARM64", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(h => h.LastUpdated)
            .Take(term.MaxResults)
            .ToList();

        var added = 0;
        foreach (var hit in hits)
        {
            // Bereits geprüfte Pakete aus der letzten Liste übernehmen, statt sie jeden Tag neu zu laden.
            var known = previous?.Entries.Where(e => e.Id.StartsWith($"muc2-{hit.UpdateId}-", StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
            if (known.Count > 0)
            {
                entries.AddRange(known);
                added += known.Count;
                continue;
            }
            var checkedEntries = await CheckPackageAsync(hit, term);
            entries.AddRange(checkedEntries);
            added += checkedEntries.Count;
        }
        report.Add($"| {term.Query} | {hits.Count} Treffer, {added} geprüfte Treiber |");
    }
    catch (Exception ex)
    {
        failures++;
        report.Add($"| {term.Query} | Fehler: {ex.Message} |");
        Console.Error.WriteLine($"{term.Query}: {ex}");
    }
}

// Doppelte (gleiches Paket, gleiche INF; der Katalog führt dasselbe Paket oft für mehrere Windows-Versionen) entfernen, ältere als 2 Jahre weglassen.
entries = entries.GroupBy(e => (e.Sha256, e.InfPath.ToLowerInvariant())).Select(g => g.OrderByDescending(e => e.PublishedUtc).First()).Where(e => e.DriverDate > now.AddYears(-2)).OrderBy(e => e.Vendor).ThenBy(e => e.Title).ToList();

var catalog = new DriverCatalog
{
    CreatedUtc = now,
    ExpiresUtc = now.AddDays(14),
    Entries = entries,
    BlockedSha256 = previous?.BlockedSha256 ?? [],
};
var bytes = JsonSerializer.SerializeToUtf8Bytes(catalog, Json.Options);
using (var key = ECDsa.Create())
{
    key.ImportFromPem(keyPem);
    var signature = CatalogSignature.Sign(bytes, key);
    // Selbstkontrolle mit dem öffentlichen Schlüssel, bevor veröffentlicht wird.
    CatalogSignature.Verify(bytes, signature, key.ExportSubjectPublicKeyInfoPem(), now);
    await File.WriteAllBytesAsync(Path.Combine(output, "treiberliste.json"), bytes);
    await File.WriteAllTextAsync(Path.Combine(output, "treiberliste.json.sig"), Convert.ToBase64String(signature));
}

string publicPem;
using (var k = ECDsa.Create()) { k.ImportFromPem(keyPem); publicPem = k.ExportSubjectPublicKeyInfoPem(); }
report.Insert(0, $"## Treiberliste vom {now:yyyy-MM-dd HH:mm} UTC: {entries.Count} Treiber\n");
// Der öffentliche Schlüssel ist nicht geheim. So lässt sich prüfen, ob er zum eingebauten passt.
report.Add($"\nÖffentlicher Schlüssel des Secrets:\n```\n{publicPem}\n```");
var summary = string.Join('\n', report);
Console.WriteLine(summary);
if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summaryFile)
    await File.AppendAllTextAsync(summaryFile, summary + "\n");

try { Directory.Delete(work, recursive: true); } catch (IOException) { }
// Nur abbrechen, wenn alles fehlschlug; einzelne Fehler stehen im Bericht.
return failures == queries.Count && queries.Count > 0 ? 1 : 0;

async Task<List<CatalogEntry>> CheckPackageAsync(CatalogHit hit, SearchTerm term)
{
    var result = new List<CatalogEntry>();
    var urls = (await client.GetDownloadUrlsAsync(hit.UpdateId, CancellationToken.None))
        .Where(u => u.EndsWith(".cab", StringComparison.OrdinalIgnoreCase) && CatalogRules.IsAllowedUrl(u))
        .ToList();
    foreach (var url in urls)
    {
        var dir = Directory.CreateDirectory(Path.Combine(work, Guid.NewGuid().ToString("N")[..8])).FullName;
        var cab = Path.Combine(dir, "paket.cab");
        await using (var file = File.Create(cab))
        await using (var body = await http.GetStreamAsync(url))
            await body.CopyToAsync(file);
        string sha;
        await using (var stream = File.OpenRead(cab))
            sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream));
        var size = new FileInfo(cab).Length;

        var extracted = Path.Combine(dir, "x");
        Directory.CreateDirectory(extracted);
        var (exit, text) = Run("expand.exe", $"\"{cab}\" -F:* \"{extracted}\"");
        if (exit != 0) throw new InvalidOperationException($"Entpacken fehlgeschlagen: {text}");

        foreach (var infPath in Directory.EnumerateFiles(extracted, "*.inf", SearchOption.AllDirectories))
        {
            var inf = InfParser.Parse(InfParser.ReadFile(infPath));
            if (inf.HardwareIds.Count == 0 || inf.DriverDate is null || DriverVersion.Parse(inf.DriverVersion) is null) continue;
            // Erweiterungs- und Software-INFs ersetzen nicht den Gerätetreiber; die Version des Geräts ändert sich
            // dadurch nicht, und das Programm würde sie immer wieder anbieten.
            if (inf.Class is { } cls && (cls.Equals("Extension", StringComparison.OrdinalIgnoreCase) || cls.Equals("SoftwareComponent", StringComparison.OrdinalIgnoreCase)))
                continue;
            var cat = inf.CatalogFile is null ? null : Path.Combine(Path.GetDirectoryName(infPath)!, inf.CatalogFile);
            // Nur von Microsoft geprüfte Treiber (WHQL-Signatur) kommen auf die Liste.
            if (cat is null || !File.Exists(cat) || !IsWhqlSigned(cat))
            {
                Console.WriteLine($"Verworfen (keine gültige WHQL-Signatur): {hit.Title} / {Path.GetFileName(infPath)}");
                continue;
            }
            var relative = Path.GetRelativePath(extracted, infPath).Replace('\\', '/');
            result.Add(new CatalogEntry
            {
                Id = $"muc2-{hit.UpdateId}-{Path.GetFileNameWithoutExtension(infPath).ToLowerInvariant()}",
                Vendor = term.Vendor ?? inf.Provider ?? "Unbekannt",
                Title = hit.Title,
                HardwareIds = inf.HardwareIds,
                DriverVersion = inf.DriverVersion!,
                DriverDate = inf.DriverDate.Value,
                PublishedUtc = hit.LastUpdated ?? now,
                Url = url,
                Sha256 = sha,
                Size = size,
                PackageType = "cab",
                InfPath = relative,
                MinOsBuild = hit.Products.Contains("Windows 10", StringComparison.OrdinalIgnoreCase) ? 19045 : 22000,
            });
        }
    }
    return result;
}

static bool IsWhqlSigned(string catalogFile)
{
    var script = "$s = Get-AuthenticodeSignature -LiteralPath $env:TW_CAT; " +
                 "Write-Output \"$($s.Status)|$($s.SignerCertificate.Subject)|$($s.StatusMessage)\"; " +
                 "if ($s.Status -eq 'Valid' -and $s.SignerCertificate.Subject -like '*Microsoft Windows Hardware Compatibility Publisher*') { exit 0 } else { exit 1 }";
    // pwsh bevorzugen; Windows PowerShell 5.1 lädt aus einer pwsh-Umgebung heraus sonst falsche Module.
    var shell = File.Exists(@"C:\Program Files\PowerShell\7\pwsh.exe") ? @"C:\Program Files\PowerShell\7\pwsh.exe" : "powershell.exe";
    var psi = new ProcessStartInfo(shell, ["-NoProfile", "-NonInteractive", "-Command", script])
    {
        UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
    };
    psi.Environment["TW_CAT"] = catalogFile;
    psi.Environment.Remove("PSModulePath");
    using var p = Process.Start(psi)!;
    var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
    p.WaitForExit(60_000);
    var ok = p.HasExited && p.ExitCode == 0;
    if (!ok) Console.WriteLine($"  Signaturprüfung {Path.GetFileName(catalogFile)}: {output.Trim()}");
    return ok;
}

static (int, string) Run(string file, string arguments)
{
    using var p = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
    var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
    p.WaitForExit();
    return (p.ExitCode, output);
}

internal sealed record SearchTerm(string Query, string? Vendor = null, int MaxResults = 3);
