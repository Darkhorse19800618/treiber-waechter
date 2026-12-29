using TreiberWaechter.Core;
using Xunit;

namespace TreiberWaechter.Core.Tests;

public class DellCatalogTests
{
    private const string Xml = """
        <?xml version="1.0" encoding="utf-16"?>
        <Manifest baseLocation="downloads.dell.com" version="26.06.12">
          <InventoryComponent path="FOLDER1/1/InvColPC.exe" />
          <SoftwareComponent schemaVersion="2.0" packageID="025D7" releaseID="025D7" hashMD5="6ca1a71bbaa8a53f3509858d3b39033f" path="FOLDER12660163M/4/Intel-ISS_025D7_WIN64_3.11.100.7733_A00_02.EXE" releaseDate="March 31, 2026" vendorVersion="3.11.100.7733" dellVersion="A00" packageType="LW64" size="11003752">
            <Name><Display lang="en"><![CDATA[Intel Integrated Sensor Solution Driver,3.11.100.7733,A00]]></Display></Name>
            <ComponentType value="DRVR"><Display lang="en"><![CDATA[Driver]]></Display></ComponentType>
            <SupportedDevices>
              <Device componentID="103834" embedded="false">
                <PCIInfo deviceID="7745" vendorID="8086" subDeviceID="" subVendorID="" />
                <PCIInfo deviceID="a0fc" vendorID="8086" subDeviceID="0B1A" subVendorID="1028" />
                <Display lang="en"><![CDATA[Intel Integrated Sensor Solution Driver]]></Display>
              </Device>
            </SupportedDevices>
            <SupportedOperatingSystems>
              <OperatingSystem osCode="W10P4" osVendor="Microsoft" osArch="x64"><Display lang="en"><![CDATA[Windows 10]]></Display></OperatingSystem>
            </SupportedOperatingSystems>
            <SupportedSystems><Brand key="58" prefix="DPL"><Model systemID="0CF4"><Display><![CDATA[x]]></Display></Model></Brand></SupportedSystems>
          </SoftwareComponent>
          <SoftwareComponent packageID="X1" releaseID="X1" hashMD5="6ca1a71bbaa8a53f3509858d3b39033f" path="F/1/App.EXE" vendorVersion="1.0.0.0">
            <ComponentType value="APAC" />
            <SupportedDevices><Device><PCIInfo deviceID="7745" vendorID="8086" /></Device></SupportedDevices>
            <SupportedOperatingSystems><OperatingSystem osCode="W10P4" osArch="x64" /></SupportedOperatingSystems>
            <SupportedSystems><Brand><Model systemID="0CF4" /></Brand></SupportedSystems>
          </SoftwareComponent>
        </Manifest>
        """;

    [Fact]
    public void Treiber_fuer_Modell_und_Windows()
    {
        var list = DellCatalog.Parse(new StringReader(Xml), "0CF4", 19045);
        var p = Assert.Single(list);
        Assert.Equal("025D7", p.Id);
        Assert.Equal("Intel Integrated Sensor Solution Driver", p.Title);
        Assert.Equal("3.11.100.7733", p.DriverVersion);
        Assert.Equal("https://downloads.dell.com/FOLDER12660163M/4/Intel-ISS_025D7_WIN64_3.11.100.7733_A00_02.EXE", p.Url);
        Assert.Equal([@"PCI\VEN_8086&DEV_7745", @"PCI\VEN_8086&DEV_A0FC&SUBSYS_0B1A1028"], p.HardwareIds);
        Assert.Equal(new DateTime(2026, 3, 31), p.ReleaseDate!.Value.Date);
    }

    [Fact]
    public void Anderes_Modell_oder_Windows_passt_nicht()
    {
        Assert.Empty(DellCatalog.Parse(new StringReader(Xml), "0AAA", 19045));
        Assert.Empty(DellCatalog.Parse(new StringReader(Xml), "0CF4", 26100));
        Assert.Single(DellCatalog.Parse(new StringReader(Xml.Replace("W10P4", "W11TM")), "0CF4", 26100));
    }

    [Fact]
    public void Nur_Dell_Server() =>
        Assert.Empty(DellCatalog.Parse(new StringReader(Xml.Replace("baseLocation=\"downloads.dell.com\"", "baseLocation=\"evil.example\"")), "0CF4", 19045));
}
