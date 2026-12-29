using Microsoft.Extensions.Time.Testing;
using TreiberWaechter.Core;

namespace TreiberWaechter.Core.Tests;

internal sealed class FakeInventory : IDeviceInventory
{
    public List<DeviceInfo> Devices { get; } = [];
    public Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DeviceInfo>>(Devices.ToList());
}

internal sealed class FakeSource(FakeInventory inventory) : IDriverSource
{
    public string Id => "wu";
    public string DisplayName => "Windows Update";
    public int Rank => 3;
    public List<DriverOffer> Offers { get; } = [];
    public List<DriverOffer> Installed { get; } = [];
    public InstallResult NextResult { get; set; } = InstallResult.Installiert;
    /// <summary>Problemcode, den das Gerät nach der Installation hat.</summary>
    public int ProblemAfterInstall { get; set; }
    public bool ThrowOnSearch { get; set; }
    /// <summary>Installation meldet Erfolg, ändert aber nichts am Gerät.</summary>
    public bool KeepOldDriver { get; set; }
    /// <summary>Fehlschlag gilt als endgültig (Paket enthält keinen Treiber für das Gerät).</summary>
    public bool NotApplicable { get; set; }
    /// <summary>Wie pnputil: ein Paket aktualisiert alle Geräte, für die es gilt.</summary>
    public bool UpdatesAllDevicesOfPackage { get; set; }

    public Task<IReadOnlyList<DriverOffer>> SearchAsync(IReadOnlyList<DeviceInfo> devices, CancellationToken ct) =>
        ThrowOnSearch ? throw new InvalidOperationException("Dienst nicht erreichbar") : Task.FromResult<IReadOnlyList<DriverOffer>>(Offers.ToList());

    public Task<InstallOutcome> InstallAsync(DriverOffer offer, CancellationToken ct)
    {
        Installed.Add(offer);
        if (NextResult != InstallResult.Fehlgeschlagen && !KeepOldDriver)
        {
            var ids = UpdatesAllDevicesOfPackage ? Offers.Where(o => o.OfferId == offer.OfferId).Select(o => o.HardwareId).ToList() : [offer.HardwareId];
            foreach (var id in ids)
            {
                var i = inventory.Devices.FindIndex(d => d.Matches(id));
                var d = inventory.Devices[i];
                inventory.Devices[i] = d with
                {
                    ProblemCode = ProblemAfterInstall,
                    Driver = new InstalledDriver { Version = offer.DriverVersion, Date = offer.DriverDate, IsSigned = true, InfName = "oem99.inf" },
                };
            }
        }
        return Task.FromResult(new InstallOutcome(NextResult, NextResult.ToString(), NotApplicable));
    }
}

internal sealed class FakeBackup(FakeInventory inventory) : IDriverBackup
{
    public bool RestorePointOk { get; set; } = true;
    public bool BackupOk { get; set; } = true;
    public int RestorePoints { get; private set; }
    public List<BackupRecord> Restored { get; } = [];
    public List<string> RemovedPackages { get; } = [];
    public List<BackupRecord> Deleted { get; } = [];
    private int _n;

    public Task<BackupRecord?> BackupAsync(DeviceInfo device, CancellationToken ct) => Task.FromResult(BackupOk
        ? new BackupRecord
        {
            BackupId = $"b{++_n}", InstanceId = device.InstanceId, DeviceName = device.Name, HardwareId = device.HardwareIds[0],
            InfPath = $"C:\\Sicherung\\{device.Driver!.InfName}", Version = device.Driver.Version, Date = device.Driver.Date,
            CreatedAt = DateTime.UtcNow.AddSeconds(_n),
        }
        : null);

    public Task<(bool Ok, string Message)> EnsureRestorePointAsync(string description, CancellationToken ct)
    {
        RestorePoints++;
        return Task.FromResult((RestorePointOk, RestorePointOk ? "ok" : "Computerschutz ist aus"));
    }

    public Task<(bool Ok, string Message)> RestoreAsync(BackupRecord backup, CancellationToken ct)
    {
        Restored.Add(backup);
        var i = inventory.Devices.FindIndex(d => d.InstanceId == backup.InstanceId);
        inventory.Devices[i] = inventory.Devices[i] with
        {
            ProblemCode = 0,
            Driver = new InstalledDriver { Version = backup.Version, Date = backup.Date, IsSigned = true, InfName = Path.GetFileName(backup.InfPath) },
        };
        return Task.FromResult((true, "ok"));
    }

