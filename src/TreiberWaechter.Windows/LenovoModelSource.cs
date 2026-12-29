using System.Net.Http.Headers;
using System.Security.Cryptography;
using TreiberWaechter.Core;

namespace TreiberWaechter.Windows;

/// <summary>
/// Treiberquelle für Lenovo-PCs: liest den offiziellen Treiberkatalog genau dieses Modells
/// (download.lenovo.com/catalog/&lt;Maschinentyp&gt;_Win10.xml bzw. _Win11.xml), dieselbe Quelle wie Lenovo System Update.
/// Installiert wird nur das Treiberpaket (INF) per pnputil. Das Lenovo-Paket wird vorher per SHA-256 und
/// Lenovo-Signatur geprüft und nur entpackt, nie als Setup ausgeführt.
/// </summary>
public sealed class LenovoModelSource : IDriverSource, IDisposable
{
    public const string SourceId = "lenovo";
    private const int ErrorSuccessRebootRequired = 3010;
    private const int ErrorNoMoreItems = 259;

    private readonly string _workRoot;
    private readonly Action<string>? _log;
    private readonly Func<SystemModel> _model;
    private readonly HttpClient _http;
    private readonly Dictionary<string, LenovoPackage> _packages = new(StringComparer.OrdinalIgnoreCase);

    public LenovoModelSource(string workRoot, Action<string>? log = null, Func<SystemModel>? model = null)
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
    public string DisplayName => "Lenovo (Katalog dieses Modells)";
    public int Rank => 1;

    public async Task<IReadOnlyList<DriverOffer>> SearchAsync(IReadOnlyList<DeviceInfo> devices, CancellationToken ct)
    {
        _packages.Clear();
        var model = _model();
        var type = LenovoCatalog.MachineType(model.Manufacturer, model.Model);
        if (type is null) return [];

        var build = Environment.OSVersion.Version.Build;
        List<LenovoCatalogItem>? items = null;
        string? used = null;
        foreach (var url in LenovoCatalog.CatalogUrls(type, build))
        {
            using var response = await _http.GetAsync(url, ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound || (int)response.StatusCode is >= 300 and < 400) continue;
            response.EnsureSuccessStatusCode();
            items = LenovoCatalog.ParseCatalog(await response.Content.ReadAsStringAsync(ct));
            used = url;
            break;
        }
        if (items is null)
        {
            _log?.Invoke($"Lenovo: Für den Maschinentyp {type} gibt es keinen Treiberkatalog.");
            return [];
        }
        _log?.Invoke($"Lenovo: Katalog {used} mit {items.Count} Paketen.");

        var offers = new List<DriverOffer>();
        using var gate = new SemaphoreSlim(6);
        var tasks = items.Select(async item =>
        {
            await gate.WaitAsync(ct);
            try { return await LoadDescriptorAsync(item, ct); }
            finally { gate.Release(); }
        }).ToList();
        foreach (var package in await Task.WhenAll(tasks))
        {
            if (package is null) continue;
            var ids = new HashSet<string>(package.HardwareIds, StringComparer.OrdinalIgnoreCase);
            var matching = devices.Select(d => (Device: d, Id: CatalogRules.MatchIds(d).FirstOrDefault(ids.Contains)))
                .Where(x => x.Id is not null && !CatalogRules.IsMeantForOtherSubsystems(x.Id, ids)).ToList();
            if (matching.Count == 0) continue;
            _packages[package.Id] = package;
            foreach (var m in matching)
            {
                var newer = DriverVersion.IsNewer(new DriverOffer { SourceId = SourceId, OfferId = package.Id, Title = package.Title, HardwareId = m.Id!, DriverVersion = package.DriverVersion, DriverDate = package.DriverDate }, m.Device.Driver);
                _log?.Invoke($"  {m.Device.Name}: installiert {m.Device.Driver?.Version ?? "kein Treiber"}, Lenovo {package.DriverVersion} ({package.Title}){(newer ? " -> neuer" : " -> nicht neuer, bleibt")}");
            }
            foreach (var id in matching.Select(m => m.Id!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                offers.Add(new DriverOffer
                {
                    SourceId = SourceId,
                    OfferId = package.Id,
                    Title = package.Title,
                    HardwareId = id,
                    Provider = "Lenovo",
                    DriverDate = package.DriverDate,
                    DriverVersion = package.DriverVersion,
                    PublishedAt = package.ReleaseDate,
                });
            }
        }
        _log?.Invoke($"Lenovo: {_packages.Count} Treiberpakete passen zu Geräten dieses PCs.");
        return offers;
    }

    private async Task<LenovoPackage?> LoadDescriptorAsync(LenovoCatalogItem item, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(item.Location, ct);
            if (!response.IsSuccessStatusCode) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (item.Sha256.Length == 64 && !Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                _log?.Invoke($"Lenovo: Prüfsumme von {item.Location} stimmt nicht, übersprungen.");
                return null;
            }
            var text = System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            return LenovoCatalog.ParseDescriptor(text, item.Location);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Xml.XmlException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _log?.Invoke($"Lenovo: {item.Location} nicht lesbar ({ex.Message}).");
            return null;
        }
    }

