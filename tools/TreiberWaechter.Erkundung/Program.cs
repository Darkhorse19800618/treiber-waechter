// Prüft die Katalog-Leser gegen die echten Quellen der Hersteller (Ablauf "Erkundung"). Installiert nichts.
// Aufruf: TreiberWaechter.Erkundung <Arbeitsordner>
using TreiberWaechter.Core;
using TreiberWaechter.Windows;

// Aus pwsh heraus gestartet, fände Windows PowerShell 5.1 sonst die falschen Module und könnte keine Signatur prüfen.
Environment.SetEnvironmentVariable("PSModulePath", null);
var temp = Directory.CreateDirectory(args[0]).FullName;
using var http = new HttpClient();
http.DefaultRequestHeaders.UserAgent.ParseAdd("TreiberWaechter/0.7");
var failures = 0;

var blocklist = DriverBlocklist.Parse(DriverBlocklist.Download());
Console.WriteLine($"Sperrliste: {blocklist.HashCount} Prüfsummen, {blocklist.NameCount} Dateinamen");

foreach (var (board, model) in new[] { ("X515EA", ""), ("", "ROG Zephyrus G14 GA402RJ_GA402RJ"), ("UX3405MA", "") })
{
    var name = AsusCatalog.ModelNames(board, model).First();
    var packages = AsusCatalog.Parse(await http.GetStringAsync(AsusCatalog.CatalogUrl(name, 26100)));
    Console.WriteLine($"ASUS {name}: {packages.Count} Treiber in {packages.Select(p => p.Url).Distinct().Count()} Paketen");
    if (packages.Count == 0) { failures++; continue; }
    using var source = new AsusModelSource(Path.Combine(temp, "ASUS"), Console.WriteLine);
    foreach (var package in packages.OrderByDescending(p => p.ReleaseDate).DistinctBy(p => p.Url).Take(5))
    {
        var dir = Path.Combine(temp, "x");
        var problem = await source.FetchAsync(package, dir, CancellationToken.None);
        var infs = problem is null ? Directory.EnumerateFiles(dir, "*.inf", SearchOption.AllDirectories).ToList() : [];
        var named = infs.Count(f => package.HardwareIds.Any(id => File.ReadAllText(f).Contains(string.Join('&', id.Split('&').Take(2)), StringComparison.OrdinalIgnoreCase) ||
                                                                 System.Text.Encoding.Unicode.GetString(File.ReadAllBytes(f)).Contains(string.Join('&', id.Split('&').Take(2)), StringComparison.OrdinalIgnoreCase)));
        var blocked = infs.Count == 0 ? null : BlocklistStore.Check(infs, null);
        Console.WriteLine($"  {package.Title} {package.DriverVersion}: {problem ?? $"{infs.Count} INF, davon {named} mit Gerätekennung"}{(blocked is null ? "" : " | " + blocked)}");
        if (problem is not null || named == 0) failures++;
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
}
Console.WriteLine($"Fehler: {failures}");
return failures == 0 ? 0 : 1;
