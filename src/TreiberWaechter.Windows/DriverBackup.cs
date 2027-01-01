using System.ComponentModel;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using TreiberWaechter.Core;

namespace TreiberWaechter.Windows;

/// <summary>
/// Sicherung vor jeder Installation (F07) und Rollback (F10):
/// Das komplette Treiberpaket aus dem Windows-Treiberspeicher wird kopiert, damit es
/// später erzwungen wieder installiert werden kann. Zusätzlich ein Wiederherstellungspunkt.
/// </summary>
public sealed partial class DriverBackup(string backupRoot, Action<string>? log = null) : IDriverBackup
{
    private const int InstallFlagForce = 0x1;

    public Task<BackupRecord?> BackupAsync(DeviceInfo device, CancellationToken ct) => Task.Run(() => Backup(device), ct);

    private BackupRecord? Backup(DeviceInfo device)
    {
        var driver = device.Driver;
        if (driver?.InfName is null) return null;

        var backupId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..24];
        string infPath;

        if (!driver.IsThirdParty)
        {
            // Mitgelieferter Windows-Treiber: liegt dauerhaft in %windir%\INF und muss nicht kopiert werden.
            infPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", driver.InfName);
            if (!File.Exists(infPath)) return null;
        }
        else
        {
            var target = Path.Combine(backupRoot, backupId);
            try
            {
                infPath = CopyFromDriverStore(driver.InfName, target) ?? ExportWithPnpUtil(driver.InfName, target)
                          ?? throw new IOException("Treiberpaket nicht gefunden.");
            }
            catch (Exception ex)
            {
                log?.Invoke($"Sicherung von {driver.InfName} fehlgeschlagen: {ex.Message}");
                TryDeleteDirectory(target);
                return null;
            }
        }

        return new BackupRecord
        {
            BackupId = backupId,
            InstanceId = device.InstanceId,
            DeviceName = device.Name,
            HardwareId = PickHardwareId(device),
            InfPath = infPath,
            Version = driver.Version,
            Date = driver.Date,
            CreatedAt = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// Für den Rollback wird die spezifischste Hardware-ID genommen, damit nur dieses Gerätemodell
    /// betroffen ist und nicht alle Geräte einer allgemeinen Klasse. Das ist die ID, über die der alte Treiber passte;
    /// das kann auch eine kompatible ID wie PCI\VEN_8086&amp;DEV_5916 sein, sonst ließe sich der alte Treiber nicht zurückholen.
    /// </summary>
    private static string PickHardwareId(DeviceInfo device)
    {
        var matched = device.Driver?.MatchedHardwareId;
        return matched is not null && device.Matches(matched)
            ? matched
            : device.HardwareIds[0];
    }

    private static string? CopyFromDriverStore(string oemInf, string target)
    {
        var storeInf = DriverStoreLocation(oemInf);
        if (storeInf is null || !File.Exists(storeInf)) return null;
        var sourceDir = Path.GetDirectoryName(storeInf)!;
        CopyDirectory(sourceDir, target);
        return Path.Combine(target, Path.GetFileName(storeInf));
    }

    private static string? ExportWithPnpUtil(string oemInf, string target)
    {
        Directory.CreateDirectory(target);
        var (exit, _) = Run("pnputil.exe", $"/export-driver {oemInf} \"{target}\"", TimeSpan.FromMinutes(5));
        if (exit != 0) return null;
        return Directory.EnumerateFiles(target, "*.inf", SearchOption.AllDirectories).FirstOrDefault();
    }

    public Task<(bool Ok, string Message)> RestoreAsync(BackupRecord backup, CancellationToken ct) => Task.Run(() =>
    {
        if (!File.Exists(backup.InfPath)) return (false, "Die Sicherungsdatei fehlt.");
        // Erzwingt den gesicherten Treiber, auch wenn Windows einen neueren für besser hält.
        if (UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, backup.HardwareId, backup.InfPath, InstallFlagForce, out var reboot))
            return (true, reboot ? "Zurückgesetzt, wirksam nach Neustart." : "Zurückgesetzt.");
        var error = Marshal.GetLastPInvokeError();
        return (false, new Win32Exception(error).Message + $" (0x{error:X8})");
    }, ct);

