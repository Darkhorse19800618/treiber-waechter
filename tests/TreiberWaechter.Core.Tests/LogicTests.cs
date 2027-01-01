using TreiberWaechter.Core;

namespace TreiberWaechter.Core.Tests;

public class DriverVersionTests
{
    private static InstalledDriver Installed(string version, int y, int m, int d) =>
        new() { Version = version, Date = new DateTime(y, m, d), IsSigned = true, InfName = "oem1.inf" };

    private static DriverOffer Offer(string? version, int y, int m, int d) => new()
    {
        SourceId = "wu", OfferId = "1", Title = "t", HardwareId = "HW", DriverVersion = version, DriverDate = new DateTime(y, m, d),
    };

    [Theory]
    [InlineData("31.0.15.3623", "31.0.15.3623")]
    [InlineData("10.0", "10.0.0.0")]
    [InlineData(" 1.2.3 ", "1.2.3.0")]
    public void Parse_reads_versions(string text, string expected) =>
        Assert.Equal(Version.Parse(expected), DriverVersion.Parse(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1")]
    [InlineData("1.2.3.4.5")]
    [InlineData("1.-2")]
    public void Parse_rejects_garbage(string? text) => Assert.Null(DriverVersion.Parse(text));

    [Fact]
    public void FromTitle_takes_last_version() =>
        Assert.Equal("32.0.15.6094", DriverVersion.FromTitle("NVIDIA - Display - 32.0.15.6094"));

    [Fact]
    public void FromTitle_without_version_is_null() => Assert.Null(DriverVersion.FromTitle("Realtek - Audio"));

    [Fact]
    public void Newer_date_is_newer() =>
        Assert.True(DriverVersion.IsNewer(Offer("2.0.0.0", 2026, 5, 1), Installed("1.0.0.0", 2025, 1, 1)));

    [Fact]
    public void Monitor_inf_of_vendor_replaces_generic_windows_monitor()
    {
        var generic = Installed("10.0.26100.1", 2006, 6, 21) with { InfName = "monitor.inf" };
        var offer = Offer("1.0.0.0", 2026, 1, 1);
        Assert.True(DriverVersion.IsNewer(offer with { HardwareId = @"MONITOR\DELA0C4" }, generic));
        Assert.False(DriverVersion.IsNewer(offer with { HardwareId = @"MONITOR\DELA0C4" }, generic with { InfName = "oem12.inf" }));
        Assert.False(DriverVersion.IsNewer(offer, generic));
    }

    [Fact]
    public void Older_date_is_not_newer_even_with_higher_version() =>
        Assert.False(DriverVersion.IsNewer(Offer("9.0.0.0", 2024, 1, 1), Installed("1.0.0.0", 2025, 1, 1)));

    [Fact]
    public void Newer_date_but_lower_version_is_a_downgrade() =>
        Assert.False(DriverVersion.IsNewer(Offer("1.0.0.0", 2026, 1, 1), Installed("2.0.0.0", 2025, 1, 1)));

    [Fact]
    public void Same_date_higher_version_is_newer() =>
        Assert.True(DriverVersion.IsNewer(Offer("1.0.0.5", 2025, 1, 1), Installed("1.0.0.4", 2025, 1, 1)));

    [Fact]
    public void Same_date_same_version_is_not_newer() =>
        Assert.False(DriverVersion.IsNewer(Offer("1.0.0.4", 2025, 1, 1), Installed("1.0.0.4", 2025, 1, 1)));

    [Fact]
    public void Same_date_unknown_version_is_not_newer() =>
        Assert.False(DriverVersion.IsNewer(Offer(null, 2025, 1, 1), Installed("1.0.0.4", 2025, 1, 1)));

    [Fact]
    public void Device_without_driver_takes_any_offer() =>
        Assert.True(DriverVersion.IsNewer(Offer(null, 2020, 1, 1), null));
}

public class UpdatePlannerTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
    private static readonly HashSet<string> NoApprovals = [];

    private static DeviceInfo Device(string cls = "Display") => new()
    {
        InstanceId = "PCI\\DEV1", Name = "Grafik", DeviceClass = cls, HardwareIds = ["HW1"],
        Driver = new InstalledDriver { Version = "1.0.0.0", Date = new DateTime(2025, 1, 1), IsSigned = true, InfName = "oem3.inf" },
    };

    private static DriverOffer Offer(int daysOld = 30, bool beta = false) => new()
    {
        SourceId = "wu", OfferId = "A", Title = "Grafik 2.0", HardwareId = "HW1", DriverVersion = "2.0.0.0",
        DriverDate = new DateTime(2026, 1, 1), PublishedAt = Now.AddDays(-daysOld), IsBeta = beta,
    };

    [Fact]
    public void Automatic_mode_installs_after_wait_time() =>
        Assert.Equal(DecisionKind.Installieren, UpdatePlanner.Decide(Device(), Offer(), new Settings(), Now, NoApprovals).Kind);

    [Fact]
    public void Default_settings_match_requirements()
    {
        var s = new Settings();
        Assert.Equal(UpdateMode.Automatisch, s.Mode);
        Assert.Equal(7, s.WaitDays);
        Assert.Equal(24, s.CheckIntervalHours);
        Assert.True(s.RequireRestorePoint);
        Assert.Empty(s.BetaDevices);
    }

    [Fact]
    public void Fresh_driver_is_held_back()
    {
        var d = UpdatePlanner.Decide(Device(), Offer(daysOld: 2), new Settings(), Now, NoApprovals);
        Assert.Equal(DecisionKind.Zurueckgehalten, d.Kind);
        Assert.Equal(Now.AddDays(5), d.HeldUntil);
    }

    [Fact]
    public void Unknown_publish_date_is_held_back()
    {
        var offer = Offer() with { PublishedAt = null, DriverDate = null };
        // Ohne Datum ist das Angebot auch nicht "neuer"; Gerät ohne Treiber nehmen, um nur die Wartezeit zu prüfen.
        var device = Device() with { Driver = null, ProblemCode = 28 };
        Assert.Equal(DecisionKind.Zurueckgehalten, UpdatePlanner.Decide(device, offer, new Settings(), Now, NoApprovals).Kind);
    }

    [Fact]
    public void Approval_skips_wait_time() =>
        Assert.Equal(DecisionKind.Installieren,
            UpdatePlanner.Decide(Device(), Offer(daysOld: 1), new Settings(), Now, new HashSet<string> { "wu:A" }).Kind);

    [Fact]
    public void Approval_mode_asks_user() =>
        Assert.Equal(DecisionKind.FreigabeNoetig,
            UpdatePlanner.Decide(Device(), Offer(), new Settings { Mode = UpdateMode.NachFreigabe }, Now, NoApprovals).Kind);

    [Theory]
    [InlineData(UpdateMode.NachFreigabe, DecisionKind.FreigabeNoetig)]
    [InlineData(UpdateMode.NurMelden, DecisionKind.NurMelden)]
    public void Modes_without_automatic_install_report_new_drivers_at_once(UpdateMode mode, DecisionKind expected) =>
        Assert.Equal(expected, UpdatePlanner.Decide(Device(), Offer(daysOld: 0), new Settings { Mode = mode }, Now, NoApprovals).Kind);

    [Fact]
    public void Per_class_mode_overrides_default()
    {
        var settings = new Settings { ModeByClass = new(StringComparer.OrdinalIgnoreCase) { ["display"] = UpdateMode.NurMelden } };
        Assert.Equal(DecisionKind.NurMelden, UpdatePlanner.Decide(Device("Display"), Offer(), settings, Now, NoApprovals).Kind);
        Assert.Equal(DecisionKind.Installieren, UpdatePlanner.Decide(Device("Printer"), Offer(), settings, Now, NoApprovals).Kind);
    }

    [Fact]
    public void Excluded_device_is_skipped()
    {
        var settings = new Settings { Exclusions = [new Exclusion { InstanceId = "pci\\dev1" }] };
        Assert.Equal(DecisionKind.Uebersprungen, UpdatePlanner.Decide(Device(), Offer(), settings, Now, NoApprovals).Kind);
    }

    [Fact]
    public void Excluded_version_is_skipped_but_others_are_not()
    {
        var settings = new Settings { Exclusions = [new Exclusion { InstanceId = "PCI\\DEV1", OfferKey = "wu:A" }] };
        Assert.Equal(DecisionKind.Uebersprungen, UpdatePlanner.Decide(Device(), Offer(), settings, Now, NoApprovals).Kind);
        Assert.Equal(DecisionKind.Installieren, UpdatePlanner.Decide(Device(), Offer() with { OfferId = "B" }, settings, Now, NoApprovals).Kind);
    }

    [Fact]
    public void Beta_is_skipped_unless_allowed()
    {
        Assert.Equal(DecisionKind.Uebersprungen, UpdatePlanner.Decide(Device(), Offer(beta: true), new Settings(), Now, NoApprovals).Kind);
        // Ausdrücklich je Gerät erlaubt, und auch dann nie automatisch.
        Assert.Equal(DecisionKind.Uebersprungen, UpdatePlanner.Decide(Device(), Offer(beta: true), new Settings { BetaDevices = ["anderes"] }, Now, NoApprovals).Kind);
        var allowed = new Settings { BetaDevices = ["pci\\dev1"], WaitDays = 0 };
        Assert.Equal(DecisionKind.FreigabeNoetig, UpdatePlanner.Decide(Device(), Offer(beta: true), allowed, Now, NoApprovals).Kind);
        Assert.Equal(DecisionKind.Installieren, UpdatePlanner.Decide(Device(), Offer(beta: true), allowed, Now, new HashSet<string> { "wu:A" }).Kind);
    }

    [Fact]
    public void Never_downgrades()
    {
        var old = Offer() with { DriverVersion = "0.9.0.0", DriverDate = new DateTime(2024, 1, 1) };
        Assert.Equal(DecisionKind.Uebersprungen, UpdatePlanner.Decide(Device(), old, new Settings(), Now, NoApprovals).Kind);
    }

    [Fact]
    public void PickBest_prefers_rank_then_newest()
    {
        var device = Device();
        var wuOld = Offer() with { OfferId = "1", DriverDate = new DateTime(2026, 2, 1) };
        var wuNew = Offer() with { OfferId = "2", DriverDate = new DateTime(2026, 3, 1), DriverVersion = "3.0.0.0" };
        var vendor = Offer() with { SourceId = "vendor", OfferId = "3", DriverDate = new DateTime(2026, 2, 15) };
        var other = Offer() with { OfferId = "4", HardwareId = "OTHER", DriverDate = new DateTime(2027, 1, 1) };
        int Rank(string id) => id == "vendor" ? 1 : 3;

        Assert.Equal("3", UpdatePlanner.PickBest(device, [wuOld, wuNew, vendor, other], Rank)!.OfferId);
        Assert.Equal("2", UpdatePlanner.PickBest(device, [wuOld, wuNew, other], Rank)!.OfferId);
        Assert.Null(UpdatePlanner.PickBest(device, [other], Rank));
    }

    [Fact]
    public void PickBest_matches_compatible_ids()
    {
        var device = Device() with { HardwareIds = ["X"], CompatibleIds = ["USB\\Class_0E"] };
        Assert.NotNull(UpdatePlanner.PickBest(device, [Offer() with { HardwareId = "usb\\class_0e" }], _ => 1));
    }

    [Fact]
    public void Normalized_clamps_dangerous_values()
    {
        var s = new Settings { WaitDays = -5, CheckIntervalHours = 0, MinBatteryPercentForSearch = 500 }.Normalized();
        Assert.Equal(0, s.WaitDays);
        Assert.Equal(1, s.CheckIntervalHours);
        Assert.Equal(100, s.MinBatteryPercentForSearch);
    }
}

public class ConditionsGuardTests
{
    private readonly Settings _settings = new();

