using System.Text.RegularExpressions;

namespace TreiberWaechter.Core;

/// <summary>
/// Netzwerkdrucker (F01) sind für Windows keine Geräte mit Hardware-ID an einem Anschluss, sondern Druckerwarteschlangen.
/// Sie werden erkannt und mit Treiber angezeigt, aber nicht aktualisiert: Ein neuer Treiber im Treiberspeicher ändert an
/// einer bestehenden Warteschlange nichts, und sichern und zurückholen ließe er sich auch nicht.
/// </summary>
public static partial class NetworkPrinters
{
    public const string Note = "Netzwerkdrucker: wird angezeigt, aber nicht automatisch aktualisiert. Neue Treiber kommen über Windows oder den Druckerhersteller.";

    private static readonly string[] VirtualDrivers =
        ["Microsoft Print To PDF", "Microsoft XPS", "Microsoft Shared Fax", "Send to Microsoft OneNote", "Microsoft Software Printer", "Remote Desktop Easy Print"];

    /// <summary>Echter Drucker, der nicht schon als USB-Gerät in der Geräteliste steht.</summary>
    public static bool IsNetworkPrinter(string? port, string? driver) =>
        !string.IsNullOrWhiteSpace(port) && !LocalPort().IsMatch(port) &&
        !VirtualDrivers.Any(v => driver?.StartsWith(v, StringComparison.OrdinalIgnoreCase) == true);

    // USB und alte Kabelanschlüsse, Ausgabe in Dateien, Fax, OneNote und Drucker aus einer Fernsitzung.
    [GeneratedRegex(@"^(USB\d|DOT4|LPT\d|COM\d|TS\d|FILE:|PORTPROMPT:|NUL:?$|SHRFAX:|XPSPort:|Microsoft\.Office\.OneNote)", RegexOptions.IgnoreCase)]
    private static partial Regex LocalPort();
}
