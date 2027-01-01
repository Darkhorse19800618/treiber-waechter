using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using TreiberWaechter.Core;

namespace TreiberWaechter.Windows;

/// <summary>Wo die signierte Treiberliste liegt und mit welchem Schlüssel sie geprüft wird.</summary>
public static class CatalogConfig
{
    /// <summary>Vom Prüfdienst (GitHub-Ablauf "Prüfdienst") täglich erstellt. Leer = Quelle aus.</summary>
    public const string Url = "https://raw.githubusercontent.com/Darkhorse19800618/treiber-waechter/liste/treiberliste.json";

    /// <summary>Vorabversionen stehen in einer eigenen Liste: Ältere Programmversionen würden sie sonst statt des fertigen Treibers auswählen.</summary>
    public const string BetaUrl = "https://raw.githubusercontent.com/Darkhorse19800618/treiber-waechter/liste/beta-liste.json";

    /// <summary>Öffentlicher Schlüssel (ECDSA P-256) des Prüfdienstes. Der private Schlüssel liegt nur dort.</summary>
    public const string PublicKeyPem = TrustedKeys.PublicKeyPem;
}

/// <summary>
/// Treiberquelle Rang 1/2: Herstellertreiber laut signierter Treiberliste.
/// Pakete kommen nur von den Herstellerservern, werden per SHA-256 geprüft, entpackt und
/// als reines Treiberpaket (INF) über pnputil installiert, ohne Zusatzsoftware der Hersteller (F06).
/// </summary>
public sealed class VendorCatalogSource : IDriverSource, IDisposable
{
    public const string SourceId = "hersteller";
    private const int ErrorSuccessRebootRequired = 3010;
    private const int ErrorNoMoreItems = 259;

    private readonly string _catalogUrl;
    private readonly string _publicKeyPem;
    private readonly string _workRoot;
    private readonly Action<string>? _log;
    private readonly HttpClient _http;
    private DriverCatalog? _catalog;
    // Gesetzt = diese Quelle liefert Beta-Treiber und nur für Geräte, bei denen sie erlaubt sind.
    private Func<Settings>? _betaSettings;

    /// <summary>Quelle für Beta-Treiber (F18). Ohne ein Gerät mit Erlaubnis wird nicht einmal die Liste geladen.</summary>
    public static VendorCatalogSource Beta(string workRoot, Func<Settings> settings, Action<string>? log = null,
        string url = CatalogConfig.BetaUrl, string publicKeyPem = CatalogConfig.PublicKeyPem) =>
        new(url, publicKeyPem, workRoot, log) { _betaSettings = settings };

    public VendorCatalogSource(string catalogUrl, string publicKeyPem, string workRoot, Action<string>? log = null)
    {
        _catalogUrl = catalogUrl;
        _publicKeyPem = publicKeyPem;
        _workRoot = workRoot;
        _log = log;
        // Keine automatischen Weiterleitungen: jede Adresse muss selbst auf der Freigabeliste stehen.
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromMinutes(30),
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TreiberWaechter", "0.3.3"));
    }

    public string Id => _betaSettings is null ? SourceId : SourceId + "-beta";
    public string DisplayName => _betaSettings is null ? "Hersteller (geprüfte Liste)" : "Hersteller (Beta-Treiber)";
    public int Rank => 1;
    public bool IsConfigured => _catalogUrl.Length > 0 && _publicKeyPem.Length > 0;

    private string CachePath => Path.Combine(_workRoot, "treiberliste.json");
    private string Downloads => Path.Combine(_workRoot, "Downloads");

