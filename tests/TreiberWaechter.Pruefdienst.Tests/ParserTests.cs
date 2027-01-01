using TreiberWaechter.Pruefdienst;

namespace TreiberWaechter.Pruefdienst.Tests;

public class InfParserTests
{
    private const string Inf = """
        ; Beispiel-INF
        [Version]
        Signature   = "$Windows NT$"
        Class       = Display
        Provider    = %NVIDIA%
        CatalogFile = nv_dispi.cat
        DriverVer   = 12/01/2026, 32.0.15.6636 ; Kommentar

        [Manufacturer]
        %NVIDIA% = NVIDIA_Devices, NTamd64.10.0...17098, NTarm64

        [NVIDIA_Devices.NTamd64.10.0...17098]
        %NVIDIA_DEV.2504% = Section001, PCI\VEN_10DE&DEV_2504
        %NVIDIA_DEV.2504.397D.1462% = Section001, PCI\VEN_10DE&DEV_2504&SUBSYS_397D1462
        "Text; mit Semikolon" = Section002, PCI\VEN_10DE&DEV_2487, \
            PCI\VEN_10DE&DEV_2487&REV_A1

        [NVIDIA_Devices.NTarm64]
        %NVIDIA_DEV.9999% = Section009, PCI\VEN_10DE&DEV_9999

        [Strings]
        NVIDIA = "NVIDIA"
        """;

    [Fact]
    public void Reads_version_provider_and_catalog()
    {
        var info = InfParser.Parse(Inf);
        Assert.Equal("NVIDIA", info.Provider);
        Assert.Equal(new DateTime(2026, 12, 1), info.DriverDate);
        Assert.Equal("32.0.15.6636", info.DriverVersion);
        Assert.Equal("nv_dispi.cat", info.CatalogFile);
        Assert.Equal("Display", info.Class);
    }

    [Fact]
    public void Collects_only_x64_hardware_ids_including_continuation_lines()
    {
        var ids = InfParser.Parse(Inf).HardwareIds;
        Assert.Contains("PCI\\VEN_10DE&DEV_2504", ids);
        Assert.Contains("PCI\\VEN_10DE&DEV_2504&SUBSYS_397D1462", ids);
        Assert.Contains("PCI\\VEN_10DE&DEV_2487", ids);
        Assert.Contains("PCI\\VEN_10DE&DEV_2487&REV_A1", ids);
        Assert.DoesNotContain("PCI\\VEN_10DE&DEV_9999", ids);
    }

    [Fact]
    public void Undecorated_models_section_is_used()
    {
        var info = InfParser.Parse("""
            [Version]
            DriverVer=3/7/2026,1168.31.50.603
            CatalogFile.NTamd64=rt640x64.cat
            [Manufacturer]
            %Realtek%=Realtek
            [Realtek]
            %RTL8168.DeviceDesc%=RTL8168.ndi, PCI\VEN_10EC&DEV_8168
            """);
        Assert.Equal(["PCI\\VEN_10EC&DEV_8168"], info.HardwareIds);
        Assert.Equal("rt640x64.cat", info.CatalogFile);
        Assert.Equal(new DateTime(2026, 3, 7), info.DriverDate);
    }
}

public class UpdateCatalogParserTests
{
    private const string Id = "0a1b2c3d-1111-2222-3333-444455556666";

    private static readonly string Html = $"""
        <table class="resultsBorderSpacing">
        <tr id="headerRow"><td>Title</td></tr>
        <tr id="{Id}_R1">
          <td class="resultsbottomBorder resultspadding" id="{Id}_C0_R1"><img src="x.gif"/></td>
          <td class="resultsbottomBorder resultspadding" id="{Id}_C1_R1">
            <a id='{Id}_link' href="javascript:void(0);">NVIDIA - Display - 32.0.15.6636</a>
          </td>
          <td class="resultsbottomBorder resultspadding" id="{Id}_C2_R1">Windows 11 Client, version 24H2 and later, Servicing Drivers</td>
          <td class="resultsbottomBorder resultspadding" id="{Id}_C3_R1">Drivers (Display)</td>
          <td class="resultsbottomBorder resultspadding" id="{Id}_C4_R1">12/2/2026</td>
          <td class="resultsbottomBorder resultspadding" id="{Id}_C5_R1">32.0.15.6636</td>
          <td class="resultsbottomBorder resultspadding" id="{Id}_C6_R1"><span id="{Id}_size">804.3 MB</span></td>
        </tr>
        </table>
        """;

