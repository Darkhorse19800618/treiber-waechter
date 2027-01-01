using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using TreiberWaechter.Core;
using TreiberWaechter.Pruefdienst;

// Prüfdienst: erstellt die signierte Treiberliste für den Treiber-Wächter.
// Aufruf: TreiberWaechter.Pruefdienst <suchbegriffe.json> <ausgabeordner> [vorherige-treiberliste.json]
// Zusätzlich werden die Gerätekennungsdateien im Ordner "geraete" neben suchbegriffe.json gelesen (vom Testlauf weiterer PCs).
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
var deviceDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0]))!, "geraete");
if (Directory.Exists(deviceDir))
{
    foreach (var file in Directory.EnumerateFiles(deviceDir, "*.txt").Order())
        foreach (var q in DeviceIdQueries.FromFile(File.ReadLines(file)))
            if (!queries.Any(t => string.Equals(t.Query, q, StringComparison.OrdinalIgnoreCase)))
                queries.Add(new SearchTerm(q, null, q.Contains("&SUBSYS_") ? 3 : 2));
}
var output = Directory.CreateDirectory(args[1]).FullName;
var previous = args.Length > 2 && File.Exists(args[2])
    ? JsonSerializer.Deserialize<DriverCatalog>(File.ReadAllBytes(args[2]), Json.Options)
    : null;
// Pakete, die schon einmal geprüft wurden und nichts Brauchbares enthielten, nicht jeden Tag neu laden.
var emptyFile = args.Length > 2 ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[2]))!, "vorherige-geprueft.json") : "";
var knownEmpty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
try
{
    if (File.Exists(emptyFile) && new FileInfo(emptyFile).Length > 0)
        knownEmpty.UnionWith(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(emptyFile), Json.Options) ?? []);
}
catch (JsonException) { }
var stillEmpty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
// Der erste Lauf mit vielen neuen Suchbegriffen lädt viele Gigabyte. Nach dieser Zeit werden keine neuen Pakete mehr
// geladen, damit die Liste trotzdem veröffentlicht wird; der nächste Lauf macht dort weiter.
var budget = TimeSpan.FromMinutes(int.TryParse(Environment.GetEnvironmentVariable("TW_ZEITBUDGET_MINUTEN"), out var minutes) ? minutes : 200);
var started = Stopwatch.StartNew();
var postponed = 0;
var checkedThisRun = new Dictionary<string, List<CatalogEntry>>(StringComparer.OrdinalIgnoreCase);

using var http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = TimeSpan.FromMinutes(20) };
http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TreiberWaechter-Pruefdienst", "1.0"));
var client = new UpdateCatalogClient(http);
var work = Directory.CreateTempSubdirectory("pruefdienst").FullName;
var now = DateTime.UtcNow;

var entries = new List<CatalogEntry>();
var report = new List<string> { "| Suche | Ergebnis |", "|---|---|" };
var failures = 0;
var maxAge = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
// Ohne Microsofts Sperrliste (N02) wird keine Liste erstellt; dann gilt die vorige weiter.
var blocklist = DriverBlocklist.Parse(DriverBlocklist.Download());
Console.WriteLine($"Microsoft-Sperrliste: {blocklist.HashCount} Prüfsummen, {blocklist.NameCount} Dateinamen.");
var downloaded = 0;

