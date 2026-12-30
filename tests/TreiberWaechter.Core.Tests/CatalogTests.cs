using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TreiberWaechter.Core;

namespace TreiberWaechter.Core.Tests;

public class CatalogTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

    internal static CatalogEntry Entry(string url = "https://us.download.nvidia.com/Windows/566.36/pkg.zip") => new()
    {
        Id = "nvidia-display-32.0.15.6636", Vendor = "NVIDIA", Title = "NVIDIA Grafiktreiber 566.36",
        HardwareIds = ["PCI\\VEN_10DE&DEV_2504"], DriverVersion = "32.0.15.6636", DriverDate = new DateTime(2026, 12, 1),
        PublishedUtc = new DateTime(2026, 12, 2), Url = url, Sha256 = new string('a', 64), Size = 100, InfPath = "Display.Driver/nv_dispi.inf",
    };

    internal static DriverCatalog Catalog(params CatalogEntry[] entries) => new()
    {
        CreatedUtc = Now.AddHours(-1), ExpiresUtc = Now.AddDays(14), Entries = entries.ToList(),
    };

    internal static readonly DeviceInfo Gpu = new()
    {
        InstanceId = "PCI\\VEN_10DE&DEV_2504\\4&1", Name = "NVIDIA GeForce RTX 3060", DeviceClass = "Display",
        HardwareIds = ["PCI\\VEN_10DE&DEV_2504&SUBSYS_397D1462&REV_A1", "PCI\\VEN_10DE&DEV_2504"],
    };

    [Theory]
    [InlineData("https://us.download.nvidia.com/x.zip", true)]
    [InlineData("https://drivers.amd.com/x.zip", true)]
    [InlineData("https://downloadmirror.intel.com/x.zip", true)]
    [InlineData("http://us.download.nvidia.com/x.zip", false)]
    [InlineData("https://nvidia.com.evil.example/x.zip", false)]
    [InlineData("https://evilnvidia.com/x.zip", false)]
    [InlineData("https://user@us.download.nvidia.com/x.zip", false)]
    [InlineData("https://us.download.nvidia.com:8443/x.zip", false)]
    [InlineData("https://driverportal.example/nvidia.com/x.zip", false)]
    public void Only_official_https_hosts_are_allowed(string url, bool allowed) =>
        Assert.Equal(allowed, CatalogRules.IsAllowedUrl(url));

    [Theory]
    [InlineData("Display.Driver/nv_dispi.inf", true)]
    [InlineData("a\\b.inf", true)]
    [InlineData("../evil.inf", false)]
    [InlineData("C:\\Windows\\INF\\x.inf", false)]
    [InlineData("a//b.inf", false)]
    [InlineData("setup.exe", false)]
    public void Inf_path_must_stay_inside_package(string path, bool safe) =>
        Assert.Equal(safe, CatalogRules.IsSafeRelativePath(path));

    [Fact]
    public void Matching_entry_becomes_offer()
    {
        var offer = Assert.Single(CatalogRules.ToOffers("hersteller", Catalog(Entry()), [Gpu], 26100));
        Assert.Equal("hersteller:nvidia-display-32.0.15.6636", offer.Key);
        Assert.Equal("PCI\\VEN_10DE&DEV_2504", offer.HardwareId);
        Assert.Equal("32.0.15.6636", offer.DriverVersion);
    }

    [Fact]
    public void Foreign_host_entry_is_dropped_and_logged()
    {
        var log = new List<string>();
        Assert.Empty(CatalogRules.ToOffers("hersteller", Catalog(Entry("https://mirror.example/x.zip")), [Gpu], 26100, log.Add));
        Assert.Contains(log, l => l.Contains("Herstellerserver"));
    }

    [Fact]
    public void Blocked_hash_and_old_windows_are_dropped()
    {
        var blocked = Catalog(Entry()) with { BlockedSha256 = [new string('A', 64)] };
        Assert.Empty(CatalogRules.ToOffers("hersteller", blocked, [Gpu], 26100));
        Assert.Empty(CatalogRules.ToOffers("hersteller", Catalog(Entry() with { MinOsBuild = 22000 }), [Gpu], 19045));
        Assert.Empty(CatalogRules.ToOffers("hersteller", Catalog(Entry() with { MaxOsBuild = 21999 }), [Gpu], 26100));
        Assert.Single(CatalogRules.ToOffers("hersteller", Catalog(Entry() with { MaxOsBuild = 21999 }), [Gpu], 19045));
    }

    [Fact]
    public void Vendor_source_wins_over_windows_update()
    {
        var device = Gpu with { Driver = new InstalledDriver { Version = "32.0.15.6000", Date = new DateTime(2026, 6, 1), IsSigned = true } };
        var vendor = CatalogRules.ToOffers("hersteller", Catalog(Entry()), [device], 26100).Single();
        var wu = vendor with { SourceId = "wu", OfferId = "x", DriverDate = new DateTime(2026, 12, 10), DriverVersion = "32.0.15.6700" };
        Assert.Equal("hersteller", UpdatePlanner.PickBest(device, [wu, vendor], id => id == "hersteller" ? 1 : 3)!.SourceId);
    }

    [Fact]
    public void Valid_signature_is_accepted()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Catalog(Entry()), Json.Options);
        var catalog = CatalogSignature.Verify(bytes, CatalogSignature.Sign(bytes, key), key.ExportSubjectPublicKeyInfoPem(), Now);
        Assert.Single(catalog.Entries);
    }

    [Fact]
    public void Tampered_catalog_is_rejected()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Catalog(Entry()), Json.Options);
        var signature = CatalogSignature.Sign(bytes, key);
        var tampered = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("nvidia.com", "nvidia.co"));
        Assert.Throws<CatalogException>(() => CatalogSignature.Verify(tampered, signature, key.ExportSubjectPublicKeyInfoPem(), Now));
    }

    [Fact]
    public void Signature_from_other_key_is_rejected()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Catalog(Entry()), Json.Options);
        Assert.Throws<CatalogException>(() => CatalogSignature.Verify(bytes, CatalogSignature.Sign(bytes, other), key.ExportSubjectPublicKeyInfoPem(), Now));
    }

    [Fact]
    public void Expired_catalog_is_rejected()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Catalog(Entry()) with { ExpiresUtc = Now.AddMinutes(-1) }, Json.Options);
        var ex = Assert.Throws<CatalogException>(() => CatalogSignature.Verify(bytes, CatalogSignature.Sign(bytes, key), key.ExportSubjectPublicKeyInfoPem(), Now));
        Assert.Contains("abgelaufen", ex.Message);
    }
}

