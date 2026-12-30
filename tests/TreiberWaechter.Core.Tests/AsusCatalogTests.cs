using TreiberWaechter.Core;
using Xunit;

namespace TreiberWaechter.Core.Tests;

public class AsusCatalogTests
{
    private const string Sha = "E10D2CEA0405574299E80CB5E11E9FE6F7170C047688AF19637C7D2802CDC480";

    private static string Json(string path, string devices, string sha = Sha) => $$$"""
        {"Status":"SUCCESS","Result":{"Count":1,"Obj":[{"Name":"Networking","Files":[{"Version":"V24.70.0.3","Title":"Intel WLAN Driver",
        "ReleaseDate":"2026/10/12","IsRelease":"1","DownloadUrl":{"Global":"{{{path}}}","China":null},"HardwareInfoList":[{{{devices}}}],"sha256":"{{{sha}}}"}]}]}}
        """;

    private const string Wlan = """{"hardwareid":"PCI\\VEN_8086&DEV_2725&SUBSYS_00248086","date":"07-29-2026","version":"24.70.0.3"}""";
    private const string Bluetooth = """{"hardwareid":"USB\\VID_8087&PID_0032","date":"07-31-2026","version":"24.70.0.4"}""";
    private const string Firmware = """{"hardwareid":"UEFI\\RES_{1}","date":"07-31-2026","version":"1.0.0.0"}""";

    [Fact]
    public void Splits_package_by_driver_version_and_skips_firmware()
    {
        var packages = AsusCatalog.Parse(Json("/pub/ASUS/nb/a.exe", $"{Wlan},{Bluetooth},{Firmware}"));
        Assert.Equal(["24.70.0.3", "24.70.0.4"], packages.Select(p => p.DriverVersion).Order());
        var wlan = packages.Single(p => p.DriverVersion == "24.70.0.3");
        Assert.Equal(@"PCI\VEN_8086&DEV_2725&SUBSYS_00248086", Assert.Single(wlan.HardwareIds));
        Assert.Equal("https://dlcdnets.asus.com/pub/ASUS/nb/a.exe", wlan.Url);
        Assert.Equal(new DateTime(2026, 7, 29), wlan.DriverDate);
        Assert.Equal(new DateTime(2026, 10, 12), wlan.ReleaseDate);
        Assert.Equal(2, packages.Select(p => p.Id).Distinct().Count());
    }

    [Fact]
    public void Rejects_foreign_server_missing_hash_and_missing_devices()
    {
        Assert.Empty(AsusCatalog.Parse(Json("https://example.com/a.exe", Wlan)));
        Assert.Empty(AsusCatalog.Parse(Json("/pub/a.exe", Wlan, "")));
        Assert.Empty(AsusCatalog.Parse(Json("/pub/a.exe", "")));
        Assert.Empty(AsusCatalog.Parse("""{"Status":"FAIL","Message":"FAIL","Result":null}"""));
    }

    [Theory]
    [InlineData("X515EA", "VivoBook_ASUSLaptop X515EA_X515EA", "X515EA")]
    [InlineData("", "ROG Zephyrus G14 GA402RJ_GA402RJ", "GA402RJ")]
    [InlineData("X515EA&x=1", "System Product Name?", null)]
    public void Finds_model_name(string board, string model, string? expected) =>
        Assert.Equal(expected, AsusCatalog.ModelNames(board, model).FirstOrDefault());

    [Fact]
    public void Finds_archive_across_buffer_boundary()
    {
        byte[] signature = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00];
        foreach (var at in new[] { 0, 5000, (1 << 20) - 3, (1 << 20) + 9 })
        {
            var data = new byte[at + 100];
            signature.CopyTo(data, at);
            Assert.Equal(at, AsusCatalog.FindArchive(new MemoryStream(data)));
        }
        Assert.Equal(-1, AsusCatalog.FindArchive(new MemoryStream(new byte[3000])));
    }
}
