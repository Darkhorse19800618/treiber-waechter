using System.Diagnostics.Eventing.Reader;

namespace TreiberWaechter.Windows;

/// <summary>Holt aus dem Windows-Protokoll, warum ein Wiederherstellungspunkt nicht zustande kam.</summary>
internal static class RestorePointEvents
{
    private const int MaxLength = 400;

    public static string? Since(DateTime started)
    {
        try
        {
            var from = started.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
            var query = new EventLogQuery("Application", PathType.LogName,
                $"*[System[Provider[@Name='System Restore' or @Name='VSS'] and (Level=1 or Level=2 or Level=3) and TimeCreated[@SystemTime>='{from}']]]");
            using var reader = new EventLogReader(query);
            var found = new List<(bool Restore, string Text)>();
            while (found.Count < 20 && reader.ReadEvent() is { } e)
            {
                using (e)
                {
                    string? text = null;
                    try { text = e.FormatDescription(); } catch (EventLogException) { }
                    text = string.Join(" ", (text ?? string.Join(", ", e.Properties.Select(p => p.Value))).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                    found.Add((e.ProviderName == "System Restore", $"{e.ProviderName} {e.Id}: {text}"));
                }
            }
            if (found.Count == 0) return null;
            // VSS nennt meist die eigentliche Ursache, „System Restore“ nur das Ergebnis.
            var best = found.Where(f => !f.Restore).Concat(found.Where(f => f.Restore)).First().Text;
            return best.Length > MaxLength ? best[..MaxLength] + " …" : best;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
