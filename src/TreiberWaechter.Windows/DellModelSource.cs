using System.Net.Http.Headers;
using System.Security.Cryptography;
using TreiberWaechter.Core;

namespace TreiberWaechter.Windows;

/// <summary>
/// Treiberquelle für Dell-PCs: liest den offiziellen Dell-Katalog (CatalogPC.cab, von Dell signiert) und nimmt nur Treiber für
/// das Modell dieses PCs. Das Dell-Paket (DUP) wird per Prüfsumme und Dell-Signatur geprüft, nur entpackt (/s /e=) und
/// die INF per pnputil installiert. Dell-Programme werden nicht installiert.
/// </summary>
public sealed class DellModelSource : IDriverSource, IDisposable
{
    public const string SourceId = "dell";
    private static readonly string[] DellSigners = ["Dell Technologies Inc.", "Dell Inc", "Dell Inc."];

    private readonly string _workRoot;
    private readonly Action<string>? _log;
    private readonly Func<SystemModel> _model;
    private readonly HttpClient _http;
    private readonly Dictionary<string, DellPackage> _packages = new(StringComparer.OrdinalIgnoreCase);

    public DellModelSource(string workRoot, Action<string>? log = null, Func<SystemModel>? model = null)
    {
        _workRoot = workRoot;
        _log = log;
        _model = model ?? SystemModel.Read;
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromMinutes(30),
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TreiberWaechter", "0.4"));
    }

    public string Id => SourceId;
    public string DisplayName => "Dell (Katalog dieses Modells)";
    public int Rank => 1;

    private string CabPath => Path.Combine(_workRoot, "CatalogPC.cab");

    public async Task<IReadOnlyList<DriverOffer>> SearchAsync(IReadOnlyList<DeviceInfo> devices, CancellationToken ct)
    {
        _packages.Clear();
        var model = _model();
        if (!DellCatalog.IsDell(model.Manufacturer)) return [];
        var sku = model.Sku?.Trim();
        if (string.IsNullOrEmpty(sku))
        {
            _log?.Invoke("Dell: Die Modellnummer (SKU) dieses PCs ist unbekannt, der Dell-Katalog wird übersprungen.");
            return [];
        }

        await RefreshCatalogAsync(ct);
        if (OemInstall.CheckSigner(CabPath, DellSigners) is { } bad)
        {
            File.Delete(CabPath);
            _log?.Invoke($"Dell: Katalog verworfen. {bad}");
            return [];
        }
        var extractDir = Path.Combine(_workRoot, "Katalog");
        OemInstall.TryDelete(extractDir);
        Directory.CreateDirectory(extractDir);
        List<DellPackage> packages;
        try
        {
            var (code, text) = DriverBackup.Run(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "expand.exe"),
                $"\"{CabPath}\" -F:* \"{extractDir}\"", TimeSpan.FromMinutes(5));
            var xml = Directory.EnumerateFiles(extractDir).FirstOrDefault();
            if (code != 0 || xml is null) throw new InvalidDataException($"Dell-Katalog ließ sich nicht entpacken: {text.Trim()}");
            using var reader = new StreamReader(xml, detectEncodingFromByteOrderMarks: true);
            packages = DellCatalog.Parse(reader, sku, Environment.OSVersion.Version.Build);
        }
        finally
        {
            OemInstall.TryDelete(extractDir);
        }
        _log?.Invoke($"Dell: Katalog gelesen, {packages.Count} Treiber für Modell {sku}.");