    public void TryRemovePackage(string infName)
    {
        if (!infName.StartsWith("oem", StringComparison.OrdinalIgnoreCase)) return;
        // Ohne /force: Windows lehnt ab, solange noch ein Gerät das Paket nutzt.
        var (exit, output) = Run("pnputil.exe", $"/delete-driver {infName}", TimeSpan.FromMinutes(2));
        log?.Invoke($"Treiberpaket {infName} entfernen: Code {exit}. {output.Trim()}");
    }

    public void Delete(BackupRecord backup)
    {
        var dir = Path.GetDirectoryName(backup.InfPath);
        if (dir is null) return;
        // Nur eigene Sicherungen löschen, nie etwas in %windir%.
        var root = Path.GetFullPath(backupRoot).TrimEnd('\\') + "\\";
        if (!Path.GetFullPath(dir).StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;
        var top = Path.Combine(backupRoot, backup.BackupId);
        TryDeleteDirectory(top);
    }

    /// <summary>Programm, das sich mit SrClient.Argument starten lässt. null = nur über WMI.</summary>
    public string? RestorePointHelper { get; init; }

    public Task<(bool Ok, string Message)> EnsureRestorePointAsync(string description, CancellationToken ct) => Task.Run(() =>
    {
        try
        {
            // Ein Punkt aus den letzten 24 Stunden genügt (z. B. vom letzten Treiber oder von Windows Update).
            var before = NewestRestorePoint();
            if (Recent() is { } existing) return (true, existing);

            var started = DateTime.Now;
            var problems = new List<string>();
            // Windows legt sonst höchstens alle 24 Stunden einen Punkt an und meldet trotzdem Erfolg.
            // Die Sperre ist nur für diese Aufrufe aufgehoben und wird danach wiederhergestellt.
            using (FrequencyOverride())
            {
                if (RestorePointHelper is { } helper)
                {
                    var (exit, output) = Run(helper, $"{SrClient.Argument} \"{description}\"", SrClient.MaxWait + TimeSpan.FromMinutes(5));
                    log?.Invoke($"Wiederherstellungspunkt, direkter Weg: Code {exit}. {output.Trim()}");
                    if (WaitForRecent(exit == 0 ? 10 : 0) is { } viaApi) return (true, viaApi);
                    problems.Add(exit == -1 ? "Das Anlegen hat zu lange gedauert." : SrClient.Describe(unchecked((uint)exit)));
                }

                try
                {
                    var code = CreateViaWmi(description);
                    log?.Invoke($"Wiederherstellungspunkt über WMI: Code {code}.");
                    // Der neue Punkt ist manchmal erst nach einigen Sekunden sichtbar.
                    if (WaitForRecent(code == 0 ? 60 : 0) is { } viaWmi) return (true, viaWmi);
                    problems.Add(code == 0 ? "Windows hat den Auftrag angenommen, aber keinen Wiederherstellungspunkt angelegt." : SrClient.Describe(code));
                }
                catch (COMException ex)
                {
                    log?.Invoke($"Wiederherstellungspunkt über WMI: {ex.Message}");
                    if (problems.Count == 0) problems.Add(ex.Message);
                }
            }

            var reason = RestorePointEvents.Since(started);
            if (reason is not null) problems.Add($"Windows-Protokoll: {reason}");
            problems.Add(before is { } b ? $"Der letzte vorhandene Punkt ist vom {b:dd.MM.yyyy HH:mm}." : "Es gibt bisher keinen Wiederherstellungspunkt.");
            if (reason is null) problems.Add("Bitte prüfen, ob der Computerschutz für Laufwerk C: eingeschaltet ist und genug Speicher hat.");
            return (false, string.Join(" ", problems.Where(p => p.Length > 0).Distinct()));
        }
        catch (ManagementException ex)
        {
            return (false, $"Systemwiederherstellung nicht verfügbar: {ex.Message}");
        }

        string? Recent() => NewestRestorePoint() is { } newest && newest > DateTime.Now.AddHours(-24)
            ? $"Wiederherstellungspunkt vom {newest:dd.MM.yyyy HH:mm}." : null;

        string? WaitForRecent(int seconds)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (true)
            {
                if (Recent() is { } found) return found;
                if (DateTime.UtcNow >= until) return null;
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(3));
                ct.ThrowIfCancellationRequested();
            }
        }
    }, ct);

    private static uint CreateViaWmi(string description)
    {
        using var restore = new ManagementClass(@"\\.\root\default", "SystemRestore", null);
        using var input = restore.GetMethodParameters("CreateRestorePoint");
        input["Description"] = description;
        input["RestorePointType"] = 10;  // DEVICE_DRIVER_INSTALL
        input["EventType"] = 100;        // BEGIN_SYSTEM_CHANGE
        using var output = restore.InvokeMethod("CreateRestorePoint", input, null);
        return Convert.ToUInt32(output?["ReturnValue"] ?? 1u);
    }

    internal static bool RestorePointExists(long sequence)
    {
        using var searcher = new ManagementObjectSearcher(@"\\.\root\default", $"SELECT SequenceNumber FROM SystemRestore WHERE SequenceNumber = {sequence}");
        using var found = searcher.Get();
        return found.Count > 0;
    }

    /// <summary>Setzt SystemRestorePointCreationFrequency kurz auf 0 und stellt den alten Zustand danach wieder her.</summary>
    private static IDisposable FrequencyOverride()
    {
        const string keyPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore";
        const string name = "SystemRestorePointCreationFrequency";
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(keyPath, writable: true);
            if (key is null) return new Restore(null);
            var old = key.GetValue(name);
            key.SetValue(name, 0, Microsoft.Win32.RegistryValueKind.DWord);
            return new Restore(() =>
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(keyPath, writable: true);
                if (k is null) return;
                if (old is null) k.DeleteValue(name, throwOnMissingValue: false);
                else k.SetValue(name, old, Microsoft.Win32.RegistryValueKind.DWord);
            });
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return new Restore(null);
        }
    }

    private sealed class Restore(Action? undo) : IDisposable
    {
        public void Dispose()
        {
            try { undo?.Invoke(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
    }

    private static DateTime? NewestRestorePoint()
    {
        using var searcher = new ManagementObjectSearcher(@"\\.\root\default", "SELECT CreationTime FROM SystemRestore");
        DateTime? newest = null;
        foreach (var mo in searcher.Get().Cast<ManagementObject>())
        {
            using (mo)
            {
                if (mo["CreationTime"] is not string s) continue;
                var t = ManagementDateTimeConverter.ToDateTime(s);
                if (newest is null || t > newest) newest = t;
            }
        }
        return newest;
    }

    private static string? DriverStoreLocation(string oemInf)
    {
        var buffer = new StringBuilder(1024);
        return SetupGetInfDriverStoreLocationW(oemInf, IntPtr.Zero, null, buffer, buffer.Capacity, out _)
            ? buffer.ToString()
            : null;
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)), overwrite: true);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static (int ExitCode, string Output) Run(string file, string arguments, TimeSpan timeout)
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(system, file), arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout))
        {
            process.Kill(entireProcessTree: true);
            return (-1, "Zeitüberschreitung");
        }
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    [LibraryImport("newdev.dll", EntryPoint = "UpdateDriverForPlugAndPlayDevicesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateDriverForPlugAndPlayDevicesW(
        IntPtr hwndParent, string hardwareId, string fullInfPath, int installFlags, [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupGetInfDriverStoreLocationW(
        string fileName, IntPtr alternatePlatformInfo, string? localeName, StringBuilder returnBuffer, int returnBufferSize, out int requiredSize);
}
