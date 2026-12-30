using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using TreiberWaechter.Core;

namespace TreiberWaechter.Windows;

/// <summary>
/// Treiberquelle für ASUS-Notebooks: liest die offizielle Treiberliste des Modells. Das Paket wird per SHA-256 und
/// ASUS-Signatur geprüft, das enthaltene Archiv herausgeschnitten und mit Windows entpackt; installiert wird nur die INF
/// per pnputil. Das ASUS-Startprogramm wird nie ausgeführt.
/// </summary>
public sealed class AsusModelSource : IDriverSource, IDisposable
{
    public const string SourceId = "asus";

    private readonly string _workRoot;
    private readonly Action<string>? _log;
    private readonly Func<SystemModel> _model;
    private readonly HttpClient _http;
    private readonly Dictionary<string, AsusPackage> _packages = new(StringComparer.OrdinalIgnoreCase);

    public AsusModelSource(string workRoot, Action<string>? log = null, Func<SystemModel>? model = null)
    {
        _workRoot = workRoot;
        _log = log;
        _model = model ?? SystemModel.Read;
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromMinutes(30),
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TreiberWaechter", "0.7"));
    }

    public string Id => SourceId;
    public string DisplayName => "ASUS (Treiberliste dieses Modells)";
    public int Rank => 1;

    public async Task<IReadOnlyList<DriverOffer>> SearchAsync(IReadOnlyList<DeviceInfo> devices, CancellationToken ct)
    {
        _packages.Clear();
        var model = _model();
        if (!AsusCatalog.IsAsus(model.Manufacturer)) return [];

        List<AsusPackage> packages = [];
        foreach (var name in AsusCatalog.ModelNames(model.BaseBoard, model.Model))
        {
            using var response = await _http.GetAsync(AsusCatalog.CatalogUrl(name, Environment.OSVersion.Version.Build), ct);
            response.EnsureSuccessStatusCode();
            try { packages = AsusCatalog.Parse(await response.Content.ReadAsStringAsync(ct)); }
            catch (JsonException ex) { throw new InvalidDataException($"Die ASUS-Treiberliste ist nicht lesbar: {ex.Message}"); }
            _log?.Invoke($"ASUS: Modell {name}, {packages.Count} Treiber mit Gerätekennung.");
            if (packages.Count > 0) break;
        }

        var offers = new List<DriverOffer>();
        foreach (var package in packages)
        {
            var ids = new HashSet<string>(package.HardwareIds, StringComparer.OrdinalIgnoreCase);
            var matching = devices.Select(d => (Device: d, Id: CatalogRules.MatchIds(d).FirstOrDefault(ids.Contains)))
                .Where(x => x.Id is not null && !CatalogRules.IsMeantForOtherSubsystems(x.Id, ids)).ToList();
            if (matching.Count == 0) continue;
            _packages[package.Id] = package;
            foreach (var m in matching)
                _log?.Invoke($"  {m.Device.Name}: installiert {m.Device.Driver?.Version ?? "kein Treiber"}, {package.Title} {package.DriverVersion}");
            foreach (var id in matching.Select(m => m.Id!).Distinct(StringComparer.OrdinalIgnoreCase))
                offers.Add(new DriverOffer
                {
                    SourceId = SourceId,
                    OfferId = package.Id,
                    Title = package.Title,
                    HardwareId = id,
                    Provider = "ASUS",
                    DriverVersion = package.DriverVersion,
                    DriverDate = package.DriverDate,
                    PublishedAt = package.ReleaseDate,
                });
        }
        return offers;
    }

    public async Task<InstallOutcome> InstallAsync(DriverOffer offer, CancellationToken ct)
    {
        if (!_packages.TryGetValue(offer.OfferId, out var package))
            return new(InstallResult.Fehlgeschlagen, "Das Paket steht nicht mehr in der ASUS-Treiberliste.");

        var extractDir = Path.Combine(_workRoot, "Entpackt", package.Id);
        try
        {
            if (await FetchAsync(package, extractDir, ct) is { } problem) return new(InstallResult.Fehlgeschlagen, problem);
            return OemInstall.InstallInfs(extractDir, offer.HardwareId, "ASUS", _log);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new(InstallResult.Fehlgeschlagen, ex.Message);
        }
        finally
        {
            OemInstall.TryDelete(extractDir);
        }
    }

    /// <summary>Lädt, prüft und entpackt ein Paket. Liefert den Grund, falls es nicht verwendet werden darf.</summary>
    public async Task<string?> FetchAsync(AsusPackage package, string extractDir, CancellationToken ct)
    {
        if (!AsusCatalog.IsAllowedUrl(package.Url)) return "Die Download-Adresse gehört nicht zu ASUS.";
        var exe = Path.Combine(_workRoot, "Downloads", package.Sha256 + ".exe");
        var archive = Path.ChangeExtension(exe, ".7z");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
            using (var response = await _http.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if ((int)response.StatusCode is >= 300 and < 400) return "Der ASUS-Server leitet um; das Paket wird nicht geladen.";
                response.EnsureSuccessStatusCode();
                if (!OemInstall.EnoughSpace(_workRoot, (response.Content.Headers.ContentLength ?? 1) * 6)) return "Zu wenig freier Speicher auf dem Systemlaufwerk.";
                await using var file = new FileStream(exe, FileMode.Create, FileAccess.Write);
                await response.Content.CopyToAsync(file, ct);
            }
            string sha;
            await using (var stream = File.OpenRead(exe))
                sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
            if (!sha.Equals(package.Sha256, StringComparison.OrdinalIgnoreCase)) return "Die Prüfsumme des ASUS-Pakets stimmt nicht. Es wurde verworfen.";
            if (OemInstall.CheckSigner(exe, "ASUSTeK COMPUTER INC.") is { } bad) return bad;

            await using (var stream = File.OpenRead(exe))
            {
                var at = AsusCatalog.FindArchive(stream);
                if (at < 0) return "Das ASUS-Paket enthält kein Archiv, das sich ohne Ausführen entpacken lässt.";
                stream.Position = at;
                await using var cut = new FileStream(archive, FileMode.Create, FileAccess.Write);
                await stream.CopyToAsync(cut, ct);
            }
            OemInstall.TryDelete(extractDir);
            Directory.CreateDirectory(extractDir);
            var (code, text) = DriverBackup.Run("tar.exe", $"-xf \"{archive}\" -C \"{extractDir}\"", TimeSpan.FromMinutes(15));
            // Hinter dem Archiv steht noch die Signatur; entscheidend ist, dass tar ohne Fehler durchläuft.
            return code == 0 ? null : $"Entpacken des ASUS-Pakets fehlgeschlagen (Code {code}). {text.Trim()}";
        }
        finally
        {
            foreach (var f in new[] { exe, archive })
                try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public void Dispose() => _http.Dispose();
}