    public void TryRemovePackage(string infName) => RemovedPackages.Add(infName);
    public void Delete(BackupRecord backup) => Deleted.Add(backup);
}

internal sealed class FakeConditions : ISystemConditions
{
    public SystemSnapshot Snapshot { get; set; } = new();
    public SystemSnapshot Read() => Snapshot;
}

public sealed class EngineTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Directory.CreateTempSubdirectory("tw-engine").FullName;
    private readonly FakeInventory _inventory = new();
    private readonly FakeSource _source;
    private readonly FakeBackup _backup;
    private readonly FakeConditions _conditions = new();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly JsonFileStore<Settings> _settings;
    private readonly JsonFileStore<EngineState> _state;
    private readonly HistoryStore _history;
    private readonly UpdateEngine _engine;

    public EngineTests()
    {
        _source = new FakeSource(_inventory);
        _backup = new FakeBackup(_inventory);
        _settings = new JsonFileStore<Settings>(Path.Combine(_dir, "einstellungen.json"), () => new Settings());
        _state = new JsonFileStore<EngineState>(Path.Combine(_dir, "zustand.json"), () => new EngineState());
        _history = new HistoryStore(Path.Combine(_dir, "verlauf.jsonl"));
        _engine = new UpdateEngine(_inventory, [_source], _backup, _conditions, _settings, _state, _history, _time, TimeSpan.Zero);
        // Die meisten Tests gehen von einem Treiber aus, der hier schon länger bekannt ist (Wartezeit vorbei).
        _state.Save(new EngineState { FirstSeenOffers = new() { ["wu:U1"] = Now.UtcDateTime.AddDays(-30) } });

        _inventory.Devices.Add(new DeviceInfo
        {
            InstanceId = "PCI\\GPU", Name = "Grafikkarte", DeviceClass = "Display", HardwareIds = ["HW_GPU"],
            Driver = new InstalledDriver { Version = "1.0.0.0", Date = new DateTime(2025, 1, 1), IsSigned = true, InfName = "oem3.inf" },
        });
        _source.Offers.Add(new DriverOffer
        {
            SourceId = "wu", OfferId = "U1", Title = "GPU - 2.0.0.0", HardwareId = "HW_GPU", DriverVersion = "2.0.0.0",
            DriverDate = new DateTime(2026, 10, 1), PublishedAt = new DateTime(2026, 11, 1),
        });
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private DeviceInfo Gpu => _inventory.Devices.Single(d => d.InstanceId == "PCI\\GPU");
    private IReadOnlyList<HistoryEntry> History => _history.ReadLatest(100);

    [Fact]
    public async Task Installs_with_backup_and_restore_point_and_logs_success()
    {
        var result = await _engine.RunCycleAsync(manual: false, CancellationToken.None);

        Assert.Single(_source.Installed);
        Assert.Equal(1, _backup.RestorePoints);
        Assert.Equal("2.0.0.0", Gpu.Driver!.Version);
        Assert.Contains(History, h => h.Kind == HistoryKind.Installiert && h.OldVersion == "1.0.0.0" && h.NewVersion == "2.0.0.0");
        var backup = Assert.Single(_state.Load().Backups);
        Assert.Equal("wu:U1", backup.ReplacedByOfferKey);
        Assert.Equal("oem99.inf", backup.ReplacedByInfName);
        Assert.Equal(Now.UtcDateTime, _state.Load().LastCheckUtc);
        Assert.Equal("1 installiert.", result);
    }

    [Fact]
    public async Task Second_cycle_finds_nothing_new()
    {
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Equal("Alle Treiber sind aktuell.", await _engine.RunCycleAsync(false, CancellationToken.None));
        Assert.Single(_source.Installed);
    }

    [Fact]
    public async Task No_restore_point_means_no_install()
    {
        _backup.RestorePointOk = false;
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Empty(_source.Installed);
        Assert.Contains(History, h => h.Kind == HistoryKind.Fehlgeschlagen && h.Message.Contains("Wiederherstellungspunkt"));
    }

    [Fact]
    public async Task Restore_point_can_be_made_optional()
    {
        _settings.Save(new Settings { RequireRestorePoint = false });
        _backup.RestorePointOk = false;
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Single(_source.Installed);
        Assert.Equal(0, _backup.RestorePoints);
    }

    [Fact]
    public async Task No_backup_means_no_install()
    {
        _backup.BackupOk = false;
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Empty(_source.Installed);
        Assert.Equal("1.0.0.0", Gpu.Driver!.Version);
    }

    [Fact]
    public async Task Broken_device_is_rolled_back_and_version_excluded()
    {
        _source.ProblemAfterInstall = 43;
        await _engine.RunCycleAsync(false, CancellationToken.None);

        Assert.Single(_backup.Restored);
        Assert.Equal("1.0.0.0", Gpu.Driver!.Version);
        Assert.Equal(0, Gpu.ProblemCode);
        Assert.Contains("oem99.inf", _backup.RemovedPackages);
        Assert.Contains(_settings.Load().Exclusions, e => e.OfferKey == "wu:U1");
        Assert.Contains(History, h => h.Kind == HistoryKind.Zurueckgesetzt);

        // Nicht erneut installieren.
        _source.ProblemAfterInstall = 0;
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Single(_source.Installed);
    }

    [Fact]
    public async Task Reboot_required_defers_verification_until_after_boot()
    {
        _source.NextResult = InstallResult.NeustartNoetig;
        var bootTime = Now.UtcDateTime.AddDays(-1);
        _engine.BootTimeUtc = () => bootTime;

        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Single(_state.Load().PendingVerifications);
        Assert.Contains(History, h => h.Kind == HistoryKind.NeustartNoetig);

        // Kein Neustart seitdem: nichts passiert, und es wird nicht erneut installiert.
        await _engine.VerifyPendingAsync(CancellationToken.None);
        Assert.Single(_state.Load().PendingVerifications);
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Single(_source.Installed);

        bootTime = Now.UtcDateTime.AddMinutes(5);
        await _engine.VerifyPendingAsync(CancellationToken.None);
        Assert.Empty(_state.Load().PendingVerifications);
        Assert.Contains(History, h => h.Kind == HistoryKind.Installiert);
    }

    [Fact]
    public async Task Gives_up_after_three_failures()
    {
        _source.NextResult = InstallResult.Fehlgeschlagen;
        for (var i = 0; i < 5; i++) await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Equal(UpdateEngine.MaxAttemptsPerOffer, _source.Installed.Count);
        Assert.Equal(UpdateEngine.MaxAttemptsPerOffer, _backup.Deleted.Count);
    }

    [Fact]
    public async Task One_package_for_many_devices_counts_failures_per_device()
    {
        for (var i = 1; i <= 5; i++)
        {
            _inventory.Devices.Add(new DeviceInfo
            {
                InstanceId = $"PCI\\CHIP{i}", Name = $"Chip {i}", DeviceClass = "System", HardwareIds = [$"HW_CHIP{i}"],
                Driver = new InstalledDriver { Version = "1.0.0.0", Date = new DateTime(2025, 1, 1), IsSigned = true, InfName = "oem5.inf" },
            });
            _source.Offers.Add(new DriverOffer
            {
                SourceId = "wu", OfferId = "U1", Title = "Chipsatz", HardwareId = $"HW_CHIP{i}", DriverVersion = "2.0.0.0",
                DriverDate = new DateTime(2026, 10, 1), PublishedAt = new DateTime(2026, 11, 1),
            });
        }
        _source.NextResult = InstallResult.Fehlgeschlagen;
        Assert.Equal("6 fehlgeschlagen.", await _engine.RunCycleAsync(false, CancellationToken.None));
        Assert.Equal(6, _source.Installed.Count);
    }

    [Fact]
    public async Task Second_device_of_same_package_counts_as_installed()
    {
        _inventory.Devices.Add(new DeviceInfo
        {
            InstanceId = "PCI\\GPU2", Name = "Zweite Grafik", DeviceClass = "Display", HardwareIds = ["HW_GPU2"],
            Driver = new InstalledDriver { Version = "1.0.0.0", Date = new DateTime(2025, 1, 1), IsSigned = true, InfName = "oem3.inf" },
        });
        _source.Offers.Add(_source.Offers[0] with { HardwareId = "HW_GPU2" });
        _source.UpdatesAllDevicesOfPackage = true;
        Assert.Equal("2 installiert.", await _engine.RunCycleAsync(false, CancellationToken.None));
        Assert.Single(_source.Installed);
        Assert.Contains(History, h => h.Kind == HistoryKind.Installiert && h.Message.Contains("Zusammen mit"));
    }

    [Fact]
    public async Task Version_rejected_by_windows_is_not_retried_from_another_source()
    {
        _source.NextResult = InstallResult.Fehlgeschlagen;
        _source.NotApplicable = true;
        var result = await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Contains("braucht Windows nicht", result);
        Assert.DoesNotContain(History, h => h.Kind == HistoryKind.Fehlgeschlagen);
        // Dieselbe Version aus einem zweiten Paket, und eine ältere: beide nicht mehr versuchen.
        _source.Offers.Add(_source.Offers[0] with { OfferId = "U2" });
        _source.Offers.Add(_source.Offers[0] with { OfferId = "U3", DriverVersion = "1.5.0.0" });
        _engine.Approve("wu:U2");
        _engine.Approve("wu:U3");
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Single(_source.Installed);
    }

    [Fact]
    public async Task Package_without_driver_for_device_is_not_retried_and_not_offered()
    {
        _source.NextResult = InstallResult.Fehlgeschlagen;
        _source.NotApplicable = true;
        await _engine.RunCycleAsync(false, CancellationToken.None);
        _engine.Approve("wu:U1");
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Single(_source.Installed);
        var dto = _engine.Status.Devices.Single(d => d.InstanceId == "PCI\\GPU");
        Assert.Null(dto.OfferKey);
        Assert.Contains("nicht erneut versucht", dto.Note);
    }

    [Fact]
    public async Task Fresh_driver_waits_and_is_announced_once()
    {
        _source.Offers[0] = _source.Offers[0] with { PublishedAt = Now.UtcDateTime.AddDays(-2) };
        await _engine.RunCycleAsync(false, CancellationToken.None);
        await _engine.RunCycleAsync(false, CancellationToken.None);

        Assert.Empty(_source.Installed);
        Assert.Single(History, h => h.Kind == HistoryKind.Zurueckgehalten);
        Assert.Equal(DeviceState.Wartezeit, _engine.Status.Devices.Single().State);

        _time.Advance(TimeSpan.FromDays(6));
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Single(_source.Installed);
    }

    [Fact]
    public async Task Old_driver_found_for_the_first_time_waits_seven_days_but_can_be_approved()
    {
        _state.Save(new EngineState());
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Empty(_source.Installed);
        Assert.Equal(DeviceState.Wartezeit, _engine.Status.Devices.Single().State);

        _time.Advance(TimeSpan.FromDays(6));
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Empty(_source.Installed);

        _engine.Approve("wu:U1");
        await _engine.RunCycleAsync(true, CancellationToken.None);
        Assert.Single(_source.Installed);
    }

    [Fact]
    public async Task Old_driver_installs_automatically_seven_days_after_first_sighting()
    {
        _state.Save(new EngineState());
        await _engine.RunCycleAsync(false, CancellationToken.None);
        _time.Advance(TimeSpan.FromDays(7).Add(TimeSpan.FromMinutes(1)));
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Single(_source.Installed);
    }

    [Fact]
    public async Task Approved_install_on_battery_shows_reason_and_resumes()
    {
        _state.Save(new EngineState());
        _engine.Approve("wu:U1");
        _conditions.Snapshot = new SystemSnapshot { OnBattery = true, BatteryPercent = 22 };
        await _engine.RunCycleAsync(true, CancellationToken.None);

        Assert.Empty(_source.Installed);
        Assert.True(_engine.InstallsDeferred);
        Assert.False(_engine.CanInstallNow());
        Assert.Equal("Akkubetrieb mit weniger als 25 % Akku.", _engine.Status.InstallWaitReason);
        Assert.Contains("Akkubetrieb", _engine.Status.Devices.Single().Note);

        _conditions.Snapshot = new SystemSnapshot();
        Assert.True(_engine.CanInstallNow());
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Single(_source.Installed);
        Assert.False(_engine.InstallsDeferred);
    }

    [Fact]
    public async Task Last_run_reports_summary_and_installed_driver()
    {
        await _engine.RunCycleAsync(true, CancellationToken.None);
        var run = _engine.Status.LastRun!;
        Assert.True(run.Manual);
        Assert.Contains("1 installiert", run.Summary);
        Assert.Contains(run.Items, i => i.Kind == HistoryKind.Installiert && i.DeviceName == "Grafikkarte");

        await _engine.RunCycleAsync(true, CancellationToken.None);
        Assert.Equal("Alle Treiber sind aktuell.", _engine.Status.LastRun!.Summary);
        Assert.Empty(_engine.Status.LastRun!.Items);
    }

    [Fact]
    public async Task Approval_mode_waits_for_click()
    {
        _settings.Save(new Settings { Mode = UpdateMode.NachFreigabe });
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Empty(_source.Installed);
        Assert.Equal(DeviceState.FreigabeNoetig, _engine.Status.Devices.Single().State);

        _engine.Approve("wu:U1");
        await _engine.RunCycleAsync(true, CancellationToken.None);
        Assert.Single(_source.Installed);
        Assert.Empty(_state.Load().ApprovedOffers);
    }

    [Fact]
    public async Task Gaming_postpones_install_but_not_search()
    {
        _conditions.Snapshot = new SystemSnapshot { UserBusy = true };
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Empty(_source.Installed);
        Assert.NotNull(_state.Load().LastCheckUtc);
    }

    [Fact]
    public async Task Offline_does_not_count_as_checked()
    {
        _conditions.Snapshot = new SystemSnapshot { IsOnline = false };
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Null(_state.Load().LastCheckUtc);
        Assert.True(_engine.IsCheckDue());
    }

    [Fact]
    public async Task Failing_source_is_logged_not_fatal()
    {
        _source.ThrowOnSearch = true;
        var result = await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Equal("Alle Treiber sind aktuell.", result);
        Assert.Contains(History, h => h.Kind == HistoryKind.Hinweis && h.Message.Contains("nicht möglich"));
    }

    [Fact]
    public async Task Manual_rollback_restores_and_excludes()
    {
        await _engine.RunCycleAsync(false, CancellationToken.None);
        var backup = _state.Load().Backups.Single();

        var (ok, _) = await _engine.RollbackAsync(backup.BackupId, CancellationToken.None);

        Assert.True(ok);
        Assert.Equal("1.0.0.0", Gpu.Driver!.Version);
        Assert.Contains(_settings.Load().Exclusions, e => e.OfferKey == "wu:U1");
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Single(_source.Installed);
    }

    [Fact]
    public async Task Excluded_device_is_left_alone()
    {
        await _engine.RefreshDevicesAsync(CancellationToken.None);
        _engine.Exclude("PCI\\GPU", null);
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Empty(_source.Installed);
        Assert.Equal(DeviceState.Ausgeschlossen, _engine.Status.Devices.Single().State);

        _engine.RemoveExclusion("PCI\\GPU", null);
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Single(_source.Installed);
    }

    [Fact]
    public async Task Keeps_only_three_backups_per_device()
    {
        _settings.Save(new Settings { WaitDays = 0 });
        for (var i = 2; i <= 6; i++)
        {
            _source.Offers.Clear();
            _source.Offers.Add(new DriverOffer
            {
                SourceId = "wu", OfferId = $"U{i}", Title = $"GPU {i}", HardwareId = "HW_GPU", DriverVersion = $"{i}.0.0.0",
                DriverDate = new DateTime(2026, 1, i), PublishedAt = new DateTime(2026, 1, i),
            });
            await _engine.RunCycleAsync(false, CancellationToken.None);
        }
        Assert.Equal(5, _source.Installed.Count);
        Assert.Equal(UpdateEngine.BackupsKeptPerDevice, _state.Load().Backups.Count);
        Assert.Equal(2, _backup.Deleted.Count);
    }

    [Fact]
    public async Task Unchanged_driver_after_install_is_not_retried()
    {
        _source.KeepOldDriver = true;
        await _engine.RunCycleAsync(false, CancellationToken.None);
        await _engine.RunCycleAsync(false, CancellationToken.None);
        Assert.Single(_source.Installed);
        Assert.Contains(History, h => h.Kind == HistoryKind.Fehlgeschlagen && h.Message.Contains("bisherigen behalten"));
        Assert.DoesNotContain(History, h => h.Kind == HistoryKind.Installiert);
    }
}