foreach (var term in queries)
{
    try
    {
        var hits = HitFilter.Newest(await SearchWithRetryAsync(term), term.ByName)
            // Firmware gehört nicht zum Programm (Lastenheft, Abgrenzung).
            .Where(h => !h.Title.Contains("Firmware", StringComparison.OrdinalIgnoreCase))
            .Where(h => h.Classification.Contains("Driver", StringComparison.OrdinalIgnoreCase))
            .Where(h => h.Products.Contains("Windows 11", StringComparison.OrdinalIgnoreCase) || h.Products.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))
            .Where(h => !h.Title.Contains("ARM64", StringComparison.OrdinalIgnoreCase))
            .Where(h => h.LastUpdated is null || h.LastUpdated > now.AddYears(-term.MaxAgeYears))
            .OrderByDescending(h => h.LastUpdated)
            .Take(term.MaxResults)
            .ToList();

        var added = 0;
        foreach (var hit in hits)
        {
            if (checkedThisRun.TryGetValue(hit.UpdateId, out var done))
            {
                foreach (var e in done) maxAge[e.Id] = Math.Max(maxAge.GetValueOrDefault(e.Id), term.MaxAgeYears);
                added += done.Count;
                continue;
            }
            if (knownEmpty.Contains(hit.UpdateId))
            {
                stillEmpty.Add(hit.UpdateId);
                continue;
            }
            // Bereits geprüfte Pakete aus der letzten Liste übernehmen, statt sie jeden Tag neu zu laden.
            var found = previous?.Entries.Where(e => e.Id.StartsWith($"muc2-{hit.UpdateId}-", StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
            if (found.Count == 0 && started.Elapsed > budget)
            {
                postponed++;
                continue;
            }
            if (found.Count == 0)
            {
                found = await CheckPackageAsync(hit, term);
                downloaded++;
                if (found.Count == 0) stillEmpty.Add(hit.UpdateId);
            }
            foreach (var e in found) maxAge[e.Id] = Math.Max(maxAge.GetValueOrDefault(e.Id), term.MaxAgeYears);
            checkedThisRun[hit.UpdateId] = found;
            entries.AddRange(found);
            added += found.Count;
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
// NVIDIA direkt: aktueller Grafiktreiber je Grafikchip (Desktop und Notebook).
var nvidia = new NvidiaClient(http);
var nvidiaChips = queries.Select(q => System.Text.RegularExpressions.Regex.Match(q.Query, @"VEN_10DE&DEV_([0-9A-F]{4})", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
    .Where(m => m.Success).Select(m => m.Groups[1].Value.ToUpperInvariant()).Distinct().ToList();
var nvidiaPackages = new Dictionary<string, NvidiaDriver>(StringComparer.OrdinalIgnoreCase);
var nvidiaBetas = new List<NvidiaDriver>();
foreach (var chip in nvidiaChips)
{
    foreach (var laptop in new[] { false, true })
    {
        try
        {
            await Task.Delay(300);
            if (await nvidia.LookupAsync(chip, laptop, CancellationToken.None) is not { } d || !CatalogRules.IsAllowedUrl(d.DownloadUrl)) continue;
            if (d.IsBeta) nvidiaBetas.Add(d);
            else if (d.IsWhql) nvidiaPackages.TryAdd(d.DownloadUrl, d);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            Console.Error.WriteLine($"NVIDIA {chip}: {ex.Message}");
        }
    }
}
foreach (var (url, driver) in nvidiaPackages)
{
    var prefix = "nv-" + Path.GetFileNameWithoutExtension(new Uri(url).AbsolutePath).ToLowerInvariant() + "-";
    try
    {
        var found = previous?.Entries.Where(e => e.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
        if (found.Count == 0)
        {
            found = await CheckVendorArchiveAsync(url, "NVIDIA", $"NVIDIA {driver.Name} {driver.Version}", driver.ReleaseUtc, "7z-exe", ["Display.Driver", "HDAudio"], prefix);
            downloaded++;
        }
        entries.AddRange(found);
        report.Add($"| NVIDIA {driver.Version} ({Path.GetFileName(new Uri(url).AbsolutePath)}) | {found.Count} geprüfte Treiber |");
    }
    catch (Exception ex)
    {
        report.Add($"| NVIDIA {driver.Version} | Fehler: {ex.Message} |");
        Console.Error.WriteLine($"NVIDIA {url}: {ex}");
    }
}

// Intel direkt: das zip mit allen Treibern für Intel-Netzwerkkarten (Grafik, WLAN und Bluetooth liefert Intel nur in
// Installationsprogrammen, die Windows nicht entpacken kann; diese Treiber kommen aus dem Microsoft-Katalog).
try
{
    foreach (var package in await new IntelClient(http).NetworkPackagesAsync(CancellationToken.None))
    {
        var prefix = $"intel-{package.Sha1[..12].ToLowerInvariant()}-";
        var found = previous?.Entries.Where(e => e.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
        if (found.Count == 0)
        {
            found = await CheckVendorArchiveAsync(package.Url, "Intel", $"{package.Name} {package.Version}", package.ReleaseUtc, "zip", [], prefix);
            downloaded++;
        }
        entries.AddRange(found);
        report.Add($"| {package.Name} {package.Version} | {found.Count} geprüfte Treiber |");
    }
}
catch (Exception ex)
{
    report.Add($"| Intel | Fehler: {ex.Message} |");
    Console.Error.WriteLine($"Intel: {ex}");
}

// Vorabversionen (F18) kommen in eine eigene Liste, die nur PCs mit erlaubten Beta-Treibern lesen. Es gelten dieselben Prüfungen.
var betaEntries = new List<CatalogEntry>();
var previousBetaFile = args.Length > 2 ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[2]))!, "vorherige-beta-liste.json") : "";
var previousBeta = File.Exists(previousBetaFile) && new FileInfo(previousBetaFile).Length > 0
    ? JsonSerializer.Deserialize<DriverCatalog>(File.ReadAllBytes(previousBetaFile), Json.Options)
    : null;
try { nvidiaBetas.AddRange(await nvidia.BetasAsync(CancellationToken.None)); }
catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException) { report.Add($"| NVIDIA Beta | Fehler: {ex.Message} |"); }
var betaFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0]))!, "beta.json");
var betas = nvidiaBetas.Select(d => new BetaPackage("NVIDIA", $"NVIDIA {d.Name} {d.Version}", d.Version, d.DownloadUrl, d.ReleaseUtc)).ToList();
if (File.Exists(betaFile)) betas.AddRange(JsonSerializer.Deserialize<List<BetaPackage>>(File.ReadAllText(betaFile), Json.Options) ?? []);
foreach (var beta in BetaPackage.Worthwhile(betas, nvidiaPackages.Values.Select(d => d.Version)))
{
    try
    {
        if (!CatalogRules.IsAllowedUrl(beta.Url)) throw new InvalidOperationException("Downloadadresse ist kein freigegebener Herstellerserver.");
        var prefix = "beta-" + Path.GetFileNameWithoutExtension(new Uri(beta.Url).AbsolutePath).ToLowerInvariant() + "-";
        var found = previousBeta?.Entries.Where(e => e.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
        if (found.Count == 0)
        {
            found = await CheckVendorArchiveAsync(beta.Url, beta.Vendor, $"{beta.Title} (Beta)", beta.ReleasedUtc, "7z-exe", ["Display.Driver", "HDAudio"], prefix);
            downloaded++;
        }
        betaEntries.AddRange(found.Select(e => e with { IsBeta = true }));
        report.Add($"| Beta: {beta.Title} | {found.Count} geprüfte Treiber |");
    }
    catch (Exception ex)
    {
        report.Add($"| Beta: {beta.Title} | Fehler: {ex.Message} |");
        Console.Error.WriteLine($"Beta {beta.Url}: {ex}");
    }
}

// Auch übernommene Einträge aus älteren Listen ohne diese Regel bereinigen.
entries = entries.Select(e => e with { HardwareIds = OnlyMatchingSubsystems(e.HardwareIds).Where(h => !h.StartsWith("UEFI\\", StringComparison.OrdinalIgnoreCase)).ToList() }).Where(e => e.HardwareIds.Count > 0).ToList();
entries = entries.GroupBy(e => (e.Sha256, e.InfPath.ToLowerInvariant())).Select(g => g.OrderByDescending(e => e.PublishedUtc).First()).Where(e => e.DriverDate > now.AddYears(-maxAge.GetValueOrDefault(e.Id, 2))).OrderBy(e => e.Vendor).ThenBy(e => e.Title).ToList();

var catalog = new DriverCatalog
{
    CreatedUtc = now,
    ExpiresUtc = now.AddDays(14),
    Entries = entries,
    BlockedSha256 = previous?.BlockedSha256 ?? [],
};
var bytes = JsonSerializer.SerializeToUtf8Bytes(catalog, Json.Options);
var betaBytes = JsonSerializer.SerializeToUtf8Bytes(catalog with { Entries = betaEntries }, Json.Options);
using (var key = ECDsa.Create())
{
    key.ImportFromPem(keyPem);
    foreach (var (file, content) in new[] { ("treiberliste.json", bytes), ("beta-liste.json", betaBytes) })
    {
        var signature = CatalogSignature.Sign(content, key);
        // Selbstkontrolle mit dem öffentlichen Schlüssel, bevor veröffentlicht wird.
        CatalogSignature.Verify(content, signature, key.ExportSubjectPublicKeyInfoPem(), now);
        await File.WriteAllBytesAsync(Path.Combine(output, file), content);
        await File.WriteAllTextAsync(Path.Combine(output, file + ".sig"), Convert.ToBase64String(signature));
    }
}
// Pakete, die nach allen Filtern nichts zur Liste beitragen (zu alt, doppelt, nur fremde Baugruppen), ebenfalls merken,
// sonst würden sie jeden Tag neu geladen.
var finalIds = entries.Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
foreach (var (updateId, found) in checkedThisRun)
    if (!found.Any(e => finalIds.Contains(e.Id))) stillEmpty.Add(updateId);
await File.WriteAllTextAsync(Path.Combine(output, "geprueft.json"), JsonSerializer.Serialize(stillEmpty.Order(StringComparer.OrdinalIgnoreCase), Json.Options));

string publicPem;
using (var k = ECDsa.Create()) { k.ImportFromPem(keyPem); publicPem = k.ExportSubjectPublicKeyInfoPem(); }
report.Insert(0, $"## Treiberliste vom {now:yyyy-MM-dd HH:mm} UTC: {entries.Count} Treiber und {betaEntries.Count} Beta-Treiber, {bytes.Length / 1024} KB\n\n" +
                 $"{queries.Count} Suchen, {downloaded} Pakete neu geladen, {stillEmpty.Count} Pakete ohne brauchbaren Treiber übersprungen, {postponed} aus Zeitgründen auf den nächsten Lauf verschoben.\n");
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
        try { await CheckCabAsync(url, dir, hit, term, result); }
        // Große Pakete (Grafiktreiber) sofort löschen, sonst läuft die Platte des Runners voll.
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
    return result;
}