public class CatalogMatchingTests
{
    [Fact]
    public void Compatible_ids_do_not_match_catalog_entries()
    {
        var device = new DeviceInfo
        {
            InstanceId = "HID\\X", Name = "Maus", HardwareIds = ["HID\\VID_046D&PID_C52B"], CompatibleIds = ["HID_DEVICE_SYSTEM_MOUSE"],
        };
        var entry = new CatalogEntry
        {
            Id = "x", Vendor = "V", Title = "T", HardwareIds = ["HID_DEVICE_SYSTEM_MOUSE"], DriverVersion = "1.0.0.0",
            Url = "https://download.windowsupdate.com/a.cab", Sha256 = new string('b', 64), InfPath = "a.inf", PackageType = "cab",
        };
        var catalog = new DriverCatalog { Entries = [entry], ExpiresUtc = DateTime.UtcNow.AddDays(1) };
        Assert.Empty(CatalogRules.ToOffers("hersteller", catalog, [device], 26100));
    }

    [Fact]
    public void Package_for_other_subsystems_is_not_offered_via_chip_id()
    {
        // Ein Dell-Paket nennt den Chip allgemein und dazu nur Dell-Baugruppen.
        var dell = CatalogTests.Entry() with { HardwareIds = ["PCI\\VEN_10DE&DEV_2504", "PCI\\VEN_10DE&DEV_2504&SUBSYS_0A5B1028"] };
        Assert.Empty(CatalogRules.ToOffers("hersteller", CatalogTests.Catalog(dell), [CatalogTests.Gpu], 26100));

        // Nennt es die Baugruppe dieses PCs, passt es über die genauere ID.
        var msi = dell with { HardwareIds = [.. dell.HardwareIds, "PCI\\VEN_10DE&DEV_2504&SUBSYS_397D1462&REV_A1"] };
        Assert.Equal("PCI\\VEN_10DE&DEV_2504&SUBSYS_397D1462&REV_A1", Assert.Single(CatalogRules.ToOffers("hersteller", CatalogTests.Catalog(msi), [CatalogTests.Gpu], 26100)).HardwareId);
    }

