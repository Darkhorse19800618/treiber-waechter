using System.Globalization;
using Microsoft.Win32;
using TreiberWaechter.Core;

namespace TreiberWaechter.Windows;

/// <summary>Liest Netzwerkdrucker und ihre Treiber aus der Druckerliste von Windows.</summary>
internal static class PrinterInventory
{
    private const string Drivers = @"SYSTEM\CurrentControlSet\Control\Print\Environments\{0}\Drivers";

    public static List<DeviceInfo> Read()
    {
        var result = new List<DeviceInfo>();
        // Direkt aus der Registrierung: sofort da, auch wenn ein Drucker aus ist oder der Druckdienst hängt.
        using var printers = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Print\Printers");
        var monitors = PortMonitors();
        foreach (var name in printers?.GetSubKeyNames() ?? [])
        {
            using var key = printers!.OpenSubKey(name);
            var driver = key?.GetValue("Printer Driver") as string;
            var port = key?.GetValue("Port") as string;
            if (!NetworkPrinters.IsNetworkPrinter(port, monitors.GetValueOrDefault(port ?? ""), driver)) continue;
            var (installed, manufacturer) = Driver(driver);
            result.Add(new DeviceInfo
            {
                InstanceId = $@"DRUCKER\{name}", Name = key?.GetValue("Name") as string ?? name, DeviceClass = "Printer",
                Manufacturer = manufacturer, Driver = installed, DisplayOnly = true,
            });
        }
        return result;
    }

    /// <summary>Welcher Anschlussdienst gehört zu welchem Anschluss? Nicht jeder Dienst trägt seine Anschlüsse hier ein.</summary>
    private static Dictionary<string, string> PortMonitors()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var monitors = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Print\Monitors");
        foreach (var monitor in monitors?.GetSubKeyNames() ?? [])
        {
            using var ports = monitors!.OpenSubKey($@"{monitor}\Ports");
            foreach (var port in ports?.GetSubKeyNames() ?? []) result[port] = monitor;
        }
        return result;
    }

    private static (InstalledDriver? Driver, string? Manufacturer) Driver(string? name)
    {
        if (string.IsNullOrEmpty(name)) return (null, null);
        foreach (var environment in new[] { "Windows x64", "Windows ARM64" })
        foreach (var version in new[] { "Version-4", "Version-3" })
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{string.Format(CultureInfo.InvariantCulture, Drivers, environment)}\{version}\{name}");
            if (key is null) continue;
            var inf = key.GetValue("InfPath") as string;
            var manufacturer = key.GetValue("Manufacturer") as string;
            return (new InstalledDriver
            {
                Version = NetworkPrinters.CleanVersion(key.GetValue("DriverVersion") as string),
                Date = DateTime.TryParseExact(key.GetValue("DriverDate") as string, "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year >= 1990 ? d : null,
                Provider = key.GetValue("Provider") as string ?? manufacturer,
                InfName = inf is null ? null : Path.GetFileName(inf),
                IsSigned = inf is not null && InfSignature.IsSigned(inf),
            }, manufacturer);
        }
        return (null, null);
    }
}