async Task CheckCabAsync(string url, string dir, CatalogHit hit, SearchTerm term, List<CatalogEntry> result)
{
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
        if (inf.Class is { } cls && (cls.Equals("Extension", StringComparison.OrdinalIgnoreCase) || cls.Equals("SoftwareComponent", StringComparison.OrdinalIgnoreCase) || cls.Equals("Firmware", StringComparison.OrdinalIgnoreCase)))
            continue;
        var cat = inf.CatalogFile is null ? null : Path.Combine(Path.GetDirectoryName(infPath)!, inf.CatalogFile);
        // Nur von Microsoft geprüfte Treiber (WHQL-Signatur) kommen auf die Liste.
        if (cat is null || !File.Exists(cat) || !IsWhqlSigned(cat))
        {
            Console.WriteLine($"Verworfen (keine gültige WHQL-Signatur): {hit.Title} / {Path.GetFileName(infPath)}");
            continue;
        }
        if (Blocked(infPath) is { } reason)
        {
            Console.WriteLine($"Verworfen (Sperrliste): {hit.Title}: {reason}");
            continue;
        }
        // Allgemeine Chip-IDs aus Paketen streichen, die für bestimmte Baugruppen angepasst sind (z. B. Dell-Soundtreiber).
        // So passen sie auch bei älteren Programmversionen nur auf genau diese Baugruppen.
        var hardwareIds = OnlyMatchingSubsystems(inf.HardwareIds);
        if (hardwareIds.Count == 0) continue;
        var relative = Path.GetRelativePath(extracted, infPath).Replace('\\', '/');
        result.Add(new CatalogEntry
        {
            Id = $"muc2-{hit.UpdateId}-{Path.GetFileNameWithoutExtension(infPath).ToLowerInvariant()}",
            Vendor = term.Vendor ?? inf.Provider ?? "Unbekannt",
            Title = hit.Title,
            HardwareIds = hardwareIds,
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

// NVIDIA-Pakete sind 7-Zip-Archive mit Startprogramm, Intel liefert Netzwerktreiber als zip. Entpackt wird mit dem tar.exe von Windows, genau wie später
// auf den PCs; es wird nichts aus dem Paket ausgeführt.
async Task<List<CatalogEntry>> CheckVendorArchiveAsync(string url, string vendor, string title, DateTime? released, string packageType, string[] folders, string idPrefix)
{
    var result = new List<CatalogEntry>();
    var dir = Directory.CreateDirectory(Path.Combine(work, Guid.NewGuid().ToString("N")[..8])).FullName;
    try
    {
        var exe = Path.Combine(dir, "paket.bin");
        await using (var file = File.Create(exe))
        await using (var body = await http.GetStreamAsync(url))
            await body.CopyToAsync(file);
        string sha;
        await using (var stream = File.OpenRead(exe))
            sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream));
        var size = new FileInfo(exe).Length;
        var extracted = Directory.CreateDirectory(Path.Combine(dir, "x")).FullName;
        var tar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe");
        foreach (var folder in folders.Length > 0 ? folders : [""])
        {
            var (exit, text) = Run(tar, $"-xf \"{exe}\" -C \"{extracted}\" {folder}".TrimEnd());
            if (exit != 0) Console.WriteLine($"  tar {folder}: Code {exit} {text.Trim()}");
        }
        foreach (var infPath in Directory.EnumerateFiles(extracted, "*.inf", SearchOption.AllDirectories))
        {
            var infText = InfParser.ReadFile(infPath);
            var inf = InfParser.Parse(infText);
            // Reine Server-Treiber überspringen; Intel legt sie mit ins selbe Paket.
            if (InfParser.MinOsBuild(infText) is not { } minBuild) continue;
            int? maxBuild = null;
            if (vendor == "Intel")
            {
                if (IntelClient.WindowsRange(Path.GetRelativePath(extracted, infPath)) is not { } range) continue;
                minBuild = Math.Max(minBuild, range.Min);
                maxBuild = range.Max;
            }
            if (inf.HardwareIds.Count == 0 || inf.DriverDate is null || DriverVersion.Parse(inf.DriverVersion) is null) continue;
            var cat = inf.CatalogFile is null ? null : Directory.EnumerateFiles(Path.GetDirectoryName(infPath)!)
                .FirstOrDefault(f => string.Equals(Path.GetFileName(f), inf.CatalogFile, StringComparison.OrdinalIgnoreCase));
            if (cat is null || !IsWhqlSigned(cat))
            {
                Console.WriteLine($"Verworfen (keine gültige WHQL-Signatur): {title} / {Path.GetFileName(infPath)}");
                continue;
            }
            if (Blocked(infPath) is { } reason)
            {
                Console.WriteLine($"Verworfen (Sperrliste): {title}: {reason}");
                continue;
            }
            var hardwareIds = OnlyMatchingSubsystems(inf.HardwareIds);
            if (hardwareIds.Count == 0) continue;
            result.Add(new CatalogEntry
            {
                Id = idPrefix + (folders.Length > 0 ? Path.GetFileNameWithoutExtension(infPath) : Path.GetRelativePath(extracted, infPath).Replace('\\', '-').Replace('/', '-')).ToLowerInvariant(),
                Vendor = vendor,
                Title = title,
                HardwareIds = hardwareIds,
                DriverVersion = inf.DriverVersion!,
                DriverDate = inf.DriverDate.Value,
                PublishedUtc = released ?? now,
                Url = url,
                Sha256 = sha,
                Size = size,
                PackageType = packageType,
                InfPath = Path.GetRelativePath(extracted, infPath).Replace('\\', '/'),
                MinOsBuild = minBuild,
                MaxOsBuild = maxBuild,
            });
        }
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    return result;
}

string? Blocked(string infPath) =>
    Directory.EnumerateFiles(Path.GetDirectoryName(infPath)!, "*.sys", SearchOption.AllDirectories).Select(blocklist.CheckFile).FirstOrDefault(r => r is not null);

async Task<List<CatalogHit>> SearchWithRetryAsync(SearchTerm term)
{
    var all = new List<CatalogHit>();
    for (var page = 0; page < Math.Max(1, term.Pages); page++)
    {
        var hits = await SearchPageAsync(term.Query, page);
        all.AddRange(hits.Where(h => all.All(a => a.UpdateId != h.UpdateId)));
        if (hits.Count < 25) break;
    }
    return all;
}

async Task<List<CatalogHit>> SearchPageAsync(string query, int page)
{
    // Den Katalog nicht mit Anfragen überhäufen; bei einem Fehler einmal nach kurzer Pause wiederholen.
    await Task.Delay(500);
    try { return await client.SearchAsync(query, CancellationToken.None, page); }
    catch (HttpRequestException)
    {
        await Task.Delay(TimeSpan.FromSeconds(10));
        return await client.SearchAsync(query, CancellationToken.None, page);
    }
}

static List<string> OnlyMatchingSubsystems(List<string> ids)
{
    var set = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
    return ids.Where(h => !CatalogRules.IsMeantForOtherSubsystems(h, set)).ToList();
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

/// <param name="MaxAgeYears">So alt darf ein Treiber höchstens sein. Höher bei Herstellern, die selten neue Treiber liefern.</param>
/// <param name="Pages">Wie viele Ergebnisseiten (je 25 Zeilen, neueste zuerst) gelesen werden.</param>
/// <param name="ByName">Suche nach Hersteller statt Gerätekennung: je Treibername nur die neuesten Pakete, ohne Firmware und Zusatzsoftware.</param>
internal sealed record SearchTerm(string Query, string? Vendor = null, int MaxResults = 3, int MaxAgeYears = 2, int Pages = 1, bool ByName = false);