    public async Task<InstallOutcome> InstallAsync(DriverOffer offer, CancellationToken ct)
    {
        if (!_packages.TryGetValue(offer.OfferId, out var package))
            return new(InstallResult.Fehlgeschlagen, "Das Paket steht nicht mehr im Lenovo-Katalog.");
        if (package.ExtractArguments is null)
            return new(InstallResult.Fehlgeschlagen, "Dieses Lenovo-Paket lässt sich nicht nur entpacken; es wird nicht ausgeführt.");
        if (!LenovoCatalog.IsAllowedUrl(package.InstallerUrl))
            return new(InstallResult.Fehlgeschlagen, "Die Download-Adresse gehört nicht zu Lenovo.");

        var extractDir = Path.Combine(_workRoot, "Entpackt", package.Id);
        string? exe = null;
        try
        {
            exe = await DownloadAsync(package, ct);
            if (AuthenticodeSigner(exe) is not { } signer)
                return new(InstallResult.Fehlgeschlagen, "Das Lenovo-Paket hat keine gültige Signatur. Es wurde nicht geöffnet.");
            if (!signer.Contains("O=Lenovo", StringComparison.OrdinalIgnoreCase) && !signer.Contains("CN=Lenovo", StringComparison.OrdinalIgnoreCase))
                return new(InstallResult.Fehlgeschlagen, $"Das Paket ist nicht von Lenovo signiert ({signer}). Es wurde nicht geöffnet.");

            TryDelete(extractDir);
            Directory.CreateDirectory(extractDir);
            // Inno-Setup-Paket von Lenovo: /EXTRACT=YES legt nur die Dateien ab, ohne etwas zu installieren.
            var (code, text) = DriverBackup.Run(exe, string.Format(package.ExtractArguments, extractDir), TimeSpan.FromMinutes(15));
            if (code != 0) return new(InstallResult.Fehlgeschlagen, $"Entpacken des Lenovo-Pakets fehlgeschlagen (Code {code}). {text.Trim()}");

            var infs = Directory.EnumerateFiles(extractDir, "*.inf", SearchOption.AllDirectories)
                .Where(f => InfMentions(f, offer.HardwareId)).ToList();
            if (infs.Count == 0) return new(InstallResult.Fehlgeschlagen, "Im Lenovo-Paket steht keine INF-Datei für dieses Gerät.");

            var reboot = false;
            var installed = false;
            var last = 0;
            foreach (var inf in infs)
            {
                var (exit, output) = DriverBackup.Run("pnputil.exe", $"/add-driver \"{inf}\" /install", TimeSpan.FromMinutes(15));
                _log?.Invoke($"pnputil Code {exit} für {Path.GetFileName(inf)}: {output.Trim()}");
                last = exit;
                if (exit == 0) installed = true;
                if (exit == ErrorSuccessRebootRequired) { installed = true; reboot = true; }
            }
            if (reboot) return new(InstallResult.NeustartNoetig, "Neustart nötig.");
            if (installed) return new(InstallResult.Installiert, "Installiert.");
            return last == ErrorNoMoreItems
                ? new(InstallResult.Fehlgeschlagen, "Windows hat den Treiber für kein Gerät übernommen.")
                : new(InstallResult.Fehlgeschlagen, $"pnputil meldet Code {last}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new(InstallResult.Fehlgeschlagen, ex.Message);
        }
        finally
        {
            TryDelete(extractDir);
            if (exe is not null) { try { File.Delete(exe); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
    }

    private async Task<string> DownloadAsync(LenovoPackage package, CancellationToken ct)
    {
        var dir = Path.Combine(_workRoot, "Downloads");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, package.InstallerName);
        using (var response = await _http.GetAsync(package.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new HttpRequestException("Der Lenovo-Server leitet um; das Paket wird nicht geladen.");
            response.EnsureSuccessStatusCode();
            await using var file = new FileStream(target, FileMode.Create, FileAccess.Write);
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            await body.CopyToAsync(file, ct);
        }
        string hash;
        await using (var stream = File.OpenRead(target))
            hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
        if (!hash.Equals(package.InstallerSha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(target);
            throw new InvalidDataException("Die Prüfsumme des Lenovo-Pakets stimmt nicht. Es wurde verworfen.");
        }
        return target;
    }

    /// <summary>Signaturprüfung mit Windows (Get-AuthenticodeSignature). Liefert den Antragsteller des Zertifikats oder null.</summary>
    internal static string? AuthenticodeSigner(string file)
    {
        var ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var script = $"$s = Get-AuthenticodeSignature -LiteralPath '{file.Replace("'", "''")}'; if ($s.Status -eq 'Valid') {{ $s.SignerCertificate.Subject }}";
        var (code, output) = DriverBackup.Run(ps, $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{script.Replace("\"", "\\\"")}\"", TimeSpan.FromMinutes(2));
        var subject = output.Trim();
        return code == 0 && subject.Length > 0 ? subject : null;
    }

    private static bool InfMentions(string inf, string hardwareId)
    {
        try
        {
            var bytes = File.ReadAllBytes(inf);
            var text = bytes.Length > 1 && bytes[0] == 0xFF && bytes[1] == 0xFE
                ? System.Text.Encoding.Unicode.GetString(bytes) : System.Text.Encoding.Latin1.GetString(bytes);
            return text.Contains(hardwareId, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { return false; }
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Dispose() => _http.Dispose();
}