    [Fact]
    public void Parses_result_rows()
    {
        var hit = Assert.Single(UpdateCatalogClient.ParseSearch(Html));
        Assert.Equal(Id, hit.UpdateId);
        Assert.Equal("NVIDIA - Display - 32.0.15.6636", hit.Title);
        Assert.Contains("Windows 11", hit.Products);
        Assert.Equal("Drivers (Display)", hit.Classification);
        Assert.Equal(new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc), hit.LastUpdated);
        Assert.Equal("804.3 MB", hit.Size);
    }

    [Fact]
    public void Parses_download_urls()
    {
        var js = """
            var downloadInformation = new Array();
            downloadInformation[0] = new Object();
            downloadInformation[0].files[0].url = 'https://catalog.s.download.windowsupdate.com/d/msdownload/update/driver/drvs/2026/12/abc_def.cab';
            downloadInformation[0].files[0].fileName = 'abc_def.cab';
            """;
        Assert.Equal(["https://catalog.s.download.windowsupdate.com/d/msdownload/update/driver/drvs/2026/12/abc_def.cab"],
            UpdateCatalogClient.ParseDownloadUrls(js));
    }

    [Fact]
    public void Download_host_is_on_the_client_allowlist() =>
        Assert.True(TreiberWaechter.Core.CatalogRules.IsAllowedUrl("https://catalog.s.download.windowsupdate.com/d/msdownload/x.cab"));
}

public class DeviceIdQueryTests
{
    [Fact]
    public void Device_file_lines_become_search_terms()
    {
        string[] lines =
        [
            "Display\t32.0.16.2147\tPCI\\VEN_10DE&DEV_2504&SUBSYS_40741458&REV_A1 | PCI\\VEN_10DE&DEV_2504&SUBSYS_40741458 | PCI\\VEN_10DE&DEV_2504&CC_030000",
            "MEDIA\t6.0.9600.1\tHDAUDIO\\FUNC_01&VEN_10EC&DEV_0897&SUBSYS_1462EC56&REV_1001 | HDAUDIO\\FUNC_01&VEN_10EC&DEV_0897&SUBSYS_1462EC56",
            "Net\t1.0\tUSB\\VID_2357&PID_013F&REV_0200 | USB\\VID_2357&PID_013F",
            "System\t2.2\tACPI\\VEN_AMDI&DEV_0030 | ACPI\\AMDI0030 | *AMDI0030",
            "System\t10.0\tACPI\\VEN_PNP&DEV_0A08 | ACPI\\PNP0A08 | *PNP0A08",
            "\t-\tLOGITECH_RAW_PDO",
            "System\t8.3\tACPI\\VEN_INT&DEV_3400 | ACPI\\INT3400 | *INT3400",
            "Camera\t30.1\tVIDEO\\VEN_8086&DEV_5916&SUBSYS_39E617AA&REV_02&INT3470 | VIDEO\\VEN_8086&DEV_5916&SUBSYS_39E617AA&INT3470",
        ];
        Assert.Equal(
            ["VEN_10DE&DEV_2504&SUBSYS_40741458", "VEN_10DE&DEV_2504", "VEN_10EC&DEV_0897&SUBSYS_1462EC56", "VEN_10EC&DEV_0897", "VID_2357&PID_013F", "AMDI0030", "INT3400", "VEN_8086&DEV_5916&SUBSYS_39E617AA", "VEN_8086&DEV_5916"],
            DeviceIdQueries.FromFile(lines));
    }
}

