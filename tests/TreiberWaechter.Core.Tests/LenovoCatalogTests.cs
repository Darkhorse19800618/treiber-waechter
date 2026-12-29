using TreiberWaechter.Core;
using Xunit;

namespace TreiberWaechter.Core.Tests;

public class LenovoCatalogTests
{
    private const string Descriptor = """
        <?xml version="1.0" encoding="utf-8"?>
        <Package name="DFTP_N27HE" id="n27he01w" version="8.3.10208.5644" hide="False">
          <Title default="EN"><Desc id="EN">Intel Dynamic Platform And Thermal Framework - 10 [64]</Desc></Title>
          <ExtractCommand>n27he01w.exe /VERYSILENT /DIR=%PACKAGEPATH% /EXTRACT="YES"</ExtractCommand>
          <ReleaseDate>2018-10-25</ReleaseDate>
          <PackageType type="2" />
          <DetectInstall>
            <_Driver>
              <HardwareID><![CDATA[PCI\VEN_8086&DEV_1903&SUBSYS_225A17AA]]></HardwareID>
              <HardwareID><![CDATA[ACPI\INT3400]]></HardwareID>
              <Date>2017-11-27</Date>
              <Version>8.3.10208.5644^</Version>
            </_Driver>
          </DetectInstall>
          <Files><Installer><File>
            <Name>n27he01w.exe</Name>
            <CRC>CA607BF08F9E3B6B293D83599BF9D1FF30C57AE5F1D88F19C35976E9E47D635A</CRC>
            <Size>3325344</Size>
          </File></Installer></Files>
        </Package>
        """;

    [Fact]
    public void Descriptor_wird_gelesen()
    {
        var p = LenovoCatalog.ParseDescriptor(Descriptor, "https://download.lenovo.com/pccbbs/mobiles/n27he01w_2_.xml")!;
        Assert.Equal("n27he01w", p.Id);
        Assert.Equal("8.3.10208.5644", p.DriverVersion);
        Assert.Equal(new DateTime(2017, 11, 27), p.DriverDate);
        Assert.Equal(2, p.HardwareIds.Count);
        Assert.Equal("https://download.lenovo.com/pccbbs/mobiles/n27he01w.exe", p.InstallerUrl);
        Assert.Equal("ca607bf08f9e3b6b293d83599bf9d1ff30c57ae5f1d88f19c35976e9e47d635a", p.InstallerSha256);
        Assert.Equal("/VERYSILENT /DIR=\"{0}\" /EXTRACT=\"YES\"", p.ExtractArguments);
    }

    [Fact]
    public void Programme_und_fremde_Befehle_werden_nicht_genommen()
    {
        Assert.Null(LenovoCatalog.ParseDescriptor(Descriptor.Replace("<PackageType type=\"2\" />", "<PackageType type=\"1\" />"), "https://download.lenovo.com/x/a.xml"));
        Assert.Null(LenovoCatalog.ExtractArgs("n27he01w.exe /VERYSILENT /DIR=%PACKAGEPATH% /EXTRACT=\"YES\" & del x", "n27he01w.exe"));
        Assert.Null(LenovoCatalog.ExtractArgs("other.exe /VERYSILENT /DIR=%PACKAGEPATH% /EXTRACT=\"YES\"", "n27he01w.exe"));
        Assert.Null(LenovoCatalog.ExtractArgs("n27he01w.exe -s", "n27he01w.exe"));
        var noExtract = LenovoCatalog.ParseDescriptor(Descriptor.Replace("/EXTRACT=\"YES\"", ""), "https://download.lenovo.com/x/a.xml")!;
        Assert.Null(noExtract.ExtractArguments);
    }

    [Fact]
    public void Katalog_nur_Lenovo_Adressen()
    {
        var items = LenovoCatalog.ParseCatalog("""
            <packages>
              <package><location>https://download.lenovo.com/pccbbs/mobiles/n27he01w_2_.xml</location><category>Thermal</category>
                <checksum type="md5">00</checksum><checksum type="sha256">CA607BF08F9E3B6B293D83599BF9D1FF30C57AE5F1D88F19C35976E9E47D635A</checksum></package>
              <package><location>https://evil.example/x.xml</location></package>
              <package><location>http://download.lenovo.com/pccbbs/mobiles/a.xml</location></package>
              <package><location>https://download.lenovo.com.evil.example/a.xml</location></package>
              <package><location>https://download.lenovo.com/pccbbs/mobiles/b_2_.xml</location></package>
            </packages>
            """);
        Assert.Equal(2, items.Count);
        Assert.Equal(64, items[0].Sha256.Length);
        Assert.Equal("", items[1].Sha256);
    }

    [Theory]
    [InlineData("LENOVO", "81C30017GE", "81C3")]
    [InlineData("Lenovo", "20HRCTO1WW", "20HR")]
    [InlineData("Dell Inc.", "XPS 13 9370", null)]
    [InlineData("LENOVO", "ab", null)]
    public void Maschinentyp(string maker, string model, string? expected) =>
        Assert.Equal(expected, LenovoCatalog.MachineType(maker, model));

    [Fact]
    public void Win11_Katalog_zuerst()
    {
        Assert.Equal(["https://download.lenovo.com/catalog/81C3_Win11.xml", "https://download.lenovo.com/catalog/81C3_Win10.xml"], LenovoCatalog.CatalogUrls("81C3", 26100));
        Assert.Equal(["https://download.lenovo.com/catalog/81C3_Win10.xml"], LenovoCatalog.CatalogUrls("81C3", 19045));
    }
}

public class NewerButLessSpecificTests
{
    [Fact]
    public void Meldet_neueren_Treiber_den_Windows_nicht_nimmt()
    {
        var device = new DeviceInfo
        {
            InstanceId = "HDAUDIO\\X", Name = "Realtek",
            HardwareIds = [@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897&SUBSYS_1462EC56&REV_1004", @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897&SUBSYS_1462EC56"],
            Driver = new InstalledDriver { Version = "6.0.9980.1", MatchedHardwareId = @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897&SUBSYS_1462EC56&REV_1004" },
        };
        var offer = new DriverOffer { SourceId = "hersteller", OfferId = "a", Title = "Realtek", HardwareId = @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897&SUBSYS_1462EC56", DriverVersion = "6.0.10066.1" };
        Assert.Null(UpdatePlanner.PickBest(device, [offer], _ => 1));
        Assert.Equal("6.0.10066.1", UpdatePlanner.NewerButLessSpecific(device, [offer])?.DriverVersion);
        var same = device with { Driver = device.Driver with { MatchedHardwareId = @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897&SUBSYS_1462EC56" } };
        Assert.NotNull(UpdatePlanner.PickBest(same, [offer], _ => 1));
        Assert.Null(UpdatePlanner.NewerButLessSpecific(same, [offer]));
    }
}

public class SameVersionTests
{
    [Fact]
    public void Gleiche_Version_mit_neuerem_Datum_ist_kein_Update()
    {
        var installed = new InstalledDriver { Version = "3.0.5.0", Date = new DateTime(2025, 10, 11) };
        var offer = new DriverOffer { SourceId = "s", OfferId = "o", Title = "AMD GPIO", HardwareId = "x", DriverVersion = "3.0.5.0000", DriverDate = new DateTime(2026, 1, 5) };
        Assert.False(DriverVersion.IsNewer(offer, installed));
        Assert.True(DriverVersion.IsNewer(offer with { DriverVersion = "3.0.6.0" }, installed));
        Assert.False(DriverVersion.IsNewer(offer with { DriverVersion = "3.0.6.0", DriverDate = new DateTime(2024, 1, 1) }, installed));
    }
}