    public async Task<IReadOnlyList<DriverOffer>> SearchAsync(IReadOnlyList<DeviceInfo> devices, CancellationToken ct)
    {
        if (!IsConfigured)
        {
            _log?.Invoke("Herstellerliste: ausgeschaltet, weil in dieser Version noch kein Schlüssel eingebaut ist.");
            return [];
        }
        if (_betaSettings?.Invoke() is { } settings)
        {
            devices = devices.Where(d => settings.IsBetaAllowed(d.InstanceId)).ToList();
            if (devices.Count == 0) return [];
        }
        try { _catalog = await LoadCatalogAsync(ct); }
        catch (HttpRequestException ex) when (_betaSettings is not null && ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            _log?.Invoke($"{DisplayName}: noch keine Liste veröffentlicht.");
            return [];
        }
        // Die Listen nie vermischen, auch wenn jemand sie vertauscht: Beta-Treiber nur aus der Beta-Liste und umgekehrt.
        _catalog = _catalog with { Entries = _catalog.Entries.Where(e => e.IsBeta == _betaSettings is not null).ToList() };
        _log?.Invoke($"{DisplayName}: geladen und Signatur geprüft (erstellt {_catalog.CreatedUtc:dd.MM.yyyy HH:mm} UTC, gültig bis {_catalog.ExpiresUtc:dd.MM.yyyy}).");
        var offers = CatalogRules.ToOffers(Id, _catalog, devices, Environment.OSVersion.Version.Build, _log);
        _log?.Invoke($"{DisplayName}: {_catalog.Entries.Count} Einträge, {offers.Count} passend zu Geräten dieses PCs.");
        foreach (var offer in offers)
        {
            var device = devices.First(d => d.Matches(offer.HardwareId));
            var newer = DriverVersion.IsNewer(offer, device.Driver);
            _log?.Invoke($"  {device.Name}: installiert {device.Driver?.Version ?? "kein Treiber"}, Liste {offer.DriverVersion} vom {offer.DriverDate:dd.MM.yyyy}" +
                         (!newer ? " -> nicht neuer, bleibt"
                          : UpdatePlanner.InstalledMatchesMoreSpecifically(device, offer) ? " -> neuer, aber der installierte Treiber ist genau für dieses Gerät gemacht; Windows behält ihn, bleibt"
                          : " -> neuer"));
        }
        // Für die Installation genügen die passenden Einträge. Die ganze Liste belegt sonst bis zur nächsten Prüfung viele MB.
        var needed = offers.Select(o => o.OfferId).ToHashSet();
        _catalog = _catalog with { Entries = _catalog.Entries.Where(e => needed.Contains(e.Id)).ToList() };
        return offers;
    }

    private async Task<DriverCatalog> LoadCatalogAsync(CancellationToken ct)
    {
        try
        {
            var bytes = await _http.GetByteArrayAsync(_catalogUrl, ct);
            var signature = Convert.FromBase64String((await _http.GetStringAsync(_catalogUrl + ".sig", ct)).Trim());
            var catalog = CatalogSignature.Verify(bytes, signature, _publicKeyPem, DateTime.UtcNow);
            Directory.CreateDirectory(_workRoot);
            AtomicFile.WriteAllBytes(CachePath, bytes);
            File.WriteAllText(CachePath + ".sig", Convert.ToBase64String(signature));
            return catalog;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // Ohne Verbindung die zuletzt geprüfte Liste nehmen, solange sie nicht abgelaufen ist.
            if (File.Exists(CachePath) && File.Exists(CachePath + ".sig"))
            {
                _log?.Invoke($"Treiberliste nicht erreichbar ({ex.Message}), nutze die zuletzt geladene.");
                return CatalogSignature.Verify(await File.ReadAllBytesAsync(CachePath, ct),
                    Convert.FromBase64String(await File.ReadAllTextAsync(CachePath + ".sig", ct)), _publicKeyPem, DateTime.UtcNow);
            }
            throw;
        }
    }

