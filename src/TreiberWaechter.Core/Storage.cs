using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TreiberWaechter.Core;

public static class Json
{
    public static readonly JsonSerializerOptions Options = Create(indented: true);
    public static readonly JsonSerializerOptions Compact = Create(indented: false);

    private static JsonSerializerOptions Create(bool indented)
    {
        // Immer \n als Zeilenende, auch unter Windows: Die Signatur der Treiberliste gilt für genau diese Bytes.
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = indented, NewLine = "\n" };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }
}

public static class AtomicFile
{
    /// <summary>
    /// Schreibt erst in eine temporäre Datei und ersetzt dann das Original.
    /// Ein Stromausfall hinterlässt so nie eine halb geschriebene Datei (N05).
    /// </summary>
    public static void WriteAllText(string path, string content) => WriteAllBytes(path, new UTF8Encoding(false).GetBytes(content));

    public static void WriteAllBytes(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(content);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    public static T? ReadJson<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json.Options);
        }
        catch (JsonException)
        {
            // Beschädigte Datei beiseitelegen statt abzustürzen.
            File.Move(path, path + $".defekt-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true);
            return null;
        }
    }

    public static void WriteJson<T>(string path, T value) =>
        WriteAllText(path, JsonSerializer.Serialize(value, Json.Options));
}

public enum HistoryKind
{
    Gefunden,
    Installiert,
    NeustartNoetig,
    Fehlgeschlagen,
    Zurueckgesetzt,
    Abgelehnt,
    Zurueckgehalten,
    Hinweis,
    /// <summary>Eine abgeschlossene Suche: welche Quellen gefragt wurden und was herauskam (N12).</summary>
    Geprueft,
}

/// <summary>Ein Eintrag im Verlauf (F16, N12).</summary>
public sealed record HistoryEntry
{
    public DateTime Time { get; init; } = DateTime.UtcNow;
    public HistoryKind Kind { get; init; }
    public string DeviceName { get; init; } = "";
    public string? InstanceId { get; init; }
    public string? OldVersion { get; init; }
    public string? NewVersion { get; init; }
    public string? Source { get; init; }
    public string Message { get; init; } = "";
}

/// <summary>Verlauf als JSON-Lines-Datei: jede Zeile ein Eintrag, nur anhängen.</summary>
public sealed class HistoryStore(string path)
{
    private const int CachedEntries = 200;
    private readonly Lock _gate = new();
    // Die Oberfläche fragt jede Minute; dafür nicht jedes Mal die ganze, über Jahre wachsende Datei lesen.
    private IReadOnlyList<HistoryEntry>? _latest;
    private (long Length, DateTime Written) _latestStamp;

    public string Path => path;

    public void Add(HistoryEntry entry)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.WriteLine(JsonSerializer.Serialize(entry, Json.Compact));
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }
    }

    /// <summary>Die neuesten Einträge zuerst.</summary>
    public IReadOnlyList<HistoryEntry> ReadLatest(int max)
    {
        lock (_gate)
        {
            var file = new FileInfo(path);
            if (!file.Exists) return [];
            var stamp = (file.Length, file.LastWriteTimeUtc);
            if (max <= CachedEntries && _latest is not null && _latestStamp == stamp) return _latest.Take(max).ToList();
            var result = new List<HistoryEntry>();
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    if (JsonSerializer.Deserialize<HistoryEntry>(line, Json.Compact) is { } e) result.Add(e);
                }
                catch (JsonException)
                {
                    // Eine abgeschnittene letzte Zeile (Stromausfall) wird übersprungen.
                }
            }
            result.Reverse();
            _latest = result.Take(CachedEntries).ToList();
            _latestStamp = stamp;
            return result.Take(max).ToList();
        }
    }

    public static string ToCsv(IEnumerable<HistoryEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Zeit;Art;Gerät;Alte Version;Neue Version;Quelle;Meldung");
        foreach (var e in entries)
        {
            sb.AppendLine(string.Join(';',
                e.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                e.Kind,
                Csv(e.DeviceName), Csv(e.OldVersion), Csv(e.NewVersion), Csv(e.Source), Csv(e.Message)));
        }
        return sb.ToString();
    }

    private static string Csv(string? value)
    {
        value ??= "";
        // Schutz vor Formel-Ausführung beim Öffnen in Excel.
        if (value.Length > 0 && "=+-@".Contains(value[0])) value = "'" + value;
        return value.Contains(';') || value.Contains('"') || value.Contains('\n')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }
}

/// <summary>Laufzeitzustand des Dienstes, der Neustarts übersteht.</summary>
public sealed record EngineState
{
    public DateTime? LastCheckUtc { get; init; }
    public string? LastCheckResult { get; init; }
    public List<BackupRecord> Backups { get; init; } = [];
    public List<PendingVerification> PendingVerifications { get; init; } = [];
    /// <summary>Installation, die gerade läuft; übersteht einen Stromausfall (N05).</summary>
    public RunningInstall? Running { get; init; }
    /// <summary>Vom Nutzer freigegebene Angebote (Quelle:ID).</summary>
    public List<string> ApprovedOffers { get; init; } = [];
    /// <summary>Bekannte Probleme, trotz derer der Nutzer ein Angebot freigegeben hat („Quelle:ID|Problem“).</summary>
    public List<string> AcknowledgedProblems { get; init; } = [];
    /// <summary>Bereits im Verlauf als „gefunden“ gemeldete Angebote, damit nichts doppelt gemeldet wird.</summary>
    public List<string> AnnouncedOffers { get; init; } = [];
    /// <summary>Zahl der fehlgeschlagenen Installationen je Angebot. Ab 3 Versuchen wird nicht mehr versucht.</summary>
    /// <remarks>Schlüssel: „Quelle:ID|Geräte-Instanz“, denn ein Paket kann für mehrere Geräte gelten.</remarks>
    public Dictionary<string, int> FailedAttempts { get; init; } = [];
    /// <summary>Letzter Fehlergrund je Schlüssel aus <see cref="FailedAttempts"/>.</summary>
    public Dictionary<string, string> FailedReasons { get; init; } = [];
    /// <summary>Wann ein Angebot (Quelle:ID) auf diesem PC zum ersten Mal gefunden wurde. Ab da läuft die Wartezeit.</summary>
    public Dictionary<string, DateTime> FirstSeenOffers { get; init; } = [];
    /// <summary>Welche Version der Treiber-Wächter je Gerät zuletzt installiert hat.</summary>
    public List<InstalledRecord> InstalledDrivers { get; init; } = [];
}
