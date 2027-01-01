using TreiberWaechter.Core;

namespace TreiberWaechter.Windows;

/// <summary>Gemeinsame Schritte für Pakete der PC-Hersteller (Lenovo, Dell, HP, ASUS): Signatur prüfen und nur die INF installieren.</summary>
internal static class OemInstall
{
    private const int ErrorSuccessRebootRequired = 3010;
    private const int ErrorNoMoreItems = 259;

    /// <summary>Signaturprüfung mit Windows (Get-AuthenticodeSignature). Liefert den Antragsteller des Zertifikats oder null.</summary>
    public static string? AuthenticodeSigner(string file)
    {
        var ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var script = $"$s = Get-AuthenticodeSignature -LiteralPath '{file.Replace("'", "''")}'; if ($s.Status -eq 'Valid') {{ $s.SignerCertificate.Subject }}";
        var (code, output) = DriverBackup.Run(ps, $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{script.Replace("\"", "\\\"")}\"", TimeSpan.FromMinutes(2));
        var subject = output.Trim();
        return code == 0 && subject.Length > 0 ? subject : null;
    }

    /// <summary>Prüft, ob die Datei gültig von der genannten Firma signiert ist (O= im Zertifikat). null = in Ordnung, sonst der Grund.</summary>
    public static string? CheckSigner(string file, params string[] organizations)
    {
        if (AuthenticodeSigner(file) is not { } signer)
            return "Das Paket hat keine gültige Signatur. Es wurde nicht geöffnet.";
        var org = signer.Split(',').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("O=", StringComparison.OrdinalIgnoreCase))?[2..].Trim('"', ' ');
        return org is not null && organizations.Any(o => org.Equals(o, StringComparison.OrdinalIgnoreCase))
            ? null
            : $"Das Paket ist nicht vom Hersteller signiert ({signer}). Es wurde nicht geöffnet.";
    }

    /// <summary>
    /// Manche Herstellerpakete enthalten statt INF-Dateien nur das Installationsprogramm des Chipherstellers.
    /// Bekannte, nur entpackende Aufrufe werden dann ausgeführt: Intel SetupChipset.exe „-s -extract“ (Intel-signiert).
    /// </summary>
    public static void ExpandInnerPackages(string extractDir, Action<string>? log)
    {
        if (Directory.EnumerateFiles(extractDir, "*.inf", SearchOption.AllDirectories).Any()) return;
        foreach (var setup in Directory.EnumerateFiles(extractDir, "SetupChipset.exe", SearchOption.AllDirectories).Take(1))
        {
            if (CheckSigner(setup, "Intel Corporation") is { } bad) { log?.Invoke($"SetupChipset.exe nicht entpackt: {bad}"); return; }
            var target = Path.Combine(extractDir, "_intel");
            var (code, text) = DriverBackup.Run(setup, $"-s -extract \"{target}\"", TimeSpan.FromMinutes(3));
            log?.Invoke($"Intel SetupChipset entpackt (Code {code}). {text.Trim()}");
        }
    }

    /// <summary>Installiert per pnputil alle entpackten INF-Dateien, in denen die Hardware-ID des Geräts steht.</summary>
    public static InstallOutcome InstallInfs(string extractDir, string hardwareId, string vendor, Action<string>? log)
    {
        var all = Directory.EnumerateFiles(extractDir, "*.inf", SearchOption.AllDirectories).ToList();
        if (all.Count == 0)
            return new(InstallResult.Fehlgeschlagen, $"Das {vendor}-Paket enthält nur ein Installationsprogramm und keine Treiberdateien; es wird nicht ausgeführt.", NotApplicable: true);
        // INF-Dateien nennen oft nur den Chip (VEN&DEV) ohne SUBSYS oder REV; dann die kürzere Kennung suchen.
        var infs = new List<string>();
        foreach (var id in ShorterIds(hardwareId))
        {
            infs = all.Where(f => InfMentions(f, id)).ToList();
            if (infs.Count > 0) break;
        }
        if (infs.Count == 0)
            return new(InstallResult.Fehlgeschlagen, $"Im {vendor}-Paket steht keine INF-Datei für dieses Gerät.", NotApplicable: true);

        if (BlocklistStore.Check(infs, log) is { } blocked)
            return InstallOutcome.Reject(blocked);

        var reboot = false;
        var installed = false;
        var last = 0;
        foreach (var inf in infs)
        {
            // pnputil installiert nur gültig signierte Treiber und nur auf passende Geräte.
            var (exit, output) = DriverBackup.Run("pnputil.exe", $"/add-driver \"{inf}\" /install", TimeSpan.FromMinutes(15));
            log?.Invoke($"pnputil Code {exit} für {Path.GetFileName(inf)}: {output.Trim()}");
            last = exit;
            if (exit == 0) installed = true;
            if (exit == ErrorSuccessRebootRequired) { installed = true; reboot = true; }
        }
        if (reboot) return new(InstallResult.NeustartNoetig, "Neustart nötig.");
        if (installed) return new(InstallResult.Installiert, "Installiert.");
        // 259: Treiber liegt jetzt im Treiberspeicher, aber Windows stuft den installierten als besser ein
        // (genauere Kennung oder neueres Datum). Ein neuer Versuch ändert daran nichts.
        return last == ErrorNoMoreItems
            ? new(InstallResult.Fehlgeschlagen, "Windows behält den installierten Treiber, weil er nach Windows-Rangfolge besser passt (genauere Kennung oder neueres Datum).", NotApplicable: true)
            : PnpUtilFailure(last);
    }

    /// <summary>Übersetzt den Fehlercode von pnputil. Lehnt Windows die Signatur ab, gilt das Paket als abgelehnt (N01).</summary>
    public static InstallOutcome PnpUtilFailure(int code) => DriverSignatureErrors.IsSignatureError(code)
        ? InstallOutcome.Reject($"Windows erkennt die digitale Signatur des Treibers nicht an (Code 0x{code:X8}).")
        : new(InstallResult.Fehlgeschlagen, $"Windows konnte den Treiber nicht einrichten (pnputil-Code {code}).");

    /// <summary>PCI\VEN_1&amp;DEV_2&amp;SUBSYS_3&amp;REV_4, dann ohne REV, dann ohne SUBSYS.</summary>
    internal static IEnumerable<string> ShorterIds(string hardwareId)
    {
        yield return hardwareId;
        var parts = hardwareId.Split('&');
        for (var n = parts.Length - 1; n >= 2; n--)
        {
            var shorter = string.Join('&', parts[..n]);
            if (parts[n].StartsWith("REV_", StringComparison.OrdinalIgnoreCase) || parts[n].StartsWith("SUBSYS_", StringComparison.OrdinalIgnoreCase))
                yield return shorter;
            else break;
        }
    }

    private static bool InfMentions(string inf, string hardwareId)
    {
        try
        {
            var bytes = File.ReadAllBytes(inf);
            var text = bytes.Length > 1 && bytes[0] == 0xFF && bytes[1] == 0xFE
                ? System.Text.Encoding.Unicode.GetString(bytes) : System.Text.Encoding.Latin1.GetString(bytes);
            return text.Contains(hardwareId, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { return false; }
    }

    public static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public static bool EnoughSpace(string root, long bytes)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).AvailableFreeSpace > bytes; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return true; }
    }
}
