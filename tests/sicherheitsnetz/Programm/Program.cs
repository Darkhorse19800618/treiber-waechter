using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using TreiberWaechter.Core;
using TreiberWaechter.Windows;

// Spielt Sichern, Installieren und Zurückholen mit dem echten Ablauf auf einem echten Windows durch.
// Aufruf: <Ordner mit v1, v2, v3 (kaputt) und fremd> <Arbeitsordner>. Nur für Wegwerf-Rechner gedacht.
if (args[0] == SrClient.Argument) return SrClient.RunHelper(args[1]);
if (args[0] == "punkt")
{
    // Legt mit dem echten Code einen Wiederherstellungspunkt an. Aufruf: punkt <Ergebnisdatei>
    var watch = Stopwatch.StartNew();
    var log = new List<string>();
    string result;
    try
    {
        var (ok, message) = await new DriverBackup(Path.GetTempPath(), log.Add) { RestorePointHelper = Environment.ProcessPath }.EnsureRestorePointAsync("Treiber-Wächter: Test", CancellationToken.None);
        result = $"{(ok ? "OK" : "FEHLER")} nach {watch.Elapsed.TotalSeconds:0} s: {message}";
    }
    catch (Exception ex) { result = "FEHLER " + ex; }
    File.WriteAllText(args[1], string.Join(" | ", log.Append(result)));
    return 0;
}

var packages = Path.GetFullPath(args[0]);
var work = Path.GetFullPath(args[1]);
Console.OutputEncoding = System.Text.Encoding.UTF8;

var failures = 0;
void Check(string what, bool ok, string detail = "")
{
    Console.WriteLine($"{(ok ? "OK    " : "FEHLER")} {what}{(ok || detail == "" ? "" : " -> " + detail)}");
    if (!ok) failures++;
}

// 1. Gerät mit Treiber 1.0 eines Herstellers
Console.WriteLine("--- Herstellertreiber: 1.0 -> 2.0 -> von Hand zurück");
const string id = @"ROOT\TWTEST";
TestDevice.Create("TWTEST", id);
TestSource.PnpUtil(Path.Combine(packages, "v1", "twtest.inf"));
var inventory = new OnlyDevice(id);
Check("Ausgangslage 1.0", (await inventory.Get())?.Driver?.Version == "1.0.0.0", await inventory.Describe());

