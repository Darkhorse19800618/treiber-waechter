namespace TreiberWaechter.Core;

/// <summary>Verständliche Texte zu den Windows-Problemcodes von Geräten (Geräte-Manager, ConfigManagerErrorCode).</summary>
public static class ProblemCodes
{
    public static string Describe(int code) => code switch
    {
        1 => "Windows meldet Code 1: Das Gerät ist nicht richtig eingerichtet.",
        3 => "Windows meldet Code 3: Der Treiber ist beschädigt, oder es fehlt Arbeitsspeicher.",
        10 => "Windows meldet Code 10: Das Gerät kann nicht starten. Oft hilft ein BIOS-Update vom PC-Hersteller.",
        12 => "Windows meldet Code 12: Das Gerät findet keine freien Ressourcen.",
        14 => "Windows meldet Code 14: Das Gerät braucht einen Neustart.",
        18 => "Windows meldet Code 18: Der Treiber muss neu installiert werden.",
        19 => "Windows meldet Code 19: Die Geräteeinstellungen in der Registrierung sind beschädigt.",
        21 or 47 => $"Windows meldet Code {code}: Das Gerät wird gerade entfernt oder ist zum sicheren Entfernen vorbereitet.",
        22 => "Windows meldet Code 22: Das Gerät ist deaktiviert (im Geräte-Manager wieder aktivieren).",
        24 => "Windows meldet Code 24: Das Gerät fehlt oder ist nicht richtig angeschlossen.",
        28 => "Windows meldet Code 28: Für das Gerät ist kein Treiber installiert.",
        29 => "Windows meldet Code 29: Das Gerät ist in der Firmware (BIOS/UEFI) ausgeschaltet.",
        31 => "Windows meldet Code 31: Der Treiber lässt sich nicht laden.",
        32 => "Windows meldet Code 32: Der Treiberdienst ist deaktiviert.",
        37 or 39 => $"Windows meldet Code {code}: Der Treiber ist beschädigt oder fehlt.",
        43 => "Windows meldet Code 43: Das Gerät hat einen Fehler gemeldet und wurde angehalten.",
        45 => "Windows meldet Code 45: Das Gerät ist zurzeit nicht angeschlossen.",
        52 => "Windows meldet Code 52: Die Signatur des Treibers ist ungültig.",
        _ => $"Windows meldet Problemcode {code} (Details im Geräte-Manager).",
    };
}
