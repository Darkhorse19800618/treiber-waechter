using System.Net.Http.Headers;
using System.Security.Cryptography;
using TreiberWaechter.Core;

namespace TreiberWaechter.Windows;

/// <summary>
/// Treiberquelle für HP-PCs: liest die offizielle HP-Referenzdatei des Modells (von HP signiert, dieselbe Quelle wie
/// HP Image Assistant). Ein SoftPaq wird per SHA-256 und HP-Signatur geprüft, nur entpackt (/s /e /f) und die INF per
/// pnputil installiert. HP-Programme werden nicht installiert.
/// </summary>
public sealed class HpModelSource : IDriverSource, IDisposable
{
    public const string SourceId = "hp";
    private static readonly string[] HpSigners = ["HP Inc.", "HP Inc", "Hewlett-Packard Company", "HP Development Company L.P."];

    private readonly string _workRoot;
    private readonly Action<string>? _log;
    private readonly Func<SystemModel> _model;
    private readonly HttpClient _http;
    private readonly Dictionary<string, HpPackage> _packages = new(StringComparer.OrdinalIgnoreCase);

    public HpModelSource(string workRoot, Action<string>? log = null, Func<SystemModel>? model = null)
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
    public string DisplayName => "HP (Katalog dieses Modells)";
    public int Rank => 1;

    public async Task<IReadOnlyList<DriverOffer>> SearchAsync(IReadOnlyList<DeviceInfo> devices, CancellationToken ct)
    {
        _packages.Clear();
        var model = _model();
        if (!HpCatalog.IsHp(model.Manufacturer)) return [];
        var systemId = HpCatalog.SystemId(model.BaseBoard);
        if (systemId is null)
        {
            _log?.Invoke($"HP: Die Systemkennung (Mainboard „{model.BaseBoard}“) ist unbekannt, der HP-Katalog wird übersprungen.");
            return [];
        }

        Directory.CreateDirectory(_workRoot);
        var cab = Path.Combine(_workRoot, "referenz.cab");
        string? used = null;
        foreach (var url in HpCatalog.ReferenceUrls(systemId, Environment.OSVersion.Version.Build, DisplayVersion()))
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) continue;
            await using (var file = new FileStream(cab, FileMode.Create, FileAccess.Write))
                await response.Content.CopyToAsync(file, ct);
            used = url;
            break;
        }
        if (used is null)
        {
            _log?.Invoke($"HP: Für das Modell {systemId} gibt es keine Referenzdatei für diese Windows-Version.");
            return [];
        }
        if (OemInstall.CheckSigner(cab, HpSigners) is { } bad)
        {
            _log?.Invoke($"HP: Referenzdatei verworfen. {bad}");
            return [];
        }

        var extractDir = Path.Combine(_workRoot, "Katalog");
        OemInstall.TryDelete(extractDir);
        Directory.CreateDirectory(extractDir);
        List<HpPackage> packages;
        try
        {
            var (code, text) = DriverBackup.Run(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "expand.exe"),
                $"\"{cab}\" -F:* \"{extractDir}\"", TimeSpan.FromMinutes(5));
            var xml = Directory.EnumerateFiles(extractDir).FirstOrDefault();
            if (code != 0 || xml is null) throw new InvalidDataException($"HP-Referenzdatei ließ sich nicht entpacken: {text.Trim()}");
            packages = HpCatalog.Parse(await File.ReadAllTextAsync(xml, ct));
        }
        finally
        {
            OemInstall.TryDelete(extractDir);
            try { File.Delete(cab); } catch (IOException) { }
        }
        _log?.Invoke($"HP: Referenz {used} gelesen, {packages.Count} Treiber.");

        var offers = new List<DriverOffer>();
        foreach (var package in packages)
        {
            var ids = new HashSet<string>(package.HardwareIds, StringComparer.OrdinalIgnoreCase);
            var matching = devices.Select(d => (Device: d, Id: CatalogRules.MatchIds(d).FirstOrDefault(ids.Contains)))
                .Where(x => x.Id is not null && !CatalogRules.IsMeantForOtherSubsystems(x.Id, ids)).ToList();
            if (matching.Count == 0) continue;
            _packages[package.Id] = package;
            foreach (var m in matching)
                _log?.Invoke($"  {m.Device.Name}: installiert {m.Device.Driver?.Version ?? "kein Treiber"}, HP {package.DriverVersion} ({package.Title})");
            foreach (var id in matching.Select(m => m.Id!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                offers.Add(new DriverOffer
                {
                    SourceId = SourceId,
                    OfferId = package.Id,
                    Title = package.Title,
                    HardwareId = id,
                    Provider = "HP",
                    DriverVersion = package.DriverVersion,
                    DriverDate = package.DriverDate,
                    PublishedAt = package.ReleaseDate,
                });
            }
        }
        return offers;
    }

    private static string? DisplayVersion()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            return key?.GetValue("DisplayVersion") as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    public async Task<InstallOutcome> InstallAsync(DriverOffer offer, CancellationToken ct)
    {
        if (!_packages.TryGetValue(offer.OfferId, out var package))
            return new(InstallResult.Fehlgeschlagen, "Das Paket steht nicht mehr in der HP-Referenz.");
        if (!HpCatalog.IsAllowedUrl(package.Url))
            return new(InstallResult.Fehlgeschlagen, "Die Download-Adresse gehört nicht zu HP.");
        if (!OemInstall.EnoughSpace(_workRoot, Math.Max(package.Size, 1) * 4))
            return new(InstallResult.Fehlgeschlagen, "Zu wenig freier Speicher auf dem Systemlaufwerk.");

        var extractDir = Path.Combine(_workRoot, "Entpackt", package.Id);
        var exe = Path.Combine(_workRoot, "Downloads", Path.GetFileName(new Uri(package.Url).AbsolutePath));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
            using (var response = await _http.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if ((int)response.StatusCode is >= 300 and < 400)
                    throw new HttpRequestException("Der HP-Server leitet um; das Paket wird nicht geladen.");
                response.EnsureSuccessStatusCode();
                await using var file = new FileStream(exe, FileMode.Create, FileAccess.Write);
                await response.Content.CopyToAsync(file, ct);
            }
            string sha;
            await using (var stream = File.OpenRead(exe))
                sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
            if (!sha.Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
                return new(InstallResult.Fehlgeschlagen, "Die Prüfsumme des HP-Pakets stimmt nicht. Es wurde verworfen.");
            if (OemInstall.CheckSigner(exe, HpSigners) is { } bad) return new(InstallResult.Fehlgeschlagen, bad);

            OemInstall.TryDelete(extractDir);
            Directory.CreateDirectory(extractDir);
            // HP SoftPaq: /s /e /f entpackt nur. Der Rückgabewert ist dabei nicht immer 0, entscheidend sind die entpackten INF-Dateien.
            var (code, text) = DriverBackup.Run(exe, $"/s /e /f \"{extractDir}\"", TimeSpan.FromMinutes(15));
            _log?.Invoke($"HP-Paket entpackt (Code {code}).");
            if (!Directory.EnumerateFiles(extractDir, "*.inf", SearchOption.AllDirectories).Any())
                return new(InstallResult.Fehlgeschlagen, $"Entpacken des HP-Pakets fehlgeschlagen (Code {code}). {text.Trim()}");
            OemInstall.ExpandInnerPackages(extractDir, _log);
            return OemInstall.InstallInfs(extractDir, offer.HardwareId, "HP", _log);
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
