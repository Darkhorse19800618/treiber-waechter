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

    /// <summary>
    /// Echter Drucker im Netz. PDF- und Bilddrucker (PDF-XChange, PaperPort …) bringen eigene Anschlüsse mit, deshalb zählt nur,
    /// was erkennbar ins Netz führt: der Anschlussdienst von Windows, dem der Anschluss gehört, oder der Name des Anschlusses.
    /// </summary>
    public static bool IsNetworkPrinter(string? port, string? monitor, string? driver) =>
        !string.IsNullOrWhiteSpace(port) && (NetworkMonitor().IsMatch(monitor ?? "") || NetworkPort().IsMatch(port)) &&
        !VirtualDrivers.Any(v => driver?.StartsWith(v, StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>Ohne echte Angabe steht in der Druckerliste 0.0.0.0.</summary>
    public static string? CleanVersion(string? version) => version is null || version.All(c => c is '0' or '.') ? null : version;

    // Windows selbst (TCP/IP, WSD, IPP, LPR) und die Anschlussdienste von Canon, Epson und Brother.
    [GeneratedRegex(@"TCP/?IP|\bWSD\b|\bIPP\b|Internet|\bLPR\b|BJNP|EpsonNet|Network|\bLAN\b", RegexOptions.IgnoreCase)]
    private static partial Regex NetworkMonitor();

    [GeneratedRegex(@"^(IP_|WSD-|IPP|https?:|\\\\|CNBJNP_|BR[NW][0-9A-F]{6}|\d{1,3}(\.\d{1,3}){3})", RegexOptions.IgnoreCase)]
    private static partial Regex NetworkPort();
}
