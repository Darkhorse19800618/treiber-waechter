using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;

namespace TreiberWaechter.Core.Tests;

public sealed class KnownProblemTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    private sealed class Problems : IKnownProblemSource
    {
        public List<KnownProblem> List { get; } = [];
        public bool Fail { get; set; }
        public Task<IReadOnlyList<KnownProblem>> LoadAsync(bool online, CancellationToken ct) =>
            Fail ? throw new HttpRequestException("404") : Task.FromResult<IReadOnlyList<KnownProblem>>(List.ToList());
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("tw-probleme").FullName;
    private readonly FakeInventory _inventory = new();
    private readonly FakeSource _source;
    private readonly Problems _problems = new();
    private readonly HistoryStore _history;
    private readonly JsonFileStore<EngineState> _state;
    private readonly UpdateEngine _engine;

    public KnownProblemTests()
    {
        _source = new FakeSource(_inventory);
        _history = new HistoryStore(Path.Combine(_dir, "v.jsonl"));
        _state = new JsonFileStore<EngineState>(Path.Combine(_dir, "z.json"), () => new EngineState());
        _engine = new UpdateEngine(_inventory, [_source], new FakeBackup(_inventory), new FakeConditions(),
            new JsonFileStore<Settings>(Path.Combine(_dir, "s.json"), () => new Settings { WaitDays = 0 }), _state, _history,
            new FakeTimeProvider(Now), TimeSpan.Zero) { KnownProblems = _problems };
        AddDevice("GPU", "PCI\\VEN_10DE&DEV_2B85");
        AddOffer("U2", "2.0.0.0", "PCI\\VEN_10DE&DEV_2B85");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private void AddDevice(string id, string hardwareId) => _inventory.Devices.Add(new DeviceInfo
    {
        InstanceId = id, Name = id, DeviceClass = "Display", HardwareIds = [hardwareId],
        Driver = new InstalledDriver { Version = "1.0.0.0", Date = new DateTime(2025, 1, 1), IsSigned = true, InfName = "oem3.inf" },
    });

    private void AddOffer(string id, string version, string hardwareId) => _source.Offers.Add(new DriverOffer
    {
        SourceId = "wu", OfferId = id, Title = version, HardwareId = hardwareId, DriverVersion = version,
        DriverDate = new DateTime(2026, 10, 1), PublishedAt = new DateTime(2026, 10, 1),
    });

    private static KnownProblem Problem(string version, string prefix = "PCI\\VEN_10DE&DEV_2B", string id = "p1") => new()
    {
        Id = id, Text = "Schwarzer Bildschirm.", Url = "https://example.com/", Confirmed = true, HardwareIds = [prefix], MinVersion = version, MaxVersion = version,
    };

    private Task<string> Run() => _engine.RunCycleAsync(false, CancellationToken.None);
    private DeviceStatusDto Dto(string id = "GPU") => _engine.Status.Devices.Single(d => d.InstanceId == id);

    [Fact]
    public async Task Problematic_version_is_shown_but_not_installed_and_announced_once()
    {
        _problems.List.Add(Problem("2.0.0.0"));

        Assert.Equal("1 mit bekanntem Problem, bitte entscheiden.", await Run());
        await Run();

        Assert.Empty(_source.Installed);
        Assert.Equal(DeviceState.BekanntesProblem, Dto().State);
        Assert.Contains("Schwarzer Bildschirm", Dto().OfferProblem!.Text);
        Assert.Contains("offiziell bestätigt", Dto().OfferProblem!.Text);
        Assert.Single(_history.ReadLatest(50), h => h.Kind == HistoryKind.Hinweis);
    }

    [Fact]
    public async Task User_can_install_despite_the_warning_but_install_all_does_not()
    {
        _problems.List.Add(Problem("2.0.0.0"));
        await Run();

        _engine.Approve("wu:U2");
        await Run();
        Assert.Empty(_source.Installed);

        _engine.Approve("wu:U2", despiteProblem: true);
        Assert.Equal("1 installiert.", await Run());
        // Selbst entschieden: keine zweite Meldung zum nun installierten Treiber, aber weiterhin sichtbar.
        await Run();
        Assert.NotNull(Dto().InstalledProblem);
        Assert.DoesNotContain(_history.ReadLatest(50), h => h.Message.StartsWith("Zum installierten Treiber"));
    }

    [Fact]
    public async Task Approval_given_before_the_warning_does_not_count()
    {
        _engine.Approve("wu:U2");
        _problems.List.Add(Problem("2.0.0.0"));
        await Run();
        Assert.Empty(_source.Installed);
        Assert.Equal(DeviceState.BekanntesProblem, Dto().State);
    }

    [Fact]
    public async Task Prefers_older_version_without_known_problem()
    {
        AddOffer("U1", "1.5.0.0", "PCI\\VEN_10DE&DEV_2B85");
        _problems.List.Add(Problem("2.0.0.0"));
        await Run();
        Assert.Equal("1.5.0.0", Assert.Single(_source.Installed).DriverVersion);
    }

    [Fact]
    public async Task Other_devices_and_versions_are_not_affected()
    {
        _problems.List.Add(Problem("2.0.0.0", "PCI\\VEN_10DE&DEV_26"));
        _problems.List.Add(Problem("2.0.0.1", id: "p2"));
        Assert.Equal("1 installiert.", await Run());
        Assert.Null(Dto().OfferProblem);
    }

    [Fact]
    public async Task Package_shared_with_an_affected_device_is_held_for_all_devices()
    {
        AddDevice("GPU-alt", "PCI\\VEN_10DE&DEV_1111");
        AddOffer("U2", "2.0.0.0", "PCI\\VEN_10DE&DEV_1111");
        _problems.List.Add(Problem("2.0.0.0"));
        await Run();
        Assert.Empty(_source.Installed);
        Assert.Equal(DeviceState.BekanntesProblem, Dto("GPU-alt").State);
    }

    [Fact]
    public async Task Installed_driver_with_known_problem_is_reported_once()
    {
        _source.Offers.Clear();
        _problems.List.Add(Problem("1.0.0.0"));
        await Run();
        await Run();
        Assert.Equal(DeviceState.Aktuell, Dto().State);
        Assert.NotNull(Dto().InstalledProblem);
        Assert.Single(_history.ReadLatest(50), h => h.Message.StartsWith("Zum installierten Treiber"));
    }

    [Fact]
    public async Task Excluding_the_version_clears_the_warning()
    {
        _problems.List.Add(Problem("2.0.0.0"));
        await Run();
        _engine.Exclude("GPU", "wu:U2");
        Assert.Null(Dto().OfferProblem);
        Assert.Equal(DeviceState.Aktuell, Dto().State);
        Assert.Equal("Alle Treiber sind aktuell.", await Run());
    }

    [Fact]
    public async Task Missing_list_does_not_stop_updates()
    {
        _problems.Fail = true;
        Assert.Equal("1 installiert.", await Run());
        Assert.Contains(_history.ReadLatest(50), h => h.Message.Contains("ohne Warnungen geprüft"));
    }

    [Fact]
    public async Task Store_verifies_signature_filters_windows_and_keeps_newest_list()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = key.ExportSubjectPublicKeyInfoPem();
        string List(ECDsa k, int day, string id) => KnownProblemSignature.Sign(new KnownProblemList
        {
            CreatedUtc = new DateTime(2026, 12, day, 0, 0, 0, DateTimeKind.Utc),
            Problems = [Problem("1.0", id: id), Problem("1.0", id: "win10") with { MaxOsBuild = 19045 }],
        }, k);
        var served = List(key, 10, "neu");
        var store = new KnownProblemStore(Path.Combine(_dir, "p.json"), 26100, _ => served is null ? throw new HttpRequestException("weg") : Task.FromResult(served), pem);

        Assert.Empty(await store.LoadAsync(online: false, CancellationToken.None));
        Assert.Equal("neu", Assert.Single(await store.LoadAsync(true, CancellationToken.None)).Id);
        foreach (var bad in new[] { List(key, 9, "alt"), List(other, 11, "fremd"), "kaputt", null })
        {
            served = bad!;
            Assert.Equal("neu", Assert.Single(await store.LoadAsync(true, CancellationToken.None)).Id);
        }
        Assert.Equal("neu", Assert.Single(await store.LoadAsync(online: false, CancellationToken.None)).Id);

        served = List(other, 11, "fremd");
        var empty = new KnownProblemStore(Path.Combine(_dir, "q.json"), 26100, _ => Task.FromResult(served), pem);
        await Assert.ThrowsAsync<CatalogException>(() => empty.LoadAsync(true, CancellationToken.None));
    }

    [Fact]
    public void Maintained_list_is_valid_and_matches_real_devices()
    {
        var list = JsonSerializer.Deserialize<List<KnownProblem>>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "probleme.json")), Json.Options)!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        KnownProblemSignature.Sign(new KnownProblemList { Problems = list }, key); // wirft bei ungültigen Einträgen

        KnownProblem? Find(string hardwareId, string version, int build) => list.FirstOrDefault(p => p.AffectsWindows(build) &&
            p.Affects(new DeviceInfo { InstanceId = "x", Name = "x", HardwareIds = [hardwareId] }, version));
        Assert.Equal("nvidia-595.59", Find("PCI\\VEN_10DE&DEV_2504&SUBSYS_40741458", "32.0.15.9559", 26100)?.Id);
        Assert.Equal("nvidia-621.47", Find("PCI\\VEN_10DE&DEV_2B85&SUBSYS_00000000", "32.0.16.2147", 26100)?.Id);
        Assert.Null(Find("PCI\\VEN_10DE&DEV_2504&SUBSYS_40741458", "32.0.16.2147", 26100));
        Assert.Equal("amd-26.6.2-win10", Find("PCI\\VEN_1002&DEV_744C", "32.0.31021.1015", 19045)?.Id);
        Assert.Null(Find("PCI\\VEN_1002&DEV_744C", "32.0.31021.1015", 26100));
    }
}