public class NvidiaClientTests
{
    [Fact]
    public void Parses_driver_lookup_answer()
    {
        const string json = """
            { "MethodCalled": "x", "DriverAttributes": { "ID": 288950, "Name": "GeForce Game Ready Driver", "ReleaseDateTime": "2026-12-01T00:00:00+0000",
              "Version": "621.47", "IsBeta": 0, "IsWHQL": 1,
              "DownloadURL": "https:\/\/international-gfe.download.nvidia.com\/Windows\/621.47\/621.47-desktop-win10-win11-64bit-international-dch-whql-g.exe",
              "DownloadURLAdmin": "https:\/\/us.download.nvidia.com\/Windows\/621.47\/621.47-desktop-win10-win11-64bit-international-dch-whql.exe" } }
            """;
        var d = NvidiaClient.Parse(json)!;
        Assert.Equal("621.47", d.Version);
        Assert.Equal("https://us.download.nvidia.com/Windows/621.47/621.47-desktop-win10-win11-64bit-international-dch-whql.exe", d.DownloadUrl);
        Assert.True(d.IsWhql);
        Assert.False(d.IsBeta);
        Assert.Equal(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), d.ReleaseUtc);
        Assert.Null(NvidiaClient.Parse("""{ "DriverAttributes": null }"""));
    }

    [Fact]
    public void Parses_driver_search_and_marks_betas()
    {
        const string json = """
            { "Success": "2", "IDS": [
              { "downloadInfo": { "Success": "1", "Version": "625.10", "IsBeta": "1", "IsWHQL": "0", "Name": "GeForce%20Game%20Ready%20Driver", "ReleaseDateTime": "Tue Dec 15, 2026",
                "DownloadURL": "https://us.download.nvidia.com/Windows/625.10/625.10-desktop.exe" } },
              { "downloadInfo": { "Success": "1", "Version": "621.47", "IsBeta": "0", "IsWHQL": "1", "Name": "x", "ReleaseDateTime": "Tue Dec 01, 2026", "DownloadURL": "https://us.download.nvidia.com/b.exe" } } ] }
            """;
        var found = NvidiaClient.ParseSearch(json);
        Assert.Equal([true, false], found.Select(d => d.IsBeta));
        Assert.Equal("GeForce Game Ready Driver", found[0].Name);
        Assert.Equal(new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc), found[0].ReleaseUtc);
        // So antwortet NVIDIA, wenn es gerade keine Beta gibt (abgerufen am 01.01.2027).
        Assert.Empty(NvidiaClient.ParseSearch("""{ "Success": "0", "IDS": [ {} ] }"""));
        Assert.Empty(NvidiaClient.ParseSearch("""{ "Success": "0" }"""));
    }

    [Fact]
    public void Only_betas_newer_than_the_released_driver_count()
    {
        BetaPackage Beta(string version) => new("NVIDIA", version, version, $"https://us.download.nvidia.com/{version}.exe");
        BetaPackage[] betas = [Beta("621.35"), Beta("621.60"), Beta("621.60"), Beta("unlesbar")];
        Assert.Equal(["621.60"], BetaPackage.Worthwhile(betas, ["617.42", "621.47"]).Select(b => b.Version));
        Assert.Equal(["621.35", "621.60"], BetaPackage.Worthwhile(betas, []).Select(b => b.Version));
    }

    [Fact]
    public void Maintained_beta_list_is_valid()
    {
        var list = System.Text.Json.JsonSerializer.Deserialize<List<BetaPackage>>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "beta.json")), TreiberWaechter.Core.Json.Options)!;
        Assert.All(list, b =>
        {
            Assert.True(TreiberWaechter.Core.CatalogRules.IsAllowedUrl(b.Url));
            Assert.NotNull(TreiberWaechter.Core.DriverVersion.Parse(b.Version));
            Assert.NotNull(b.ReleasedUtc);
        });
    }
}