    [Fact]
    public void Normal_pc_may_search_and_install()
    {
        Assert.True(ConditionsGuard.CanSearch(new SystemSnapshot(), _settings).Allowed);
        Assert.True(ConditionsGuard.CanInstall(new SystemSnapshot(), _settings).Allowed);
    }

    [Fact]
    public void Offline_blocks_everything() =>
        Assert.False(ConditionsGuard.CanSearch(new SystemSnapshot { IsOnline = false }, _settings).Allowed);

    [Fact]
    public void Low_battery_blocks_search_but_high_battery_only_blocks_install()
    {
        Assert.False(ConditionsGuard.CanSearch(new SystemSnapshot { OnBattery = true, BatteryPercent = 10 }, _settings).Allowed);
        Assert.True(ConditionsGuard.CanSearch(new SystemSnapshot { OnBattery = true, BatteryPercent = 80 }, _settings).Allowed);
        Assert.True(ConditionsGuard.CanInstall(new SystemSnapshot { OnBattery = true, BatteryPercent = 80 }, _settings).Allowed);
        Assert.False(ConditionsGuard.CanInstall(new SystemSnapshot { OnBattery = true, BatteryPercent = 24 }, _settings).Allowed);
        Assert.True(ConditionsGuard.CanInstall(new SystemSnapshot { OnBattery = true, BatteryPercent = 25 }, _settings).Allowed);
        Assert.False(ConditionsGuard.CanInstall(new SystemSnapshot { OnBattery = true, BatteryPercent = null }, _settings).Allowed);
    }

