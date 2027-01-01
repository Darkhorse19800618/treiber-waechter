namespace TreiberWaechter.Core;

/// <summary>Fehlercodes, mit denen Windows einen Treiber wegen seiner digitalen Signatur ablehnt.</summary>
public static class DriverSignatureErrors
{
    public static bool IsSignatureError(int code) => (uint)code switch
    {
        // TRUST_E_… und CERT_E_…: keine, ungültige oder nicht vertrauenswürdige Signatur, Datei verändert.
        >= 0x800B0000 and <= 0x800B0FFF or 0x80096010 => true,
        // SPAPI: kein Katalog, Signatur nicht prüfbar, Herausgeber nicht vertrauenswürdig, Datei passt nicht zum Katalog.
        0x800F022F or 0xE000022F or 0x800F0242 or 0xE0000242 or 0x800F0243 or 0xE0000243 or 0x800F0247 or 0xE0000247 or 0x800F024B or 0xE000024B => true,
        _ => false,
    };
}
