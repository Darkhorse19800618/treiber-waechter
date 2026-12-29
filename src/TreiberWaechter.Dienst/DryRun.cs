using TreiberWaechter.Core;
using TreiberWaechter.Windows;

namespace TreiberWaechter.Dienst;

/// <summary>
/// Testlauf für die Konsole: <c>TreiberWaechter.Dienst.exe --testlauf</c>.
/// Erkennt alle Geräte, sucht bei Windows Update und zeigt, was installiert würde. Ändert nichts am System.
/// </summary>
internal static class DryRun
{
    public static async Task<int> RunAsync()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("Treiber-Wächter Testlauf (es wird nichts installiert)");
        Console.WriteLine(new string('-', 60));
        var version = (System.Reflection.Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "?").Split('+')[0];
        Console.WriteLine($"Treiber-Wächter {version}");
        var build = Environment.OSVersion.Version.Build;
        Console.WriteLine($"Windows-Build {build}");
        if (build < 19045)
            Console.WriteLine("Achtung: Für die Installation braucht der Treiber-Wächter Windows 10 Version 22H2 (Build 19045) oder Windows 11. " +
                              "Bitte zuerst Windows über Windows Update aktualisieren.");

        var temp = Directory.CreateTempSubdirectory("treiberwaechter-test").FullName;
        try
        {
            var inventory = new WmiDeviceInventory();
            var devices = await inventory.GetDevicesAsync(CancellationToken.None);
            Console.WriteLine($"{devices.Count} Geräte erkannt:");
            foreach (var group in devices.GroupBy(d => d.DeviceClass).OrderBy(g => g.Key))
            {
                Console.WriteLine();
                Console.WriteLine($"[{(group.Key.Length == 0 ? "Ohne Klasse" : group.Key)}]");
                foreach (var d in group.OrderBy(d => d.Name))
                {
                    var driver = d.Driver is null ? (d.HasProblem ? "kein Treiber" : "kein eigener Treiber (nicht nötig)") : $"{d.Driver.Version} vom {d.Driver.Date:dd.MM.yyyy} ({d.Driver.Provider})";
                    var problem = d.HasProblem ? $"  PROBLEM Code {d.ProblemCode}" : "";
                    Console.WriteLine($"  {d.Name}: {driver}{problem}");
                }
            }

            // Gerätekennungen für den Prüfdienst: nur Hardware-IDs von Geräten mit Herstellertreiber oder ohne Treiber,
            // dazu Zubehör (USB, HID, Bluetooth mit Herstellerkennung VID), auch wenn es mit dem Windows-Treiber läuft.
            // Keine Namen, Seriennummern oder sonstigen Daten.
            static bool IsPeripheral(DeviceInfo d) => d.HardwareIds.Any(h =>
                (h.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) || h.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase) ||
                 h.StartsWith(@"BTHENUM\", StringComparison.OrdinalIgnoreCase)) &&
                (h.Contains("VID_", StringComparison.OrdinalIgnoreCase) || h.Contains("VID&", StringComparison.OrdinalIgnoreCase)));
            var idFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Treiber-Waechter-Geraetekennungen.txt");
            var idLines = devices
                .Where(d => d.Driver?.Provider is not { } p || !p.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) || IsPeripheral(d))
                .OrderBy(d => d.DeviceClass)
                .Select(d => $"{d.DeviceClass}\t{d.Driver?.Version ?? "-"}\t{string.Join(" | ", d.HardwareIds.Take(3))}" +
                             (d.Driver?.MatchedHardwareId is { Length: > 0 } m ? $"\tzugeordnet über {m}" : ""));
            // Erste Zeile: Windows-Build, damit klar ist, für welche Windows-Version Treiber gesucht werden.
            var model = SystemModel.Read();
            File.WriteAllLines(idFile, new[]
            {
                $"# Treiber-Wächter {version}",
                $"# Windows-Build {Environment.OSVersion.Version.Build}",
                $"# PC-Hersteller: {model.Manufacturer}",
                $"# Modell: {model.Model} | Produkt: {model.ProductName} | Version: {model.ProductVersion} | SKU: {model.Sku} | Mainboard: {model.BaseBoard}",
            }.Concat(idLines));
            Console.WriteLine($"PC: {model.Manufacturer} {model.Model} ({model.ProductName}, SKU {model.Sku})");
            Console.WriteLine();
            Console.WriteLine($"Gerätekennungen gespeichert: {idFile}");

            Console.WriteLine();
            Console.WriteLine("Suche bei Windows Update, das kann einige Minuten dauern …");
            var engine = new UpdateEngine(
                inventory,
                [new VendorCatalogSource(CatalogConfig.Url, CatalogConfig.PublicKeyPem, Path.Combine(temp, "Hersteller"), Console.WriteLine),
                 new LenovoModelSource(Path.Combine(temp, "Lenovo"), Console.WriteLine),
                 new DellModelSource(Path.Combine(temp, "Dell"), Console.WriteLine),
                 new HpModelSource(Path.Combine(temp, "HP"), Console.WriteLine),
                 new WindowsUpdateDriverSource(Console.WriteLine)],
                new DriverBackup(Path.Combine(temp, "Sicherungen")),
                new WindowsSystemConditions(),
                new JsonFileStore<Settings>(File.Exists(AppPaths.Settings) ? AppPaths.Settings : Path.Combine(temp, "s.json"), () => new Settings()),
                new JsonFileStore<EngineState>(Path.Combine(temp, "z.json"), () => new EngineState()),
                new HistoryStore(Path.Combine(temp, "v.jsonl")),
                log: Console.WriteLine)
            {
                DryRun = true,
            };
            Console.WriteLine(await engine.RunCycleAsync(manual: true, CancellationToken.None));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Fehler: {ex.Message}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { }
            Console.WriteLine();
            Console.WriteLine("Zum Schließen Enter drücken.");
            Console.ReadLine();
        }
    }
}
