using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Hosting.WindowsServices;
using TreiberWaechter.Core;
using TreiberWaechter.Windows;

namespace TreiberWaechter.Dienst;

/// <summary>
/// Hält den Treiber-Wächter selbst aktuell (F20): Beschreibung laden, Signatur prüfen, Paket laden, Prüfsumme prüfen,
/// entpacken und das Austauschen der Dateien an <see cref="ProgramSwap"/> übergeben.
/// </summary>
public sealed class SelfUpdater(UpdateEngine engine, ILogger<SelfUpdater> logger) : IDisposable
{
    private readonly JsonFileStore<SelfUpdateState> _store = new(AppPaths.ProgramUpdate, () => new SelfUpdateState());
    private readonly HttpClient _http = CreateHttp();
    private volatile string? _message;

    public static string CurrentVersion { get; } = typeof(SelfUpdater).Assembly.GetName().Version?.ToString(3) ?? "";

    private static string InstallDir => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    public string? LastMessage => _message ?? _store.Load().LastMessage;

    /// <summary>
    /// Gleich beim Klick, nicht erst wenn die Suche beginnt: Sonst zeigt das Fenster bis zum Ergebnis noch die alte Meldung
    /// („aktuell“), und der Klick sieht wirkungslos aus.
    /// </summary>
    public void AnnounceSearch() => _message = "Suche läuft. Gibt es eine neue Version, startet der Treiber-Wächter gleich neu.";

    public bool IsDue() =>
        engine.Settings.AutoUpdateProgram && DateTime.UtcNow >= (_store.Load().NextCheckUtc ?? DateTime.MinValue) && engine.CanInstallNow();

    /// <summary>Beim Dienststart: Hat der letzte Wechsel geklappt?</summary>
    public void Reconcile()
    {
        var failure = File.Exists(AppPaths.ProgramUpdateFailure) ? File.ReadAllText(AppPaths.ProgramUpdateFailure).Trim() : null;
        var (state, entry) = SelfUpdateRules.Reconcile(_store.Load(), CurrentVersion, failure);
        if (entry is not null)
        {
            // Nach einem Fehlschlag nicht gleich wieder den Dienst anhalten.
            if (entry.Kind == HistoryKind.Fehlgeschlagen) state = state with { NextCheckUtc = DateTime.UtcNow + SelfUpdateRules.CheckInterval };
            _store.Save(state);
            engine.History.Add(entry);
            logger.LogInformation("{Message}", entry.Message);
        }
        if (failure is not null) File.Delete(AppPaths.ProgramUpdateFailure);
    }

    public async Task RunAsync(bool manual, CancellationToken ct)
    {
        if (!IsInstalled())
        {
            _message = "Selbstaktualisierung geht nur mit dem eingerichteten Programm.";
            _store.Update(s => s with { NextCheckUtc = DateTime.UtcNow + SelfUpdateRules.CheckInterval });
            return;
        }
        try
        {
            var release = ProgramReleaseSignature.Verify(await _http.GetStringAsync(ProgramUpdateConfig.ManifestUrl, ct),
                TrustedKeys.PublicKeyPem, ProgramUpdateConfig.DownloadPrefix);
            var why = SelfUpdateRules.WhyNot(release, CurrentVersion, _store.Load(), Environment.OSVersion.Version.Build, manual);
            if (why is null) await engine.RunExclusiveAsync(report => InstallAsync(release, manual, report, ct), ct);
            else
            {
                _message = why;
                CleanUp();
            }
            _store.Update(s => s with { NextCheckUtc = DateTime.UtcNow + SelfUpdateRules.CheckInterval });
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or CatalogException or UnauthorizedAccessException
                                       or System.ComponentModel.Win32Exception || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _message = $"Suche nach einer neuen Version fehlgeschlagen: {ex.Message}";
            _store.Update(s => s with { NextCheckUtc = DateTime.UtcNow + SelfUpdateRules.RetryInterval });
            logger.LogWarning(ex, "Selbstaktualisierung fehlgeschlagen.");
        }
    }

