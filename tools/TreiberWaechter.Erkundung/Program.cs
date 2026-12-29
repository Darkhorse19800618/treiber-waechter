// Vorübergehend: prüft die Katalog-Leser von Lenovo, Dell und HP gegen die echten Dateien (läuft im Ablauf "Erkundung").
using System.Diagnostics;
using TreiberWaechter.Core;

var http = new HttpClient();
var temp = Directory.CreateTempSubdirectory().FullName;

string Expand(string cab)
{
    var dir = Path.Combine(temp, Path.GetFileNameWithoutExtension(cab) + "-x");
    Directory.CreateDirectory(dir);
    Process.Start(Path.Combine(Environment.SystemDirectory, "expand.exe"), $"\"{cab}\" -F:* \"{dir}\"")!.WaitForExit();
    return Directory.EnumerateFiles(dir).First();
}

// Lenovo 80VV (MIIX 720, pc-02)
foreach (var url in LenovoCatalog.CatalogUrls("80VV", 19045))
{
    using var resp = await http.GetAsync(url);
    Console.WriteLine($"Lenovo 80VV {url}: {(int)resp.StatusCode}");
    if (!resp.IsSuccessStatusCode) continue;
    var its = LenovoCatalog.ParseCatalog((await resp.Content.ReadAsStringAsync()).TrimStart('\uFEFF'));
    Console.WriteLine($"  {its.Count} Pakete");
    foreach (var item in its)
    {
        using var r = await http.GetAsync(item.Location);
        if (!r.IsSuccessStatusCode) { Console.WriteLine($"  ({(int)r.StatusCode}) {item.Location}"); continue; }
        var bytes = await r.Content.ReadAsByteArrayAsync();
        var p = LenovoCatalog.ParseDescriptor(System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'), item.Location);
        Console.WriteLine(p is null ? $"  (kein Treiber) {item.Location}" : $"  {p.Id} {p.Title} | {p.DriverVersion} | {p.ReleaseDate:yyyy-MM-dd} | {string.Join(" ", p.HardwareIds.Take(3))} | entpackbar={p.ExtractArguments is not null}");
    }
}

// Lenovo
var lenovoUrl = LenovoCatalog.CatalogUrls("81C3", 19045).Last();
var items = LenovoCatalog.ParseCatalog((await http.GetStringAsync(lenovoUrl)).TrimStart('\uFEFF'));
var lenovo = new List<LenovoPackage>();
foreach (var item in items)
{
    var bytes = await http.GetByteArrayAsync(item.Location);
    var ok = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) == item.Sha256;
    var p = LenovoCatalog.ParseDescriptor(System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'), item.Location);
    if (p is not null) lenovo.Add(p);
    if (!ok) Console.WriteLine($"Lenovo Prüfsumme falsch: {item.Location}");
}
Console.WriteLine($"Lenovo 81C3: {items.Count} Pakete, {lenovo.Count} Treiber, {lenovo.Count(p => p.ExtractArguments is not null)} entpackbar");
foreach (var p in lenovo.Take(5)) Console.WriteLine($"  {p.Id} {p.Title} {p.DriverVersion} {p.HardwareIds.FirstOrDefault()} {p.InstallerUrl}");

// Dell
var dellCab = Path.Combine(temp, "dell.cab");
await File.WriteAllBytesAsync(dellCab, await http.GetByteArrayAsync(DellCatalog.CatalogUrl));
var sw = Stopwatch.StartNew();
using (var reader = new StreamReader(Expand(dellCab), detectEncodingFromByteOrderMarks: true))
{
    var dell = DellCatalog.Parse(reader, "0CF4", 19045);
    Console.WriteLine($"Dell 0CF4 Win10: {dell.Count} Treiber ({sw.ElapsedMilliseconds} ms)");
    foreach (var p in dell.Take(5)) Console.WriteLine($"  {p.Id} {p.Title} {p.DriverVersion} {p.HardwareIds.Count} IDs {p.Url}");
}
using (var reader = new StreamReader(Path.Combine(temp, "dell-x", Directory.EnumerateFiles(Path.Combine(temp, "dell-x")).First()), detectEncodingFromByteOrderMarks: true))
    Console.WriteLine($"Dell 0CF4 Win11: {DellCatalog.Parse(reader, "0CF4", 26100).Count} Treiber");

// HP
foreach (var (id, build, ver) in new[] { ("8549", 19045, "22H2"), ("8549", 26100, "24H2") })
{
    foreach (var url in HpCatalog.ReferenceUrls(id, build, ver))
    {
        var r = await http.GetAsync(url);
        if (!r.IsSuccessStatusCode) continue;
        var cab = Path.Combine(temp, $"hp{build}.cab");
        await File.WriteAllBytesAsync(cab, await r.Content.ReadAsByteArrayAsync());
        var hp = HpCatalog.Parse(await File.ReadAllTextAsync(Expand(cab)));
        Console.WriteLine($"HP {id} {build}: {url} -> {hp.Count} Treiber");
        foreach (var p in hp.Take(5)) Console.WriteLine($"  {p.Id} {p.Title} {p.DriverVersion} {p.HardwareIds.FirstOrDefault()} {p.Url}");
        break;
    }
}