    [Fact]
    public void More_specific_hardware_id_wins()
    {
        var device = CatalogTests.Gpu with { Driver = new InstalledDriver { Version = "31.0.15.1000", Date = new DateTime(2025, 1, 1) } };
        var generic = CatalogTests.Entry() with { Id = "allgemein", DriverDate = new DateTime(2026, 12, 10) };
        var specific = CatalogTests.Entry() with { Id = "baugruppe", HardwareIds = ["PCI\\VEN_10DE&DEV_2504&SUBSYS_397D1462&REV_A1"], DriverDate = new DateTime(2026, 11, 1) };
        var offers = CatalogRules.ToOffers("hersteller", CatalogTests.Catalog(generic, specific), [device], 26100);
        Assert.Equal("baugruppe", UpdatePlanner.PickBest(device, offers, _ => 1)!.OfferId);
    }

    [Fact]
    public void Chip_id_from_compatible_ids_matches_but_class_ids_do_not()
    {
        // So meldet Windows eine Intel-Grafik: VEN&DEV ohne SUBSYS steht nur unter den kompatiblen IDs.
        var device = new DeviceInfo
        {
            InstanceId = "PCI\\X", Name = "Intel HD Graphics 620",
            HardwareIds = ["PCI\\VEN_8086&DEV_5916&SUBSYS_39E617AA&REV_02", "PCI\\VEN_8086&DEV_5916&SUBSYS_39E617AA", "PCI\\VEN_8086&DEV_5916&CC_030000"],
            CompatibleIds = ["PCI\\VEN_8086&DEV_5916&REV_02", "PCI\\VEN_8086&DEV_5916", "PCI\\VEN_8086&CC_030000", "PCI\\CC_0300"],
        };
        var intel = CatalogTests.Entry() with { HardwareIds = ["PCI\\VEN_8086&DEV_5916"] };
        Assert.Equal("PCI\\VEN_8086&DEV_5916", Assert.Single(CatalogRules.ToOffers("hersteller", CatalogTests.Catalog(intel), [device], 19045)).HardwareId);

        var classOnly = CatalogTests.Entry() with { HardwareIds = ["PCI\\CC_0300", "PCI\\VEN_8086&CC_030000"] };
        Assert.Empty(CatalogRules.ToOffers("hersteller", CatalogTests.Catalog(classOnly), [device], 19045));
    }

    [Fact]
    public void Generic_driver_is_not_offered_when_installed_driver_matches_the_subsystem()
    {
        // Lenovo-Treiber passt über die Baugruppe; Windows würde ihn gegen den allgemeinen Intel-Treiber behalten.
        var mei = new DeviceInfo
        {
            InstanceId = "PCI\\MEI", Name = "Intel(R) Management Engine Interface",
            HardwareIds = ["PCI\\VEN_8086&DEV_9D3A&SUBSYS_383417AA&REV_21", "PCI\\VEN_8086&DEV_9D3A&SUBSYS_383417AA"],
            CompatibleIds = ["PCI\\VEN_8086&DEV_9D3A&REV_21", "PCI\\VEN_8086&DEV_9D3A"],
            Driver = new InstalledDriver { Version = "1828.12.0.1152", Date = new DateTime(2018, 12, 7), MatchedHardwareId = "PCI\\VEN_8086&DEV_9D3A&SUBSYS_383417AA" },
        };
        var intel = CatalogTests.Entry() with { HardwareIds = ["PCI\\VEN_8086&DEV_9D3A"], DriverVersion = "2603.9.4.0", DriverDate = new DateTime(2026, 1, 13) };
        var offers = CatalogRules.ToOffers("hersteller", CatalogTests.Catalog(intel), [mei], 19045);
        Assert.Single(offers);
        Assert.Null(UpdatePlanner.PickBest(mei, offers, _ => 1));

        // Passt der alte Treiber auch nur über den Chip, wird das Update angeboten (so lief es bei der Intel-Grafik).
        var generic = mei with { Driver = mei.Driver with { MatchedHardwareId = "PCI\\VEN_8086&DEV_9D3A" } };
        Assert.NotNull(UpdatePlanner.PickBest(generic, offers, _ => 1));
    }

    [Fact]
    public void Excluded_version_also_excludes_same_version_from_other_package()
    {
        var settings = new Settings { Exclusions = [new Exclusion { InstanceId = "PCI\\MEI", OfferKey = "hersteller:a", Version = "2603.9.4.0" }] };
        var other = new DriverOffer { SourceId = "hersteller", OfferId = "b", Title = "t", HardwareId = "x", DriverVersion = "2603.9.4.0" };
        Assert.True(settings.IsOfferExcluded("PCI\\MEI", other));
        Assert.False(settings.IsOfferExcluded("PCI\\MEI", other with { DriverVersion = "2632.10.6.0" }));
    }
}