    [Fact]
    public void Metered_connection_blocks_unless_disabled()
    {
        var metered = new SystemSnapshot { IsMeteredConnection = true };
        Assert.False(ConditionsGuard.CanSearch(metered, _settings).Allowed);
        Assert.True(ConditionsGuard.CanSearch(metered, _settings with { PauseOnMeteredConnection = false }).Allowed);
    }

    [Fact]
    public void Busy_user_blocks_install_only()
    {
        var busy = new SystemSnapshot { UserBusy = true };
        Assert.True(ConditionsGuard.CanSearch(busy, _settings).Allowed);
        Assert.False(ConditionsGuard.CanInstall(busy, _settings).Allowed);
    }

    [Fact]
    public void High_cpu_blocks() =>
        Assert.False(ConditionsGuard.CanSearch(new SystemSnapshot { CpuLoadPercent = 95 }, _settings).Allowed);
}

public class StorageTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tw-test").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void History_survives_truncated_last_line()
    {
        var store = new HistoryStore(Path.Combine(_dir, "verlauf.jsonl"));
        store.Add(new HistoryEntry { Kind = HistoryKind.Installiert, DeviceName = "A" });
        store.Add(new HistoryEntry { Kind = HistoryKind.Gefunden, DeviceName = "B" });
        File.AppendAllText(store.Path, "{\"kind\":\"Inst");

