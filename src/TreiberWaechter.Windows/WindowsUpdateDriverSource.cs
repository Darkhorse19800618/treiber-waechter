using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using TreiberWaechter.Core;

namespace TreiberWaechter.Windows;

/// <summary>
/// Treiberquelle Rang 3 (Lastenheft Abschnitt 6): Windows Update bzw. Microsoft Update Catalog.
/// Nutzt die offizielle Windows Update Agent API. Alle Pakete dort sind von Microsoft geprüft (WHQL)
/// und signiert; Download, Hashprüfung und Signaturprüfung übernimmt Windows selbst (F05, F06).
/// </summary>
public sealed class WindowsUpdateDriverSource(Action<string>? log = null) : IDriverSource
{
    public const string SourceId = "wu";
    internal const string ClientId = "Treiber-Waechter";

    // Ergebniscodes der Windows Update Agent API (OperationResultCode).
    private const int OrcSucceeded = 2;
    private const int OrcSucceededWithErrors = 3;
    // ServerSelection.ssWindowsUpdate: immer direkt bei Microsoft suchen, nicht bei einem Firmen-WSUS.
    private const int SsWindowsUpdate = 2;

    private readonly ConcurrentDictionary<string, object> _lastSearch = new();

    public string Id => SourceId;
    public string DisplayName => "Windows Update";
    public int Rank => 3;

    public Task<IReadOnlyList<DriverOffer>> SearchAsync(IReadOnlyList<DeviceInfo> devices, CancellationToken ct) =>
        Task.Run<IReadOnlyList<DriverOffer>>(() =>
        {
            try
            {
                return Search(devices);
            }
            catch (COMException ex)
            {
                throw new InvalidOperationException(Describe(ex), ex);
            }
        }, ct);

    private List<DriverOffer> Search(IReadOnlyList<DeviceInfo> devices)
    {
        dynamic session = CreateSession();
        dynamic searcher = session.CreateUpdateSearcher();
        searcher.ServerSelection = SsWindowsUpdate;
        searcher.Online = true;
        dynamic result = searcher.Search("IsInstalled=0 and Type='Driver' and IsHidden=0");

        _lastSearch.Clear();
        var offers = new List<DriverOffer>();
        dynamic updates = result.Updates;
        int count = updates.Count;
        for (var i = 0; i < count; i++)
        {
            // Indexzugriff statt foreach: zuverlässiger bei COM-Sammlungen über dynamic.
            dynamic update = updates[i];
            string hardwareId = update.DriverHardwareID ?? "";
            if (hardwareId.Length == 0 || !devices.Any(d => d.Matches(hardwareId))) continue;

            string id = update.Identity.UpdateID;
            string title = update.Title ?? "";
            offers.Add(new DriverOffer
            {
                SourceId = SourceId,
                OfferId = id,
                Title = title,
                HardwareId = hardwareId,
                Provider = update.DriverProvider,
                Model = update.DriverModel,
                DriverClass = update.DriverClass,
                DriverDate = ToDate(update.DriverVerDate),
                DriverVersion = DriverVersion.FromTitle(title),
                PublishedAt = ToDate(update.LastDeploymentChangeTime),
                IsBeta = false,
            });
            _lastSearch[id] = update;
        }
        log?.Invoke($"Windows Update: {count} Treiber-Angebote insgesamt, davon {offers.Count} passend zu Geräten dieses PCs.");
        return offers;
    }

    public Task<InstallOutcome> InstallAsync(DriverOffer offer, CancellationToken ct) =>
        Task.Run(() =>
        {
            try
            {
                return Install(offer);
            }
            catch (COMException ex)
            {
                return new InstallOutcome(InstallResult.Fehlgeschlagen, Describe(ex));
            }
        }, ct);

    private InstallOutcome Install(DriverOffer offer)
    {
        dynamic session = CreateSession();
        dynamic? update = _lastSearch.TryGetValue(offer.OfferId, out var cached) ? cached : FindById(session, offer.OfferId);
        if (update is null)
            return new InstallOutcome(InstallResult.Fehlgeschlagen, "Windows Update bietet diesen Treiber nicht mehr an.");

        if (!(bool)update.EulaAccepted) update.AcceptEula();

        dynamic collection = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.UpdateColl", throwOnError: true)!)!;
        collection.Add(update);

        dynamic downloader = session.CreateUpdateDownloader();
        downloader.Updates = collection;
        dynamic download = downloader.Download();
        int downloadCode = download.ResultCode;
        if (downloadCode != OrcSucceeded && downloadCode != OrcSucceededWithErrors)
            return new InstallOutcome(InstallResult.Fehlgeschlagen, $"Download fehlgeschlagen (Code {downloadCode}, {Hex(download.HResult)}).");

        dynamic installer = session.CreateUpdateInstaller();
        try { installer.ForceQuiet = true; } catch (COMException) { /* nur ab IUpdateInstaller2 */ }
        installer.Updates = collection;
        dynamic install = installer.Install();
        int code = install.ResultCode;
        bool reboot = install.RebootRequired;

        _lastSearch.TryRemove(offer.OfferId, out _);
        if (code != OrcSucceeded && code != OrcSucceededWithErrors)
            return new InstallOutcome(InstallResult.Fehlgeschlagen, $"Installation fehlgeschlagen (Code {code}, {Hex(install.HResult)}).");
        return reboot
            ? new InstallOutcome(InstallResult.NeustartNoetig, "Neustart nötig.")
            : new InstallOutcome(InstallResult.Installiert, "Installiert.");
    }

    private static dynamic? FindById(dynamic session, string updateId)
    {
        if (!Guid.TryParse(updateId, out var guid)) return null;
        dynamic searcher = session.CreateUpdateSearcher();
        searcher.ServerSelection = SsWindowsUpdate;
        searcher.Online = true;
        dynamic result = searcher.Search($"UpdateID='{guid:D}'");
        dynamic updates = result.Updates;
        return (int)updates.Count > 0 ? updates[0] : null;
    }

    private static dynamic CreateSession()
    {
        var type = Type.GetTypeFromProgID("Microsoft.Update.Session", throwOnError: true)!;
        dynamic session = Activator.CreateInstance(type)!;
        session.ClientApplicationID = ClientId;
        return session;
    }

    private static DateTime? ToDate(object? value) => value is DateTime d && d.Year > 1990 ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;

    private static string Hex(object? hresult) => hresult is int h ? $"0x{h:X8}" : "?";

    private static string Describe(COMException ex) => (uint)ex.HResult switch
    {
        0x80070422 => "Der Windows-Update-Dienst ist deaktiviert.",
        0x8024402C or 0x80072EE7 or 0x80072EFD => "Windows Update ist nicht erreichbar (keine Verbindung).",
        0x8024001E => "Der Vorgang wurde abgebrochen, weil Windows herunterfährt.",
        0x80240016 => "Windows Update installiert gerade etwas anderes. Es wird später erneut versucht.",
        _ => $"Windows-Update-Fehler 0x{ex.HResult:X8}: {ex.Message}",
    };
}
