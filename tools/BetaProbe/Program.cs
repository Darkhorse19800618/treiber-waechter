using TreiberWaechter.Core; using TreiberWaechter.Windows;
var pem = File.ReadAllText(args[1]); var url = args[0];
DeviceInfo Gpu(string v) => new() { InstanceId = "GPU", Name = "RTX 3060", DeviceClass = "Display",
    HardwareIds = [@"PCI\VEN_10DE&DEV_2504&SUBSYS_40741458&REV_A1", @"PCI\VEN_10DE&DEV_2504&SUBSYS_40741458"], CompatibleIds = [@"PCI\VEN_10DE&DEV_2504&REV_A1", @"PCI\VEN_10DE&DEV_2504"],
    Driver = new InstalledDriver { Version = v, Date = new DateTime(2026, 11, 3), InfName = "oem3.inf", MatchedHardwareId = @"PCI\VEN_10DE&DEV_2504" } };
var settings = new Settings();
VendorCatalogSource Make(string u) => VendorCatalogSource.Beta(Path.Combine(args[2], "Beta"), () => settings, Console.WriteLine, u + "beta-liste.json", pem);
var ok = true; void Check(string n, bool b) { Console.WriteLine($"PRUEFUNG {(b ? "OK" : "FEHLER")} {n}"); ok &= b; }
Check("ohne Erlaubnis kein Abruf", (await Make("http://localhost:1/").SearchAsync([Gpu("32.0.16.2114")], default)).Count == 0);
settings = new Settings { BetaDevices = ["GPU"] };
Check("fehlende Liste ist kein Fehler", (await Make(url + "gibtsnicht/").SearchAsync([Gpu("32.0.16.2114")], default)).Count == 0);
var source = Make(url);
var offers = await source.SearchAsync([Gpu("32.0.16.2114")], default);
Check("Beta gefunden", offers is [{ IsBeta: true, DriverVersion: "32.0.16.2135", SourceId: "hersteller-beta" }]);
Check("normale Quelle nimmt keine Betas", (await new VendorCatalogSource(url + "beta-liste.json", pem, Path.Combine(args[2], "N"), Console.WriteLine).SearchAsync([Gpu("32.0.16.2114")], default)).Count == 0);
var r = await source.InstallAsync(offers[0], default);
Console.WriteLine($"Installation: {r.Result} {r.Message}");
Check("Paket geladen, entpackt, von pnputil angenommen", r.Result != InstallResult.Fehlgeschlagen || r.Message.Contains("für kein Gerät"));
return ok ? 0 : 1;
