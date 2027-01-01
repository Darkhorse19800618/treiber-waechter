using TreiberWaechter.Core;

namespace TreiberWaechter.App;

/// <summary>Verständliche deutsche Bezeichnungen (N10).</summary>
internal static class Texts
{
    /// <summary>Programmversion aus Directory.Build.props, z. B. 0.4.3.</summary>
    public static readonly string Version =
        (System.Reflection.Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "?").Split('+')[0];

    public static string ProductTitle => $"Treiber-Wächter {Version}";

    public static string State(DeviceState s) => s switch
    {
        DeviceState.Aktuell => "Aktuell",
        DeviceState.UpdateVerfuegbar => "Update verfügbar",
        DeviceState.Wartezeit => "Update in Wartezeit",
        DeviceState.FreigabeNoetig => "Wartet auf Freigabe",
        DeviceState.Problem => "Problem",
        DeviceState.KeinTreiber => "Kein Treiber",
        DeviceState.Ausgeschlossen => "Ausgeschlossen",
        DeviceState.Konflikt => "Konflikt, bitte entscheiden",
        DeviceState.BekanntesProblem => "Bekanntes Problem, bitte entscheiden",
        _ => s.ToString(),
    };

    public static string State(DeviceStatusDto d) =>
        d is { OfferIsBeta: true, State: DeviceState.FreigabeNoetig } ? "Beta verfügbar" : State(d.State);

    public static Color StateColor(DeviceState s) => s switch
    {
        DeviceState.UpdateVerfuegbar or DeviceState.FreigabeNoetig => Color.FromArgb(0, 90, 170),
        DeviceState.Problem or DeviceState.KeinTreiber => Color.FromArgb(180, 30, 30),
        DeviceState.Wartezeit => Color.FromArgb(120, 90, 0),
        DeviceState.Ausgeschlossen => Color.Gray,
        DeviceState.Konflikt or DeviceState.BekanntesProblem => Color.FromArgb(170, 80, 0),
        _ => SystemColors.WindowText,
    };

    /// <summary>Hinweis eines Geräts samt Warnungen vor bekannten Problemen (F19).</summary>
    public static string Note(DeviceStatusDto d) => string.Join(" ", new[]
    {
        d.OfferProblem is { } o ? $"⚠ Version {d.OfferVersion}: {o.Text}" : null,
        d.Note,
        d is { BetaAllowed: true, OfferIsBeta: false } ? "Beta-Treiber erlaubt." : null,
        d.InstalledProblem is { } i ? $"⚠ Installierte Version {d.Version}: {i.Text}" : null,
    }.Where(t => !string.IsNullOrEmpty(t)));

    public static string Kind(HistoryKind k) => k switch
    {
        HistoryKind.Gefunden => "Gefunden",
        HistoryKind.Installiert => "Installiert",
        HistoryKind.NeustartNoetig => "Neustart nötig",
        HistoryKind.Fehlgeschlagen => "Fehlgeschlagen",
        HistoryKind.Zurueckgesetzt => "Zurückgesetzt",
        HistoryKind.Abgelehnt => "Abgelehnt",
        HistoryKind.Zurueckgehalten => "Wartezeit",
        HistoryKind.Hinweis => "Hinweis",
        _ => k.ToString(),
    };

    public static string Mode(UpdateMode m) => m switch
    {
        UpdateMode.Automatisch => "Automatisch installieren",
        UpdateMode.NachFreigabe => "Nach Freigabe installieren",
        UpdateMode.NurMelden => "Nur melden",
        _ => m.ToString(),
    };

    /// <summary>Häufige Windows-Geräteklassen auf Deutsch.</summary>
    public static string DeviceClass(string cls) => cls switch
    {
        "Display" => "Grafik",
        "Net" => "Netzwerk",
        "MEDIA" or "Media" => "Audio und Video",
        "AudioEndpoint" => "Audio-Ein-/Ausgänge",
        "Printer" or "PrintQueue" => "Drucker",
        "Image" => "Scanner und Kameras",
        "Camera" => "Webcams",
        "HIDClass" => "Eingabegeräte",
        "Keyboard" => "Tastaturen",
        "Mouse" => "Mäuse",
        "XnaComposite" or "XboxComposite" => "Gamepads",
        "Bluetooth" => "Bluetooth",
        "USB" => "USB",
        "System" => "System und Chipsatz",
        "SCSIAdapter" or "HDC" => "Speicher-Controller",
        "DiskDrive" => "Laufwerke",
        "Monitor" => "Bildschirme",
        "Processor" => "Prozessoren",
        "Biometric" => "Biometrie",
        "SmartCardReader" => "Kartenleser",
        "" => "Sonstige",
        _ => cls,
    };

    public static string Date(DateTime? d) => d is null ? "" : Local(d.Value).ToString("dd.MM.yyyy");
    public static string DateTimeText(DateTime? d) => d is null ? "" : Local(d.Value).ToString("dd.MM.yyyy HH:mm");

    private static DateTime Local(DateTime d) => d.Kind == DateTimeKind.Utc ? d.ToLocalTime() : d;
}
