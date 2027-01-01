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

    /// <summary>Was während der Suche nebenher passiert.</summary>
    public Action? OnSearch { get; set; }

    public Task<IReadOnlyList<DriverOffer>> SearchAsync(IReadOnlyList<DeviceInfo> devices, CancellationToken ct)
    {
        OnSearch?.Invoke();
        return ThrowOnSearch ? throw new InvalidOperationException("Dienst nicht erreichbar") : Task.FromResult<IReadOnlyList<DriverOffer>>(Offers.ToList());
    }

    public bool IsPcManufacturer => false;
    /// <summary>Was während der Installation passiert (z. B. Stromausfall).</summary>
    public Action? OnInstall { get; set; }
    public bool Rejected { get; set; }

    public Task<InstallOutcome> InstallAsync(DriverOffer offer, CancellationToken ct)
    {
        Installed.Add(offer);
        OnInstall?.Invoke();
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
        return Task.FromResult(new InstallOutcome(NextResult, NextResult.ToString(), NotApplicable, Rejected));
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

    private sealed class PcSource(params DriverOffer[] offers) : IDriverSource
    {
        public string Id => "lenovo";
        public string DisplayName => "Lenovo";
        public int Rank => 1;
        public bool IsPcManufacturer => true;
        public Task<IReadOnlyList<DriverOffer>> SearchAsync(IReadOnlyList<DeviceInfo> devices, CancellationToken ct) => Task.FromResult<IReadOnlyList<DriverOffer>>(offers);
        public Task<InstallOutcome> InstallAsync(DriverOffer offer, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Blocked(params string[] sources) : IKnownProblemSource
    {
        public Task<IReadOnlyList<KnownProblem>> LoadAsync(bool online, CancellationToken ct) => Task.FromResult<IReadOnlyList<KnownProblem>>([]);
        public IReadOnlyCollection<string> BlockedSources => sources;
    }

    private UpdateEngine NewEngine(IEnumerable<IDriverSource> sources, IKnownProblemSource? problems = null) =>
        new(_inventory, sources, _backup, _conditions, _settings, _state, _history, _time, TimeSpan.Zero) { KnownProblems = problems };

    [Fact]
    public async Task Every_check_is_in_the_history_with_its_sources()
    {
        _source.Offers.Clear();
        await Cycle();
        var e = Assert.Single(History, h => h.Kind == HistoryKind.Geprueft);
        Assert.Contains("Windows Update: 0", e.Message);
        Assert.Empty(_engine.Status.LastRun!.Items);
    }

    [Fact]
    public async Task Blocked_source_is_not_used()
    {
        await NewEngine([_source], new Blocked("wu")).RunCycleAsync(false, CancellationToken.None);
        Assert.Empty(_source.Installed);
        Assert.Contains("gesperrt", Assert.Single(History, h => h.Kind == HistoryKind.Geprueft).Message);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task Pc_manufacturer_wins_only_if_the_user_wants_it(bool prefer, int installed)
    {
        // Der PC-Hersteller hat für das Gerät nur den schon installierten Stand.
        _settings.Save(new Settings { PreferPcManufacturer = prefer });
        var pc = new PcSource(_source.Offers[0] with { SourceId = "lenovo", DriverVersion = "1.0.0.0", DriverDate = new DateTime(2025, 1, 1) });
        await NewEngine([_source, pc]).RunCycleAsync(false, CancellationToken.None);
        Assert.Equal(installed, _source.Installed.Count);
    }

    [Fact]
    public async Task Rejected_package_is_named_as_such()
    {
        _source.NextResult = InstallResult.Fehlgeschlagen;
        _source.Rejected = true;
        await Cycle();
        Assert.Single(History, h => h.Kind == HistoryKind.Abgelehnt);
        Assert.DoesNotContain(History, h => h.Kind == HistoryKind.Fehlgeschlagen);
        Assert.Null(_state.Load().Running);
    }

    /// <summary>Stromausfall während der Installation, danach startet der Dienst neu.</summary>
    private async Task PowerLoss(Action? effect)
    {
        _source.NextResult = InstallResult.Fehlgeschlagen;
        _source.OnInstall = () => { effect?.Invoke(); throw new OperationCanceledException(); };
        await Assert.ThrowsAsync<OperationCanceledException>(Cycle);
        Assert.NotNull(new JsonFileStore<EngineState>(_state.Path, () => new EngineState()).Load().Running);
        await NewEngine([_source]).VerifyPendingAsync(CancellationToken.None);
        Assert.Null(_state.Load().Running);
    }

    [Fact]
    public async Task Interrupted_install_with_broken_device_is_rolled_back()
    {
        await PowerLoss(() => _inventory.Devices[0] = _inventory.Devices[0] with { ProblemCode = 10, Driver = new InstalledDriver { Version = "2.0.0.0", IsSigned = true, InfName = "oem99.inf" } });
        Assert.Equal("1.0.0.0", Assert.Single(_backup.Restored).Version);
        Assert.Equal("1.0.0.0", _inventory.Devices[0].Driver!.Version);
        Assert.Single(History, h => h.Kind == HistoryKind.Zurueckgesetzt);
    }

    [Fact]
    public async Task Interrupted_install_that_changed_nothing_is_only_noted_and_tried_again()
    {
        await PowerLoss(null);
        Assert.Empty(_backup.Restored);
        Assert.Single(_backup.Deleted);
        Assert.Contains("unterbrochen", Assert.Single(History, h => h.Kind == HistoryKind.Hinweis).Message);
        _source.OnInstall = null;
        _source.NextResult = InstallResult.Installiert;
        await Cycle();
        Assert.Equal("2.0.0.0", _inventory.Devices[0].Driver!.Version);
    }

    [Fact]
    public async Task Interrupted_install_that_finished_keeps_its_backup()
    {
        await PowerLoss(() => SetDriver("2.0.0.0"));
        Assert.Equal("U1", Assert.Single(_state.Load().Backups).ReplacedByOfferKey!.Split(':')[1]);
        Assert.Single(History, h => h.Kind == HistoryKind.Installiert);
    }

    [Fact]
    public async Task Rollback_before_the_reboot_cancels_the_pending_check()
    {
        _source.NextResult = InstallResult.NeustartNoetig;
        await Cycle();
        await _engine.RollbackAsync(_state.Load().Backups[0].BackupId, CancellationToken.None);
        Assert.Empty(_state.Load().PendingVerifications);
    }

    [Fact]
    public async Task Network_printer_is_shown_but_never_updated()
    {
        _inventory.Devices[0] = _inventory.Devices[0] with { DisplayOnly = true };
        await Cycle();
        Assert.Empty(_source.Installed);
        Assert.Equal(DeviceState.NurAnzeige, _engine.Status.Devices.Single().State);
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
    public async Task Clicking_install_works_although_windows_reports_fullscreen()
    {
        _state.Save(new EngineState());
        _engine.Approve("wu:U1");
        _conditions.Snapshot = new SystemSnapshot { UserBusy = true };
        await _engine.RunCycleAsync(true, CancellationToken.None);
        Assert.Single(_source.Installed);
        Assert.False(_engine.InstallsDeferred);
    }

    [Fact]
    public async Task Game_started_during_a_manual_run_still_postpones_install()
    {
        _source.OnSearch = () => _conditions.Snapshot = new SystemSnapshot { UserBusy = true };
        await _engine.RunCycleAsync(true, CancellationToken.None);
        Assert.Empty(_source.Installed);
        Assert.True(_engine.InstallsDeferred);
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

    // ---- Konflikte mit Windows Update ----

    private void SetDriver(string version, string? matched = null, DateTime? date = null)
    {
        var i = _inventory.Devices.FindIndex(d => d.InstanceId == "PCI\\GPU");
        _inventory.Devices[i] = _inventory.Devices[i] with
        {
            Driver = new InstalledDriver { Version = version, Date = date ?? new DateTime(2026, 5, 1), IsSigned = true, InfName = "oem50.inf", MatchedHardwareId = matched },
        };
    }

    private DeviceStatusDto GpuStatus => _engine.Status.Devices.Single(d => d.InstanceId == "PCI\\GPU");
    private Task Cycle() => _engine.RunCycleAsync(manual: false, CancellationToken.None);

    [Fact]
    public async Task Older_driver_from_windows_update_is_a_conflict_and_not_reverted_automatically()
    {
        await Cycle();
        SetDriver("1.5.0.0");

        await Cycle();
        await Cycle();

        Assert.Single(_source.Installed);
        Assert.Equal("1.5.0.0", Gpu.Driver!.Version);
        Assert.Equal(DeviceState.Konflikt, GpuStatus.State);
        Assert.Equal("wu:U1", GpuStatus.OfferKey);
        Assert.Single(History, h => h.Kind == HistoryKind.Hinweis && h.Message.Contains("bitte entscheiden", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("1 mit Konflikt", _engine.Status.LastCheckResult);
    }

    [Fact]
    public async Task User_can_bring_back_the_newer_driver_and_is_asked_again_if_it_is_replaced_again()
    {
        await Cycle();
        SetDriver("1.5.0.0");
        await Cycle();

        _engine.Approve("wu:U1");
        await Cycle();
        Assert.Equal("2.0.0.0", Gpu.Driver!.Version);
        Assert.Equal(DeviceState.Aktuell, GpuStatus.State);

        SetDriver("1.5.0.0");
        await Cycle();
        Assert.Equal(DeviceState.Konflikt, GpuStatus.State);
        Assert.Equal(2, History.Count(h => h.Kind == HistoryKind.Hinweis));
    }

    [Fact]
    public async Task User_can_keep_the_windows_version_but_later_versions_still_come()
    {
        await Cycle();
        SetDriver("1.5.0.0");
        await Cycle();

        _engine.Exclude("PCI\\GPU", "wu:U1");
        Assert.Equal(DeviceState.Aktuell, GpuStatus.State);
        await Cycle();
        Assert.Equal(DeviceState.Aktuell, GpuStatus.State);
        Assert.Single(_source.Installed);

        _source.Offers.Add(_source.Offers[0] with { OfferId = "U2", DriverVersion = "3.0.0.0" });
        _state.Update(s => s with { FirstSeenOffers = new(s.FirstSeenOffers) { ["wu:U2"] = Now.UtcDateTime.AddDays(-30) } });
        await Cycle();
        Assert.Equal("3.0.0.0", Gpu.Driver!.Version);
    }

    [Fact]
    public async Task Conflict_is_shown_after_service_start_without_a_new_search_and_names_windows_update()
    {
        await Cycle();
        SetDriver("1.5.0.0");
        var restarted = new UpdateEngine(_inventory, [_source], _backup, _conditions, _settings, _state, _history, _time, TimeSpan.Zero)
        {
            InstalledByWindowsUpdate = (version, _) => version == "1.5.0.0",
        };

        await restarted.RefreshDevicesAsync(CancellationToken.None);

        var gpu = restarted.Status.Devices.Single(d => d.InstanceId == "PCI\\GPU");
        Assert.Equal(DeviceState.Konflikt, gpu.State);
        Assert.Equal("2.0.0.0", gpu.OfferVersion);
        Assert.StartsWith("Windows Update hat", gpu.Note);
    }

    [Fact]
    public async Task Newer_or_better_matching_driver_from_windows_is_no_conflict()
    {
        await Cycle();
        SetDriver("2.5.0.0", date: new DateTime(2026, 12, 1));
        await Cycle();
        Assert.Equal(DeviceState.Aktuell, GpuStatus.State);
        Assert.Empty(_state.Load().InstalledDrivers);
        Assert.DoesNotContain(History, h => h.Kind == HistoryKind.Hinweis);

        var device = Gpu with { HardwareIds = ["HW_GPU&SUBSYS_1", "HW_GPU"], Driver = Gpu.Driver! with { Version = "1.5.0.0", MatchedHardwareId = "HW_GPU&SUBSYS_1" } };
        var ours = new InstalledRecord { InstanceId = device.InstanceId, OfferKey = "x:1", Version = "2.0.0.0", MatchedHardwareId = "HW_GPU" };
        Assert.Equal(ExternalChange.Abgeloest, DriverConflicts.Classify(ours, device));
        Assert.Equal(ExternalChange.Konflikt, DriverConflicts.Classify(ours with { MatchedHardwareId = "HW_GPU&SUBSYS_1" }, device));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conflict_ends_when_windows_refuses_the_newer_driver(bool rejectedByPnputil)
    {
        await Cycle();
        SetDriver("1.5.0.0");
        await Cycle();
        if (rejectedByPnputil) { _source.NextResult = InstallResult.Fehlgeschlagen; _source.NotApplicable = true; }
        else _source.KeepOldDriver = true;

        _engine.Approve("wu:U1");
        await Cycle();
        await Cycle();

        Assert.Equal(DeviceState.Aktuell, GpuStatus.State);
        Assert.Equal(2, _source.Installed.Count);
    }

    [Fact]
    public async Task Own_rollback_is_no_conflict()
    {
        await Cycle();
        await _engine.RollbackAsync(_state.Load().Backups.Single().BackupId, CancellationToken.None);
        await Cycle();
        Assert.Equal(DeviceState.Aktuell, GpuStatus.State);
        Assert.Equal("1.0.0.0", Gpu.Driver!.Version);
        Assert.Empty(_state.Load().InstalledDrivers);
    }

    [Fact]
    public async Task Installations_from_before_this_feature_are_recognised_through_their_backup()
    {
        await Cycle();
        _state.Update(s => s with { InstalledDrivers = [] });
        await _engine.RefreshDevicesAsync(CancellationToken.None);
        SetDriver("1.5.0.0");
        await Cycle();
        Assert.Equal(DeviceState.Konflikt, GpuStatus.State);
    }

    [Fact]
    public async Task Driver_changed_by_windows_during_the_search_is_not_overwritten()
    {
        _source.OnSearch = () => SetDriver("2.0.0.0");
        await Cycle();
        Assert.Empty(_source.Installed);
        Assert.Equal(DeviceState.Aktuell, GpuStatus.State);
        Assert.Equal("2.0.0.0", GpuStatus.Version);
    }

    [Fact]
    public async Task Installation_waits_while_windows_update_installs()
    {
        _conditions.Snapshot = new SystemSnapshot { WindowsUpdateBusy = true };
        await Cycle();
        Assert.Empty(_source.Installed);
        Assert.True(_engine.InstallsDeferred);

        _conditions.Snapshot = new SystemSnapshot();
        Assert.True(_engine.CanInstallNow());
        await Cycle();
        Assert.Single(_source.Installed);
    }
}