        var entries = store.ReadLatest(10);
        Assert.Equal(["B", "A"], entries.Select(e => e.DeviceName));
    }

    [Fact]
    public void Csv_export_neutralizes_formulas_and_quotes()
    {
        var csv = HistoryStore.ToCsv([new HistoryEntry { DeviceName = "=HYPERLINK(\"x\")", Message = "a;b" }]);
        Assert.Contains("\"'=HYPERLINK(\"\"x\"\")\"", csv);
        Assert.Contains("\"a;b\"", csv);
    }

    [Fact]
    public void Broken_json_file_falls_back_to_defaults_and_is_kept()
    {
        var path = Path.Combine(_dir, "einstellungen.json");
        File.WriteAllText(path, "{ kaputt");
        var store = new JsonFileStore<Settings>(path, () => new Settings());
        Assert.Equal(UpdateMode.Automatisch, store.Load().Mode);
        Assert.Single(Directory.GetFiles(_dir, "einstellungen.json.defekt-*"));
    }

    [Fact]
    public void Settings_roundtrip_with_enum_names()
    {
        var path = Path.Combine(_dir, "s.json");
        new JsonFileStore<Settings>(path, () => new Settings()).Save(new Settings { Mode = UpdateMode.NurMelden });
        Assert.Contains("\"NurMelden\"", File.ReadAllText(path));
        Assert.Equal(UpdateMode.NurMelden, new JsonFileStore<Settings>(path, () => new Settings()).Load().Mode);
    }
}
