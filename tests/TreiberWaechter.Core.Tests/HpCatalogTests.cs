using TreiberWaechter.Core;
using Xunit;

namespace TreiberWaechter.Core.Tests;

public class HpCatalogTests
{
    private const string Xml = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <ImagePal>
          <Devices>
            <Device>
              <DeviceId>HDAUDIO\FUNC_01&amp;VEN_10EC&amp;DEV_0215&amp;SUBSYS_103C8549</DeviceId>
              <DriverDate>10/23/2025</DriverDate>
              <DriverVersion>6.0.9500.1</DriverVersion>
              <Solutions><UpdateInfo IdRef="sp170000" /></Solutions>
            </Device>
            <Device>
              <DeviceId>ACPI\HPIC000C</DeviceId>
              <DriverDate>09/17/2025</DriverDate>
              <DriverVersion>1.88.4838.0</DriverVersion>
              <Solutions><UpdateInfo IdRef="sp175010" /></Solutions>
            </Device>
            <Device>
              <DeviceId>PCI\VEN_8086&amp;DEV_9DC8</DeviceId>
              <DriverVersion>1.0.0.0</DriverVersion>
              <Solutions><UpdateInfo IdRef="sp99899" /></Solutions>
            </Device>
          </Devices>
          <Solutions>
            <UpdateInfo><Id>sp170000</Id><Name>Realtek Audio Driver</Name><Category>Driver - Audio</Category>
              <Url>ftp.hp.com/pub/softpaq/sp170001-170500/sp170000.exe</Url>
              <SHA256>CAABA1B931252436E0045541F8D6E3E80D68029313E78B84BB68B3357D9E6684</SHA256><Size>490600</Size><DateReleased>2026-11-01</DateReleased></UpdateInfo>
            <UpdateInfo><Id>sp175010</Id><Name>HP Application Driver</Name><Category>Driver - Enabling</Category>
              <Url>evil.example/sp175010.exe</Url>
              <SHA256>CAABA1B931252436E0045541F8D6E3E80D68029313E78B84BB68B3357D9E6684</SHA256></UpdateInfo>
            <UpdateInfo><Id>sp99899</Id><Name>HP Image Assistant</Name><Category>Software - System Management</Category>
              <Url>ftp.hp.com/pub/softpaq/sp99899.exe</Url>
              <SHA256>CAABA1B931252436E0045541F8D6E3E80D68029313E78B84BB68B3357D9E6684</SHA256></UpdateInfo>
          </Solutions>
        </ImagePal>
        """;

    [Fact]
    public void Nur_Treiber_von_HP_Servern()
    {
        var p = Assert.Single(HpCatalog.Parse(Xml));
        Assert.Equal("Realtek Audio Driver", p.Title);
        Assert.Equal("6.0.9500.1", p.DriverVersion);
        Assert.Equal("https://ftp.hp.com/pub/softpaq/sp170001-170500/sp170000.exe", p.Url);
        Assert.Equal([@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0215&SUBSYS_103C8549"], p.HardwareIds);
        Assert.Equal(new DateTime(2025, 10, 23), p.DriverDate);
    }

    [Fact]
    public void Referenzadressen()
    {
        var urls = HpCatalog.ReferenceUrls("8549", 19045, "22H2").ToList();
        Assert.Equal(["https://hpia.hpcloud.hp.com/ref/8549/8549_64_10.0.22h2.cab", "https://hpia.hpcloud.hp.com/ref/8549/8549_64_10.0.21h2.cab"], urls);
        Assert.StartsWith("https://hpia.hpcloud.hp.com/ref/8549/8549_64_11.0.24h2.cab", HpCatalog.ReferenceUrls("8549", 26100, "24H2").First());
        Assert.Equal("8549", HpCatalog.SystemId("8549"));
        Assert.Null(HpCatalog.SystemId("Base Board"));
        Assert.True(HpCatalog.IsHp("HP"));
        Assert.True(HpCatalog.IsHp("Hewlett-Packard"));
    }
}