public class SearchByNameTests
{
    private static CatalogHit Hit(string id, string title, string products, int day) =>
        new(id, title, products, "Drivers", new DateTime(2026, 5, day), "", "");

    [Fact]
    public void Keeps_newest_per_title_and_windows_and_drops_extras()
    {
        CatalogHit[] hits =
        [
            Hit("a", "ELAN Mouse Driver Update (1.0.0.1)", "Windows 11 Client, version 25H2 and later", 3),
            Hit("b", "ELAN Mouse Driver Update (1.0.0.1)", "Windows 11 Client, version 24H2 and later", 2),
            Hit("c", "ELAN Mouse Driver Update (1.0.0.1)", "Windows 10, Vibranium and later", 1),
            Hit("d", "ELAN SoftwareComponent Driver Update (2.0.0.0)", "Windows 10", 4),
            Hit("e", "ELAN Mouse Driver Update (0.9.0.0)", "Windows 7", 4),
        ];
        Assert.Equal(["a", "c"], HitFilter.Newest(hits, byName: true).Select(h => h.UpdateId).Order());
        Assert.Equal(5, HitFilter.Newest(hits, byName: false).Count());
    }

    [Theory]
    [InlineData("%I% = Intel, NTamd64.10.0.1..22000", 22000)]
    [InlineData("%I% = Intel, NTamd64.10.0.1..17763, NTamd64.10.0.1..22000", 19045)]
    [InlineData("%I% = Intel, NTamd64.10.0", 19045)]
    [InlineData("%I% = Intel", 19045)]
    [InlineData("%I% = Intel, NTamd64.10.0.3..20348", null)]
    [InlineData("%I% = Intel, NTarm64.10.0.1..22000", null)]
    public void Reads_minimum_windows_build(string line, int? expected) =>
        Assert.Equal(expected, InfParser.MinOsBuild($"[Manufacturer]\n{line}\n"));

    [Theory]
    [InlineData("PRO1000/Winx64/NDIS68/e1d.inf", 19045, 21999)]
    [InlineData("PRO1000\\Winx64\\W11\\e1d.inf", 22000, null)]
    [InlineData("PRO1000/Winx64/WS2022/e1d.inf", null, null)]
    [InlineData("PRO1000/Winx64/WS2025/e1d.inf", null, null)]
    public void Intel_folder_decides_windows_version(string path, int? min, int? max)
    {
        var range = IntelClient.WindowsRange(path);
        Assert.Equal(min, range?.Min);
        Assert.Equal(max, range?.Max);
    }

    [Fact]
    public void Intel_catalog_yields_newest_network_zip()
    {
        const string json = """
            [{"Name":"WLAN","Version":"24","DisplayReleaseDate":"2026-12-08T07:00:00Z","Components":[{"Category":"Wireless"}],"Files":[{"Url":"https://downloadmirror.intel.com/1/wifi.zip"}]},
             {"Name":"LAN 11","Version":"31.3","DisplayReleaseDate":"2026-10-16T07:00:00Z","Components":[{"Category":"LAN"}],"Files":[{"Url":"https://downloadmirror.intel.com/2/Wired_driver_31.3_x64.zip","Sha1":"08657635F1BDF027E4C9DD242E115A1A85D0BA68"}]},
             {"Name":"LAN 10","Version":"31.3","DisplayReleaseDate":"2026-10-15T07:00:00Z","Components":[{"Category":"LAN"}],"Files":[{"Url":"https://downloadmirror.intel.com/3/Wired_driver_31.3_x64.zip"}]},
             {"Name":"Suite","Version":"50","Components":[{"Category":"LAN"}],"Files":[{"Url":"https://downloadmirror.intel.com/4/Killer.exe"},{"Url":"https://example.com/x.zip"}]}]
            """;
        var package = Assert.Single(IntelClient.Parse(json));
        Assert.Equal("https://downloadmirror.intel.com/2/Wired_driver_31.3_x64.zip", package.Url);
        Assert.Equal("08657635F1BDF027E4C9DD242E115A1A85D0BA68", package.Sha1);
    }
}
