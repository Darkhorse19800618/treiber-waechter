using TreiberWaechter.Core;

namespace TreiberWaechter.Windows;

/// <summary>
/// Hält Microsofts Sperrliste für anfällige Treiber (N02) auf dem PC bereit und erneuert sie wöchentlich.
/// Ist sie gar nicht zu bekommen, wird nichts installiert.
/// </summary>
public static class BlocklistStore
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    /// <summary>Prüft alle Treiberdateien neben den genannten INF-Dateien. null = nichts gesperrt, sonst der Grund.</summary>
    public static string? Check(IEnumerable<string> infs, Action<string>? log)
    {
        DriverBlocklist list;
        try { list = Load(log); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or System.Xml.XmlException or UnauthorizedAccessException)
        {
            return $"Microsofts Sperrliste für anfällige Treiber ist gerade nicht abrufbar ({ex.Message}). Ohne sie wird nichts installiert.";
        }
        foreach (var sys in infs.Select(i => Path.GetDirectoryName(i)!).Distinct(StringComparer.OrdinalIgnoreCase)
                     .SelectMany(d => Directory.EnumerateFiles(d, "*.sys", SearchOption.AllDirectories)).Distinct(StringComparer.OrdinalIgnoreCase))
            if (list.CheckFile(sys) is { } reason) return $"{reason} Der Treiber wird nicht installiert.";
        return null;
    }

    public static DriverBlocklist Load(Action<string>? log)
    {
        var cache = Path.Combine(AppPaths.Vendor, "sperrliste.xml");
        var fresh = File.Exists(cache) && DateTime.UtcNow - File.GetLastWriteTimeUtc(cache) < MaxAge;
        if (!fresh)
        {
            try
            {
                var xml = DriverBlocklist.Download();
                var list = DriverBlocklist.Parse(xml);
                AtomicFile.WriteAllText(cache, xml);
                log?.Invoke($"Microsoft-Sperrliste geladen: {list.HashCount} Prüfsummen, {list.NameCount} Dateinamen.");
                return list;
            }
            catch (Exception ex) when (File.Exists(cache) && ex is HttpRequestException or TaskCanceledException or InvalidDataException or System.Xml.XmlException)
            {
                log?.Invoke($"Microsoft-Sperrliste nicht erneuert ({ex.Message}), nutze die zuletzt geladene.");
            }
        }
        return DriverBlocklist.Parse(File.ReadAllText(cache));
    }
}