    private async Task InstallAsync(ProgramRelease release, bool manual, Action<string, int> report, CancellationToken ct)
    {
        // Neben dem Programmordner unter "Programme": dort dürfen nur Administratoren schreiben, niemand kann die
        // geprüften Dateien noch austauschen. Außerdem ist das Umbenennen auf demselben Laufwerk ein einziger Schritt.
        var root = InstallDir + ProgramSwap.UpdateSuffix;
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(root);

        var zip = Path.Combine(root, "paket.zip");
        await DownloadAsync(release, zip, percent => report($"Treiber-Wächter {release.Version} wird geladen …", percent * 8 / 10), ct);
        report($"Treiber-Wächter {release.Version} wird vorbereitet …", 85);
        ZipFile.ExtractToDirectory(zip, Path.Combine(root, "entpackt"));
        File.Delete(zip);

        var package = Path.Combine(root, "entpackt", $"TreiberWaechter-{release.Version}");
        var program = Path.Combine(package, "Programm");
        var service = Path.Combine(program, ProgramSwap.ServiceExe);
        if (!File.Exists(service) || !File.Exists(Path.Combine(program, ProgramSwap.AppExe)))
            throw new InvalidDataException("Im Paket fehlen Programmdateien.");
        var info = FileVersionInfo.GetVersionInfo(service);
        if ($"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}" != release.Version)
            throw new InvalidDataException("Die Version im Paket stimmt nicht mit der Beschreibung überein.");
        Directory.CreateDirectory(Path.Combine(program, "setup"));
        File.Copy(Path.Combine(package, "setup", "uninstall.ps1"), Path.Combine(program, "setup", "uninstall.ps1"), overwrite: true);

        // Das Hilfsprogramm läuft aus einer eigenen Kopie, weil ein Ordner mit laufendem Programm nicht umbenannt werden kann.
        var helper = Path.Combine(root, "helfer");
        CopyDirectory(program, helper);
        Directory.Move(program, Path.Combine(root, ProgramSwap.NewDir));

        ct.ThrowIfCancellationRequested();
        File.Delete(AppPaths.ProgramUpdateFailure);
        _store.Update(s => s with { PendingVersion = release.Version, PendingFrom = CurrentVersion });
        report($"Treiber-Wächter {release.Version} wird eingerichtet, das Programm startet gleich neu …", 95);
        logger.LogInformation("Wechsel von Version {Old} auf {New}.", CurrentVersion, release.Version);

        var start = new ProcessStartInfo(Path.Combine(helper, ProgramSwap.ServiceExe)) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = helper };
        foreach (var a in new[] { ProgramSwap.Argument, InstallDir, release.Version, manual ? "fenster" : "hintergrund" }) start.ArgumentList.Add(a);
        try
        {
            using var process = Process.Start(start) ?? throw new IOException("Das Hilfsprogramm startet nicht.");
            // Das Hilfsprogramm hält diesen Dienst an; dann bricht das Warten über ct ab. Endet es vorher, ging etwas schief.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(10));
            await process.WaitForExitAsync(limit.Token);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* wird gleich als Fehlschlag verbucht */ }
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(AppPaths.ProgramUpdateFailure))
            File.WriteAllText(AppPaths.ProgramUpdateFailure, "Das Hilfsprogramm wurde vorzeitig beendet.");
        Reconcile();
        _message = null;
    }

    /// <summary>Räumt die alte Version und Zwischendateien des letzten Wechsels weg.</summary>
    private void CleanUp()
    {
        try
        {
            var root = InstallDir + ProgramSwap.UpdateSuffix;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation("Alte Programmdateien bleiben vorerst liegen: {Message}", ex.Message);
        }
    }

    private async Task DownloadAsync(ProgramRelease release, string target, Action<int> progress, CancellationToken ct)
    {
        using var response = await _http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        await using (var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
        await using (var body = await response.Content.ReadAsStreamAsync(ct))
        {
            var buffer = new byte[128 * 1024];
            int read;
            while ((read = await body.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > release.Size) break;
                hash.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                progress((int)(total * 100 / release.Size));
            }
        }
        if (total != release.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(target);
            throw new InvalidDataException("Die Prüfsumme des neuen Programms stimmt nicht. Es wurde verworfen.");
        }
    }

    /// <summary>Nur der eingerichtete Dienst unter "Programme" tauscht sich aus.</summary>
    private static bool IsInstalled() =>
        WindowsServiceHelpers.IsWindowsService() &&
        string.Equals(Path.GetDirectoryName(InstallDir), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase);

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TreiberWaechter", CurrentVersion));
        http.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true };
        return http;
    }

    public void Dispose() => _http.Dispose();
}