        var offers = new List<DriverOffer>();
        foreach (var package in packages)
        {
            var ids = new HashSet<string>(package.HardwareIds, StringComparer.OrdinalIgnoreCase);
            var matching = devices.Select(d => (Device: d, Id: CatalogRules.MatchIds(d).FirstOrDefault(ids.Contains)))
                .Where(x => x.Id is not null && !CatalogRules.IsMeantForOtherSubsystems(x.Id, ids)).ToList();
            if (matching.Count == 0) continue;
            _packages[package.Id] = package;
            foreach (var m in matching)
                _log?.Invoke($"  {m.Device.Name}: installiert {m.Device.Driver?.Version ?? "kein Treiber"}, Dell {package.DriverVersion} ({package.Title})");
            foreach (var id in matching.Select(m => m.Id!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                offers.Add(new DriverOffer
                {
                    SourceId = SourceId,
                    OfferId = package.Id,
                    Title = package.Title,
                    HardwareId = id,
                    Provider = "Dell",
                    DriverVersion = package.DriverVersion,
                    DriverDate = package.ReleaseDate,
                    PublishedAt = package.ReleaseDate,
                });
            }
        }
        return offers;
    }

    /// <summary>Lädt den Katalog höchstens einmal am Tag neu (etwa 3 MB).</summary>
    private async Task RefreshCatalogAsync(CancellationToken ct)
    {
        if (File.Exists(CabPath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(CabPath) < TimeSpan.FromHours(20)) return;
        Directory.CreateDirectory(_workRoot);
        using var response = await _http.GetAsync(DellCatalog.CatalogUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var temp = CabPath + ".teil";
        await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write))
            await response.Content.CopyToAsync(file, ct);
        File.Move(temp, CabPath, overwrite: true);
    }

    public async Task<InstallOutcome> InstallAsync(DriverOffer offer, CancellationToken ct)
    {
        if (!_packages.TryGetValue(offer.OfferId, out var package))
            return new(InstallResult.Fehlgeschlagen, "Das Paket steht nicht mehr im Dell-Katalog.");
        if (!DellCatalog.IsAllowedUrl(package.Url))
            return new(InstallResult.Fehlgeschlagen, "Die Download-Adresse gehört nicht zu Dell.");
        if (!OemInstall.EnoughSpace(_workRoot, Math.Max(package.Size, 1) * 4))
            return new(InstallResult.Fehlgeschlagen, "Zu wenig freier Speicher auf dem Systemlaufwerk.");

        var extractDir = Path.Combine(_workRoot, "Entpackt", package.Id);
        var exe = Path.Combine(_workRoot, "Downloads", package.Id + ".exe");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
            using (var response = await _http.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if ((int)response.StatusCode is >= 300 and < 400)
                    throw new HttpRequestException("Der Dell-Server leitet um; das Paket wird nicht geladen.");
                response.EnsureSuccessStatusCode();
                await using var file = new FileStream(exe, FileMode.Create, FileAccess.Write);
                await response.Content.CopyToAsync(file, ct);
            }
            string md5;
            await using (var stream = File.OpenRead(exe))
                md5 = Convert.ToHexStringLower(await MD5.HashDataAsync(stream, ct));
            if (!md5.Equals(package.Md5, StringComparison.OrdinalIgnoreCase))
                return new(InstallResult.Fehlgeschlagen, "Die Prüfsumme des Dell-Pakets stimmt nicht. Es wurde verworfen.");
            // MD5 allein ist schwach; entscheidend ist die gültige Dell-Signatur.
            if (OemInstall.CheckSigner(exe, DellSigners) is { } bad) return new(InstallResult.Fehlgeschlagen, bad);

            OemInstall.TryDelete(extractDir);
            Directory.CreateDirectory(extractDir);
            // Dell Update Package: /s /e= entpackt nur, ohne etwas zu installieren.
            var (code, text) = DriverBackup.Run(exe, $"/s /e=\"{extractDir}\"", TimeSpan.FromMinutes(15));
            if (code != 0) return new(InstallResult.Fehlgeschlagen, $"Entpacken des Dell-Pakets fehlgeschlagen (Code {code}). {text.Trim()}");
            OemInstall.ExpandInnerPackages(extractDir, _log);
            return OemInstall.InstallInfs(extractDir, offer.HardwareId, "Dell", _log);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new(InstallResult.Fehlgeschlagen, ex.Message);
        }
        finally
        {
            OemInstall.TryDelete(extractDir);
            try { File.Delete(exe); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public void Dispose() => _http.Dispose();
}
