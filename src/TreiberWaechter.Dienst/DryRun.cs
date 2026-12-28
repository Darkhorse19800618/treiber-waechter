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
            // keine Namen, Seriennummern oder sonstigen Daten.
            var idFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Treiber-Waechter-Geraetekennungen.txt");
            var idLines = devices
                .Where(d => d.Driver?.Provider is not { } p || !p.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d.DeviceClass)
                .Select(d => $"{d.DeviceClass}\t{d.Driver?.Version ?? "-"}\t{string.Join(" | ", d.HardwareIds.Take(3))}");
            File.WriteAllLines(idFile, idLines);
            Console.WriteLine();
            Console.WriteLine($"Gerätekennungen gespeichert: {idFile}");

            Console.WriteLine();
            Console.WriteLine("Suche bei Windows Update, das kann einige Minuten dauern …");
            var engine = new UpdateEngine(
                inventory,
                [new VendorCatalogSource(CatalogConfig.Url, CatalogConfig.PublicKeyPem, Path.Combine(temp, "Hersteller"), Console.WriteLine),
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
