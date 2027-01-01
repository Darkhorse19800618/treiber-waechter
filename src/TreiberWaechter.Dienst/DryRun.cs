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
                .Where(d => !d.DisplayOnly).Where(d => d.Driver?.Provider is not { } p || !p.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) || IsPeripheral(d))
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
            WriteDiagnosis(devices, version);

            Console.WriteLine();
            Console.WriteLine("Suche bei Windows Update, das kann einige Minuten dauern …");
            var settings = new JsonFileStore<Settings>(File.Exists(AppPaths.Settings) ? AppPaths.Settings : Path.Combine(temp, "s.json"), () => new Settings());
            var engine = new UpdateEngine(
                inventory,
                [new VendorCatalogSource(CatalogConfig.Url, CatalogConfig.PublicKeyPem, Path.Combine(temp, "Hersteller"), Console.WriteLine),
                 VendorCatalogSource.Beta(Path.Combine(temp, "Beta"), () => settings.Load().Normalized(), Console.WriteLine),
                 new LenovoModelSource(Path.Combine(temp, "Lenovo"), Console.WriteLine),
                 new DellModelSource(Path.Combine(temp, "Dell"), Console.WriteLine),
                 new HpModelSource(Path.Combine(temp, "HP"), Console.WriteLine),
                 new AsusModelSource(Path.Combine(temp, "ASUS"), Console.WriteLine),
                 new WindowsUpdateDriverSource(Console.WriteLine)],
                new DriverBackup(Path.Combine(temp, "Sicherungen")),
                new WindowsSystemConditions(),
                settings,
                new JsonFileStore<EngineState>(Path.Combine(temp, "z.json"), () => new EngineState()),
                new HistoryStore(Path.Combine(temp, "v.jsonl")),
                log: Console.WriteLine)
            {
                DryRun = true,
                KnownProblems = KnownProblemDownload.Create(temp, Console.WriteLine),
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

    /// <summary>
    /// Für Geräte, bei denen Windows einen neuen Treiber nicht übernommen hat (Ausschluss mit diesem Grund):
    /// Treiberliste von pnputil und den letzten Installationsabschnitt aus setupapi.dev.log auf den Desktop schreiben.
    /// </summary>
    private static void WriteDiagnosis(IReadOnlyList<DeviceInfo> devices, string version)
    {
        try
        {
            var settings = new JsonFileStore<Settings>(AppPaths.Settings, () => new Settings()).Load();
            var ids = settings.Exclusions.Where(e => e.OfferKey is not null).Select(e => e.InstanceId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (ids.Count == 0) return;
            var lines = new List<string> { $"# Treiber-Wächter {version}, Diagnose vom {DateTime.Now:dd.MM.yyyy HH:mm}", "" };
            string[] log = [];
            var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", "setupapi.dev.log");
            try { log = File.ReadAllLines(logPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            foreach (var id in ids)
            {
                var device = devices.FirstOrDefault(d => string.Equals(d.InstanceId, id, StringComparison.OrdinalIgnoreCase));
                lines.Add($"===== {device?.Name ?? id}");
                lines.Add($"Gerät: {id}");
                if (device is not null)
                {
                    lines.Add($"Hardware-IDs: {string.Join(" | ", device.HardwareIds)}");
                    lines.Add($"Installiert: {device.Driver?.Version} vom {device.Driver?.Date:dd.MM.yyyy}, {device.Driver?.InfName}, zugeordnet über {device.Driver?.MatchedHardwareId}");
                }
                foreach (var e in settings.Exclusions.Where(e => string.Equals(e.InstanceId, id, StringComparison.OrdinalIgnoreCase) && e.OfferKey is not null))
                    lines.Add($"Ausgeschlossen: {e.OfferKey} {e.Version} ({e.Reason})");
                lines.Add("");
                lines.Add("--- pnputil /enum-devices /drivers");
                var psi = new System.Diagnostics.ProcessStartInfo("pnputil.exe", $"/enum-devices /instanceid \"{id}\" /drivers")
                    { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    lines.Add(p?.StandardOutput.ReadToEnd().Trim() ?? "");
                    p?.WaitForExit(60_000);
                }
                lines.Add("");
                lines.Add("--- letzte Installation laut setupapi.dev.log");
                // Der letzte Abschnitt (>>> … <<<), in dem das Gerät vorkommt.
                var hit = Array.FindLastIndex(log, l => l.Contains(id, StringComparison.OrdinalIgnoreCase));
                var start = hit < 0 ? -1 : Array.FindLastIndex(log, hit, l => l.StartsWith(">>>", StringComparison.Ordinal));
                if (start < 0) lines.Add("(kein Eintrag)");
                else
                {
                    var end = Array.FindIndex(log, start + 1, l => l.StartsWith("<<<", StringComparison.Ordinal));
                    lines.AddRange(log.Skip(start).Take((end < 0 ? log.Length : end + 1) - start).Take(400));
                }
                lines.Add("");
            }
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Treiber-Waechter-Diagnose.txt");
            File.WriteAllLines(file, lines);
            Console.WriteLine($"Diagnose gespeichert: {file}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Console.WriteLine($"Diagnose nicht möglich: {ex.Message}");
        }
    }
}
