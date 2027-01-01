namespace TreiberWaechter.Core;

/// <summary>Liest alle vorhandenen Geräte samt installiertem Treiber (F01, F02).</summary>
public interface IDeviceInventory
{
    Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct);
}

/// <summary>Eine freigegebene Treiberquelle aus Abschnitt 6 des Lastenhefts.</summary>
public interface IDriverSource
{
    string Id { get; }
    string DisplayName { get; }
    /// <summary>1 = höchster Rang.</summary>
    int Rank { get; }
    /// <summary>Katalog des PC-Herstellers für genau dieses Modell (Lenovo, Dell, HP, ASUS).</summary>
    bool IsPcManufacturer => false;
    Task<IReadOnlyList<DriverOffer>> SearchAsync(IReadOnlyList<DeviceInfo> devices, CancellationToken ct);
    /// <summary>Lädt, prüft und installiert ein Angebot (F05, F06, F08).</summary>
    Task<InstallOutcome> InstallAsync(DriverOffer offer, CancellationToken ct);
}

/// <summary>Sicherung und Wiederherstellung (F07, F10).</summary>
public interface IDriverBackup
{
    /// <summary>Sichert das aktuell installierte Treiberpaket eines Geräts. null = nicht möglich.</summary>
    Task<BackupRecord?> BackupAsync(DeviceInfo device, CancellationToken ct);
    Task<(bool Ok, string Message)> EnsureRestorePointAsync(string description, CancellationToken ct);
    /// <summary>Installiert den gesicherten Treiber erzwungen wieder.</summary>
    Task<(bool Ok, string Message)> RestoreAsync(BackupRecord backup, CancellationToken ct);
    /// <summary>Entfernt ein Treiberpaket aus dem Treiberspeicher, sofern kein Gerät es mehr nutzt.</summary>
    void TryRemovePackage(string infName);
    void Delete(BackupRecord backup);
}

public interface ISystemConditions
{
    SystemSnapshot Read();
}

/// <summary>Einfacher JSON-Dateispeicher mit atomarem Schreiben.</summary>
public sealed class JsonFileStore<T>(string path, Func<T> createDefault) where T : class
{
    private readonly Lock _gate = new();
    private T? _cached;

    public string Path => path;

    public T Load()
    {
        lock (_gate)
        {
            return _cached ??= AtomicFile.ReadJson<T>(path) ?? createDefault();
        }
    }

    public void Save(T value)
    {
        lock (_gate)
        {
            AtomicFile.WriteJson(path, value);
            _cached = value;
        }
    }

    public T Update(Func<T, T> change)
    {
        lock (_gate)
        {
            var next = change(Load());
            Save(next);
            return next;
        }
    }
}