var rig = new Rig(inventory, packages, Path.Combine(work, "hersteller"));
await rig.Offer("v2", "2.0.0.0", id);
var now = await inventory.Get();
Check("2.0 installiert", now is { HasProblem: false, Driver.Version: "2.0.0.0" }, await inventory.Describe());
var newInf = now?.Driver?.InfName;
var backup = rig.Engine.State.Backups.LastOrDefault();
Check("Sicherung von 1.0 liegt bereit", backup is { Version: "1.0.0.0" } && File.Exists(backup.InfPath));
if (backup is not null)
{
    var (ok, message) = await rig.Engine.RollbackAsync(backup.BackupId, CancellationToken.None);
    Check("Zurückholen meldet Erfolg", ok, message);
    now = await inventory.Get();
    Check("1.0 läuft wieder", now is { HasProblem: false, Driver.Version: "1.0.0.0" }, await inventory.Describe());
    Check("2.0 ist aus dem Treiberspeicher entfernt", !File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", newInf ?? "?")));
    TestSource.Rescan();
    Check("1.0 bleibt nach neuer Gerätesuche", (await inventory.Get())?.Driver?.Version == "1.0.0.0", await inventory.Describe());
    await rig.Offer("v2", "2.0.0.0", id);
    Check("2.0 wird nicht erneut installiert", (await inventory.Get())?.Driver?.Version == "1.0.0.0", await inventory.Describe());
}

// 2. Kaputter Treiber
Console.WriteLine("--- Kaputter Treiber 3.0: automatisch zurück");
await rig.Offer("v3", "3.0.0.0", id);
now = await inventory.Get();
Check("1.0 läuft nach dem kaputten Treiber", now is { HasProblem: false, Driver.Version: "1.0.0.0" }, await inventory.Describe());
Check("Verlauf nennt das Zurücksetzen", rig.History.Any(h => h.Kind == HistoryKind.Zurueckgesetzt && h.NewVersion == "1.0.0.0" && h.InstanceId == now?.InstanceId && h.OldVersion == "3.0.0.0"));

// 2b. Unsignierte und nachträglich veränderte Pakete (Abnahmekriterium, N01)
foreach (var (folder, version) in new[] { ("unsigniert", "4.0.0.0"), ("veraendert", "5.0.0.0") })
{
    Console.WriteLine($"--- Paket {folder}: muss abgelehnt werden");
    await rig.Offer(folder, version, id);
    Check($"1.0 läuft weiter ({folder})", await inventory.Get() is { HasProblem: false, Driver.Version: "1.0.0.0" }, await inventory.Describe());
    Check($"Verlauf nennt die Ablehnung ({folder})", rig.History.Any(h => h.Kind == HistoryKind.Abgelehnt && h.NewVersion == version));
}

// 2c. Netzwerkdrucker (F01)
Console.WriteLine("--- Netzwerkdrucker");
var printers = (await new WmiDeviceInventory().GetDevicesAsync(CancellationToken.None)).Where(d => d.DisplayOnly).ToList();
foreach (var p in printers) Console.WriteLine($"  {p.Name}: {p.Driver?.Version} vom {p.Driver?.Date:dd.MM.yyyy}, {p.Driver?.Provider}, {p.Driver?.InfName}, signiert {p.Driver?.IsSigned}");
Check("Nur der echte Netzwerkdrucker wird erkannt, mit Treiberversion", printers is [{ Name: "Testdrucker im Netz", Driver.Version: not null }]);

// 3. Alter Treiber ist nicht mehr im Treiberspeicher: nur unsere Sicherung kann helfen
Console.WriteLine("--- Alter Treiber aus dem Treiberspeicher gelöscht");
var second = new Rig(inventory, packages, Path.Combine(work, "geloescht"));
var oldInf = (await inventory.Get())?.Driver?.InfName;
await second.Offer("v2", "2.0.0.0", id);
TestSource.Run($"/delete-driver {oldInf}");
var saved = second.Engine.State.Backups.LastOrDefault();
if (saved is null) Check("Sicherung vorhanden", false);
else
{
    var (ok, message) = await second.Engine.RollbackAsync(saved.BackupId, CancellationToken.None);
    Check("Zurückholen allein aus der Sicherung", ok && (await inventory.Get())?.Driver?.Version == "1.0.0.0", message + " " + await inventory.Describe());
}

// 4. Vorher lief ein mitgelieferter Windows-Treiber
Console.WriteLine("--- Mitgelieferter Windows-Treiber: ersetzen und zurück");
const string inboxId = @"ROOT\TWINBOX";
TestDevice.Create("TWINBOX", inboxId, @"ROOT\UMBUS");
TestSource.Force(@"ROOT\UMBUS", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", "umbus.inf"));
var inbox = new OnlyDevice(inboxId);
var before = await inbox.Get();
Check("Windows-Treiber aktiv", before?.Driver is { IsThirdParty: false, Version: not null }, await inbox.Describe());
var third = new Rig(inbox, packages, Path.Combine(work, "windows"));
await third.Offer("fremd", "99.0.0.0", inboxId);
Check("Herstellertreiber ersetzt ihn", (await inbox.Get())?.Driver?.Version == "99.0.0.0", await inbox.Describe());
if (third.Engine.State.Backups.LastOrDefault() is { } inboxBackup)
{
    var (ok, message) = await third.Engine.RollbackAsync(inboxBackup.BackupId, CancellationToken.None);
    var after = await inbox.Get();
    Check("Windows-Treiber läuft wieder", ok && after is { HasProblem: false } && after.Driver?.InfName == before?.Driver?.InfName, message + " " + await inbox.Describe());
}
else Check("Sicherung vorhanden", false);

foreach (var r in new[] { rig, second, third })
    foreach (var h in r.History) Console.WriteLine($"  Verlauf: {h.Kind} {h.OldVersion} -> {h.NewVersion}: {h.Message}");
Console.WriteLine(failures == 0 ? "Alles in Ordnung." : $"{failures} Prüfungen fehlgeschlagen.");
return failures == 0 ? 0 : 1;

/// <summary>Der echte Ablauf (Engine, Gerätesuche, Sicherung), nur die Treiberquelle ist ein Ordner.</summary>
internal sealed class Rig
{
    private readonly TestSource _source;
    private readonly HistoryStore _history;
    public UpdateEngine Engine { get; }
    public IReadOnlyList<HistoryEntry> History => _history.ReadLatest(100);

    public Rig(IDeviceInventory inventory, string packages, string work)
    {
        Directory.CreateDirectory(work);
        _source = new TestSource(packages);
        _history = new HistoryStore(Path.Combine(work, "verlauf.jsonl"));
        var settings = new JsonFileStore<Settings>(Path.Combine(work, "s.json"), () => new Settings { WaitDays = 0, RequireRestorePoint = false });
        Engine = new UpdateEngine(inventory, [_source], new DriverBackup(Path.Combine(work, "Sicherungen"), Log), new Always(), settings,
            new JsonFileStore<EngineState>(Path.Combine(work, "z.json"), () => new EngineState()), _history, verifyDelay: TimeSpan.FromSeconds(3), log: Log);
    }

    public async Task Offer(string folder, string version, string hardwareId)
    {
        _source.Current = new DriverOffer
        {
            SourceId = "test", OfferId = folder, Title = $"Testtreiber {version}", HardwareId = hardwareId, DriverVersion = version,
            DriverDate = new DateTime(2026, 6, int.Parse(version.Split('.')[0]) % 28 + 1), PublishedAt = new DateTime(2026, 7, 1),
        };
        Console.WriteLine("  " + await Engine.RunCycleAsync(manual: true, CancellationToken.None));
    }

    private static void Log(string m) => Console.WriteLine("  " + m);
}

internal sealed class Always : ISystemConditions
{
    public SystemSnapshot Read() => new();
}

/// <summary>Liest das Testgerät über die echte Geräteerkennung.</summary>
internal sealed class OnlyDevice(string hardwareId) : IDeviceInventory
{
    private readonly WmiDeviceInventory _real = new() { IncludeVirtual = true };

    public async Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct) =>
        // Das Wegwerf-Zertifikat der Testtreiber erkennt WMI nicht als Signatur an; darum geht es hier nicht.
        [.. (await _real.GetDevicesAsync(ct)).Where(d => d.Matches(hardwareId))
            .Select(d => d.Driver is { IsThirdParty: true } t ? d with { Driver = t with { IsSigned = true } } : d)];

    public async Task<DeviceInfo?> Get() => (await GetDevicesAsync(CancellationToken.None)).FirstOrDefault();

    public async Task<string> Describe() => await Get() is { } d
        ? $"{d.InstanceId}: {d.Driver?.Version ?? "kein Treiber"} ({d.Driver?.InfName}), Problemcode {d.ProblemCode}, signiert {d.Driver?.IsSigned}"
        : "Gerät nicht gefunden";
}

internal sealed partial class TestSource(string packages) : IDriverSource
{
    public DriverOffer? Current { get; set; }
    public string Id => "test";
    public string DisplayName => "Test";
    public int Rank => 1;

    public Task<IReadOnlyList<DriverOffer>> SearchAsync(IReadOnlyList<DeviceInfo> devices, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DriverOffer>>(Current is null ? [] : [Current]);

    public Task<InstallOutcome> InstallAsync(DriverOffer offer, CancellationToken ct)
    {
        var code = PnpUtil(Directory.GetFiles(Path.Combine(packages, offer.OfferId), "*.inf").Single());
        return Task.FromResult(code switch
        {
            0 => new InstallOutcome(InstallResult.Installiert, "Installiert."),
            3010 => new InstallOutcome(InstallResult.NeustartNoetig, "Neustart nötig."),
            _ when DriverSignatureErrors.IsSignatureError(code) => InstallOutcome.Reject($"Signatur nicht anerkannt (Code 0x{code:X8})."),
            _ => new InstallOutcome(InstallResult.Fehlgeschlagen, $"pnputil meldet Code {code}."),
        });
    }

    public static int PnpUtil(string inf) => Run($"/add-driver \"{inf}\" /install");
    public static void Rescan() { Run("/scan-devices"); Thread.Sleep(5000); }

    public static int Run(string arguments)
    {
        using var p = Process.Start(new ProcessStartInfo("pnputil.exe", arguments) { RedirectStandardOutput = true })!;
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Console.WriteLine($"  pnputil {arguments}: {p.ExitCode}{(p.ExitCode == 0 ? "" : " " + text.ReplaceLineEndings(" "))}");
        return p.ExitCode;
    }

    public static void Force(string hardwareId, string inf)
    {
        if (!UpdateDriverForPlugAndPlayDevicesW(0, hardwareId, inf, 1, out _)) Console.WriteLine($"  {inf}: {new Win32Exception().Message}");
    }

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(nint parent, string hardwareId, string inf, int flags, out bool reboot);
}

/// <summary>Legt ein virtuelles Gerät an, wie „devcon install“.</summary>
internal static class TestDevice
{
    private static Guid System = new("4d36e97d-e325-11ce-bfc1-08002be10318");

    public static void Create(string name, params string[] hardwareIds)
    {
        var set = SetupDiCreateDeviceInfoList(ref System, 0);
        try
        {
            var data = new DevInfo { Size = Marshal.SizeOf<DevInfo>() };
            var ids = global::System.Text.Encoding.Unicode.GetBytes(string.Join('\0', hardwareIds) + "\0\0");
            if (!SetupDiCreateDeviceInfoW(set, name, ref System, name, 0, 1, ref data) ||
                !SetupDiSetDeviceRegistryPropertyW(set, ref data, 1, ids, ids.Length) ||
                !SetupDiCallClassInstaller(0x19, set, ref data)) throw new Win32Exception();
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevInfo { public int Size; public Guid Class; public uint Inst; public nint Reserved; }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern nint SetupDiCreateDeviceInfoList(ref Guid cls, nint parent);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiCreateDeviceInfoW(nint set, string name, ref Guid cls, string description, nint parent, int flags, ref DevInfo data);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiSetDeviceRegistryPropertyW(nint set, ref DevInfo data, int property, byte[] value, int size);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(int function, nint set, ref DevInfo data);
    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(nint set);
}
