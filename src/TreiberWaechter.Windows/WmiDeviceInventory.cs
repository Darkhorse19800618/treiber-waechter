using System.Management;
using TreiberWaechter.Core;

namespace TreiberWaechter.Windows;

/// <summary>
/// Liest Geräte und Treiber über WMI (Win32_PnPEntity und Win32_PnPSignedDriver).
/// Erfasst auch Geräte ohne Treiber und angeschlossene Peripherie (USB, Bluetooth, Drucker).
/// </summary>
public sealed class WmiDeviceInventory : IDeviceInventory
{
    // Rein virtuelle Geräte, für die es keine Herstellertreiber gibt.
    private static readonly string[] IgnoredPrefixes = ["ROOT\\", "SWD\\", "HTREE\\", "STORAGE\\VOLUME", "ACPI_HAL\\", "UMB\\"];
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "SoftwareDevice", "SoftwareComponent", "Volume", "VolumeSnapshot", "LegacyDriver", "Computer",
    };

    /// <summary>Nur für Tests: auch virtuelle Geräte (ROOT\…) liefern.</summary>
    public bool IncludeVirtual { get; init; }

    public Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct) =>
        Task.Run<IReadOnlyList<DeviceInfo>>(() => Read(ct), ct);

    private List<DeviceInfo> Read(CancellationToken ct)
    {
        var drivers = new Dictionary<string, InstalledDriver>(StringComparer.OrdinalIgnoreCase);
        using (var searcher = new ManagementObjectSearcher(
                   "SELECT DeviceID, DriverVersion, DriverDate, DriverProviderName, InfName, IsSigned, HardWareID FROM Win32_PnPSignedDriver"))
        {
            foreach (var mo in searcher.Get().Cast<ManagementObject>())
            {
                using (mo)
                {
                    var id = mo["DeviceID"] as string;
                    var inf = mo["InfName"] as string;
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(inf)) continue;
                    drivers[id] = new InstalledDriver
                    {
                        // WMI hinkt nach einer Installation manchmal hinterher; cfgmgr32 zeigt den Stand sofort.
                        Version = DeviceProperties.DriverVersion(id) ?? mo["DriverVersion"] as string,
                        Date = DeviceProperties.DriverDate(id) ?? ParseCimDate(mo["DriverDate"] as string),
                        Provider = mo["DriverProviderName"] as string,
                        InfName = DeviceProperties.DriverInf(id) ?? inf,
                        IsSigned = mo["IsSigned"] as bool? ?? false,
                        // WMI meldet hier nicht immer die zugeordnete ID; cfgmgr32 ist maßgeblich.
                        MatchedHardwareId = DeviceProperties.MatchingId(id) ?? mo["HardWareID"] as string,
                    };
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        var result = new List<DeviceInfo>();
        using var entities = new ManagementObjectSearcher(
            "SELECT DeviceID, Name, PNPClass, Manufacturer, HardwareID, CompatibleID, ConfigManagerErrorCode, Present FROM Win32_PnPEntity");
        foreach (var mo in entities.Get().Cast<ManagementObject>())
        {
            using (mo)
            {
                var id = mo["DeviceID"] as string;
                if (string.IsNullOrEmpty(id)) continue;
                if (mo["Present"] is false) continue;
                if (!IncludeVirtual && IgnoredPrefixes.Any(p => id.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
                var cls = mo["PNPClass"] as string ?? "";
                if (IgnoredClasses.Contains(cls)) continue;

                var hardwareIds = mo["HardwareID"] as string[] ?? [];
                if (hardwareIds.Length == 0) continue; // Ohne Hardware-ID lässt sich kein Treiber zuordnen.

                // Manche Treiber fehlen in der WMI-Liste. Ohne diesen zweiten Blick gälte das Gerät als treiberlos,
                // und ein Update würde ohne Sicherung des bisherigen Treibers installiert.
                var driver = drivers.GetValueOrDefault(id) ?? FromDevice(id);
                result.Add(new DeviceInfo
                {
                    InstanceId = id,
                    Name = (mo["Name"] as string)?.Trim() is { Length: > 0 } n ? n : id,
                    DeviceClass = cls,
                    Manufacturer = mo["Manufacturer"] as string,
                    HardwareIds = hardwareIds,
                    CompatibleIds = mo["CompatibleID"] as string[] ?? [],
                    ProblemCode = Convert.ToInt32(mo["ConfigManagerErrorCode"] ?? 0),
                    Driver = driver,
                });
            }
        }
        result.AddRange(PrinterInventory.Read());
        return result;
    }

    private static InstalledDriver? FromDevice(string id) => DeviceProperties.DriverInf(id) is not { } inf ? null : new InstalledDriver
    {
        Version = DeviceProperties.DriverVersion(id),
        Date = DeviceProperties.DriverDate(id),
        InfName = inf,
        IsSigned = InfSignature.IsSigned(inf),
        MatchedHardwareId = DeviceProperties.MatchingId(id),
    };

    private static DateTime? ParseCimDate(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        try
        {
            var date = ManagementDateTimeConverter.ToDateTime(value).Date;
            return date.Year < 1990 ? null : date;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}

/// <summary>Hersteller und Modell des PCs (für die Treiberkataloge von Lenovo, Dell, HP und ASUS).</summary>
public sealed record SystemModel(string? Manufacturer, string? Model, string? ProductName, string? ProductVersion, string? Sku, string? BaseBoard)
{
    public static SystemModel Read()
    {
        string? Get(string cls, string prop)
        {
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher($"SELECT {prop} FROM {cls}");
                foreach (var mo in searcher.Get().Cast<System.Management.ManagementObject>())
                    using (mo) return (mo[prop] as string)?.Trim();
            }
            catch (System.Management.ManagementException) { }
            return null;
        }
        return new SystemModel(Get("Win32_ComputerSystem", "Manufacturer"), Get("Win32_ComputerSystem", "Model"),
            Get("Win32_ComputerSystemProduct", "Name"), Get("Win32_ComputerSystemProduct", "Version"),
            Get("Win32_ComputerSystem", "SystemSKUNumber"), Get("Win32_BaseBoard", "Product"));
    }
}