    public async Task<InstallOutcome> InstallAsync(DriverOffer offer, CancellationToken ct)
    {
        var entry = _catalog?.Entries.FirstOrDefault(e => e.Id == offer.OfferId);
        if (entry is null) return new(InstallResult.Fehlgeschlagen, "Der Treiber steht nicht mehr in der Treiberliste.");

        var blocked = _catalog!.BlockedSha256.Select(h => h.ToLowerInvariant()).ToHashSet();
        if (CatalogRules.Validate(entry, Environment.OSVersion.Version.Build, blocked) is { } problem)
            return new(InstallResult.Fehlgeschlagen, problem);

        var extractDir = Path.Combine(_workRoot, "Entpackt", entry.Id);
        try
        {
            if (entry.PackageType.Equals("7z-exe", StringComparison.OrdinalIgnoreCase) && !EnoughSpace(entry.Size * 4))
                return new(InstallResult.Fehlgeschlagen,
                    $"Zu wenig freier Speicher auf dem Systemlaufwerk: Zum Entpacken werden etwa {entry.Size * 4 / 1_000_000_000.0:0.#} GB gebraucht.");
            var package = await DownloadAsync(entry, ct);
            TryDelete(extractDir);
            Extract(package, entry, extractDir);
            var inf = Path.GetFullPath(Path.Combine(extractDir, entry.InfPath));
            if (!inf.StartsWith(Path.GetFullPath(extractDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(inf))
                return new(InstallResult.Fehlgeschlagen, "Die INF-Datei fehlt im Paket.");

            // pnputil installiert nur gültig signierte Treiber (N01) und nur auf passende Geräte.
            var (exit, output) = DriverBackup.Run("pnputil.exe", $"/add-driver \"{inf}\" /install", TimeSpan.FromMinutes(15));
            _log?.Invoke($"pnputil Code {exit}: {output.Trim()}");
            File.Delete(package); // Nach Erfolg oder Fehler neu laden, nie ein halbes Paket wiederverwenden.
            return exit switch
            {
                0 => new(InstallResult.Installiert, "Installiert."),
                ErrorSuccessRebootRequired => new(InstallResult.NeustartNoetig, "Neustart nötig."),
                ErrorNoMoreItems => new(InstallResult.Fehlgeschlagen, "Windows hat den Treiber für kein Gerät übernommen."),
                _ => new(InstallResult.Fehlgeschlagen, $"pnputil meldet Code {exit}."),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or CatalogException or UnauthorizedAccessException)
        {
            return new(InstallResult.Fehlgeschlagen, ex.Message);
        }
        finally
        {
            TryDelete(extractDir);
        }
    }

    /// <summary>Lädt fortsetzbar (F05) und prüft Größe und SHA-256 gegen die Liste.</summary>
    private async Task<string> DownloadAsync(CatalogEntry entry, CancellationToken ct)
    {
        Directory.CreateDirectory(Downloads);
        var target = Path.Combine(Downloads, entry.Sha256.ToLowerInvariant() + "." + entry.PackageType.ToLowerInvariant());
        var partial = target + ".teil";

        if (!File.Exists(target))
        {
            var have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
            using var request = new HttpRequestMessage(HttpMethod.Get, entry.Url);
            if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new HttpRequestException("Der Herstellerserver leitet um; die Treiberliste muss aktualisiert werden.");
            response.EnsureSuccessStatusCode();
            var append = have > 0 && response.StatusCode == System.Net.HttpStatusCode.PartialContent;
            await using (var file = new FileStream(partial, append ? FileMode.Append : FileMode.Create, FileAccess.Write))
            await using (var body = await response.Content.ReadAsStreamAsync(ct))
            {
                await body.CopyToAsync(file, ct);
            }
            File.Move(partial, target, overwrite: true);
        }

        var info = new FileInfo(target);
        string hash;
        await using (var stream = File.OpenRead(target))
            hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
        if ((entry.Size > 0 && info.Length != entry.Size) || !string.Equals(hash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(target);
            throw new InvalidDataException("Die Prüfsumme des Pakets stimmt nicht. Es wurde verworfen.");
        }
        return target;
    }

    private bool EnoughSpace(long bytes)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_workRoot))!).AvailableFreeSpace > bytes; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return true; }
    }

    private static void Extract(string package, CatalogEntry entry, string target)
    {
        Directory.CreateDirectory(target);
        var type = entry.PackageType;
        if (type.Equals("7z-exe", StringComparison.OrdinalIgnoreCase))
        {
            // Nur den Ordner mit der INF entpacken (z. B. Display.Driver), mit dem tar.exe von Windows.
            // Das Startprogramm des Herstellers wird nie ausgeführt; tar lehnt Pfade außerhalb des Zielordners ab.
            var path = entry.InfPath.Replace('\\', '/');
            var member = path.Contains('/') ? $" \"{path.Split('/')[0]}\"" : "";
            var tar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe");
            var (code, text) = DriverBackup.Run(tar, $"-xf \"{package}\" -C \"{target}\"{member}", TimeSpan.FromMinutes(20));
            if (code != 0) throw new InvalidDataException($"Entpacken fehlgeschlagen (tar Code {code}): {text.Trim()}");
            return;
        }
        if (type.Equals("zip", StringComparison.OrdinalIgnoreCase))
        {
            // ExtractToDirectory lehnt Einträge ab, die aus dem Zielordner herausführen.
            ZipFile.ExtractToDirectory(package, target, overwriteFiles: true);
            return;
        }
        var (exit, output) = DriverBackup.Run("expand.exe", $"\"{package}\" -F:* \"{target}\"", TimeSpan.FromMinutes(10));
        if (exit != 0) throw new InvalidDataException($"Entpacken fehlgeschlagen: {output.Trim()}");
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Dispose() => _http.Dispose();
}
