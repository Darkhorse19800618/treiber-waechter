using Microsoft.Extensions.Logging.EventLog;
using TreiberWaechter.Core;
using TreiberWaechter.Dienst;
using TreiberWaechter.Windows;

// Kurzer Hilfsprozess des Dienstes; muss vor jeder anderen COM-Nutzung laufen.
if (args is [SrClient.Argument, ..])
{
    return SrClient.RunHelper(args.ElementAtOrDefault(1) ?? "Treiber-Wächter");
}

// Testlauf von Hand (als Administrator): zeigt Geräte und gefundene Updates, installiert nichts.
if (args.Contains("--testlauf", StringComparer.OrdinalIgnoreCase))
{
    return await DryRun.RunAsync();
}

// Einmalig für den Betreiber des Prüfdienstes: Schlüsselpaar für die Treiberliste erzeugen.
if (args.Contains("--schluessel-erzeugen", StringComparer.OrdinalIgnoreCase))
{
    return KeyTool.Run();
}

// Vom Dienst gestartet: tauscht die Programmdateien gegen die neue Version aus.
if (args.Contains(ProgramSwap.Argument, StringComparer.OrdinalIgnoreCase))
{
    return await ProgramSwap.RunAsync(args);
}

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "TreiberWaechter");
builder.Logging.AddEventLog(new EventLogSettings { SourceName = "TreiberWaechter", LogName = "Application" });

builder.Services.AddSingleton<WindowsSystemConditions>();
builder.Services.AddSingleton<CheckTrigger>();
builder.Services.AddSingleton(sp =>
{
    var logger = sp.GetRequiredService<ILogger<UpdateEngine>>();
    void Log(string m) => logger.LogInformation("{Message}", m);
    var settings = new JsonFileStore<Settings>(AppPaths.Settings, () => new Settings());
    return new UpdateEngine(
        new WmiDeviceInventory(),
        [new VendorCatalogSource(CatalogConfig.Url, CatalogConfig.PublicKeyPem, AppPaths.Vendor, Log), VendorCatalogSource.Beta(Path.Combine(AppPaths.Vendor, "Beta"), () => settings.Load().Normalized(), Log), new LenovoModelSource(Path.Combine(AppPaths.Vendor, "Lenovo"), Log), new DellModelSource(Path.Combine(AppPaths.Vendor, "Dell"), Log), new HpModelSource(Path.Combine(AppPaths.Vendor, "HP"), Log), new AsusModelSource(Path.Combine(AppPaths.Vendor, "ASUS"), Log), new WindowsUpdateDriverSource(Log)],
        new DriverBackup(AppPaths.Backups, Log) { RestorePointHelper = Environment.ProcessPath },
        sp.GetRequiredService<WindowsSystemConditions>(),
        settings,
        new JsonFileStore<EngineState>(AppPaths.State, () => new EngineState()),
        new HistoryStore(AppPaths.History),
        log: Log)
    {
        BootTimeUtc = WindowsSystemConditions.BootTimeUtc,
        InstalledByWindowsUpdate = WindowsUpdateActivity.Installed,
        KnownProblems = KnownProblemDownload.Create(AppPaths.Vendor, Log),
    };
});
builder.Services.AddSingleton<SelfUpdater>();
builder.Services.AddHostedService<SchedulerWorker>();
builder.Services.AddHostedService<PipeServer>();

await builder.Build().RunAsync();
return 0;
