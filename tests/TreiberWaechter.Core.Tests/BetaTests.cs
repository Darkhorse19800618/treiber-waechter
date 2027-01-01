using Microsoft.Extensions.Time.Testing;

namespace TreiberWaechter.Core.Tests;

public sealed class BetaTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class Problems : IKnownProblemSource
    {
        public List<KnownProblem> List { get; } = [];
        public Task<IReadOnlyList<KnownProblem>> LoadAsync(bool online, CancellationToken ct) => Task.FromResult<IReadOnlyList<KnownProblem>>(List.ToList());
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("tw-beta").FullName;
    private readonly FakeInventory _inventory = new();
    private readonly FakeSource _source;
    private readonly Problems _problems = new();
    private readonly HistoryStore _history;
    private readonly JsonFileStore<EngineState> _state;
    private readonly UpdateEngine _engine;

    public BetaTests()
    {
        _source = new FakeSource(_inventory);
        _history = new HistoryStore(Path.Combine(_dir, "v.jsonl"));
        _state = new JsonFileStore<EngineState>(Path.Combine(_dir, "z.json"), () => new EngineState());
        _engine = new UpdateEngine(_inventory, [_source], new FakeBackup(_inventory), new FakeConditions(),
            new JsonFileStore<Settings>(Path.Combine(_dir, "s.json"), () => new Settings { WaitDays = 0 }), _state, _history,
            new FakeTimeProvider(Now), TimeSpan.Zero) { KnownProblems = _problems };
        _inventory.Devices.Add(new DeviceInfo
        {
            InstanceId = "GPU", Name = "GPU", DeviceClass = "Display", HardwareIds = ["HW"],
            Driver = new InstalledDriver { Version = "1.0.0.0", Date = new DateTime(2025, 1, 1), IsSigned = true, InfName = "oem3.inf" },
        });
        AddOffer("B3", "3.0.0.0", beta: true);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private void AddOffer(string id, string version, bool beta = false) => _source.Offers.Add(new DriverOffer
    {
        SourceId = "wu", OfferId = id, Title = version, HardwareId = "HW", DriverVersion = version, IsBeta = beta,
        DriverDate = new DateTime(2026, 10, 1), PublishedAt = new DateTime(2026, 10, 1),
    });

    private Task<string> Run() => _engine.RunCycleAsync(false, CancellationToken.None);
    private DeviceStatusDto Dto => _engine.Status.Devices.Single();

    [Fact]
    public async Task Beta_is_invisible_until_allowed()
    {
        Assert.Equal("Alle Treiber sind aktuell.", await Run());
        Assert.Null(Dto.OfferKey);
        Assert.False(Dto.BetaAllowed);
        Assert.DoesNotContain(_history.ReadLatest(10), h => h.Kind != HistoryKind.Geprueft);
    }

    [Fact]
    public async Task Allowed_beta_is_offered_but_only_installed_after_a_click_on_it()
    {
        _engine.AllowBeta("gpu", true);
        await Run();
        Assert.Empty(_source.Installed);
        Assert.Equal((DeviceState.FreigabeNoetig, true, true, "3.0.0.0"), (Dto.State, Dto.OfferIsBeta, Dto.BetaAllowed, Dto.OfferVersion));

        // „Alle installieren“ nimmt sie nicht mit.
        _engine.Approve("wu:B3");
        await Run();
        Assert.Empty(_source.Installed);

        // Nach dem Neueinlesen der Geräte bleibt die Kennzeichnung erhalten.
        await _engine.RefreshDevicesAsync(CancellationToken.None);
        Assert.True(Dto.OfferIsBeta);

        _engine.Approve("wu:B3", despiteProblem: true);
        await Run();
        Assert.Equal("B3", Assert.Single(_source.Installed).OfferId);
        Assert.False(Dto.OfferIsBeta);
    }

    [Fact]
    public async Task Released_version_goes_first_and_then_the_beta()
    {
        AddOffer("U2", "2.0.0.0");
        _engine.AllowBeta("GPU", true);
        await Run();
        Assert.Equal("U2", Assert.Single(_source.Installed).OfferId);
        await Run();
        Assert.Equal(("wu:B3", true), (Dto.OfferKey, Dto.OfferIsBeta));
        Assert.Single(_source.Installed);
    }

    [Fact]
    public async Task Waiting_released_version_mentions_the_beta()
    {
        AddOffer("U2", "2.0.0.0");
        _engine.SaveSettings(_engine.Settings with { Mode = UpdateMode.NachFreigabe, BetaDevices = ["GPU"] });
        await Run();
        Assert.Equal("wu:U2", Dto.OfferKey);
        Assert.Contains("Beta-Version 3.0.0.0", Dto.Note);
    }

    [Fact]
    public async Task Beta_goes_before_a_released_version_with_a_known_problem()
    {
        AddOffer("U2", "2.0.0.0");
        _problems.List.Add(new KnownProblem { Id = "p", Text = "Absturz.", Url = "https://example.com/", HardwareIds = ["HW"], MinVersion = "2.0.0.0", MaxVersion = "2.0.0.0" });
        _engine.AllowBeta("GPU", true);
        await Run();
        Assert.Equal("wu:B3", Dto.OfferKey);
        Assert.Empty(_source.Installed);
    }

    [Fact]
    public async Task Switching_off_removes_the_offer_and_an_open_approval()
    {
        _engine.AllowBeta("GPU", true);
        await Run();
        _engine.Approve("wu:B3", despiteProblem: true);
        _engine.AllowBeta("GPU", false);
        Assert.Equal((DeviceState.Aktuell, false, false), (Dto.State, Dto.OfferIsBeta, Dto.BetaAllowed));
        Assert.Null(Dto.OfferKey);
        Assert.Empty(_state.Load().ApprovedOffers);
        _engine.AllowBeta("GPU", true);
        await Run();
        Assert.Empty(_source.Installed);
    }

    [Fact]
    public void Saving_the_settings_window_keeps_changes_made_elsewhere()
    {
        var opened = _engine.Settings;
        _engine.AllowBeta("GPU", true);
        _engine.Exclude("DRUCKER", null);
        _engine.SaveSettingsFromUi(opened with { WaitDays = 3 });
        Assert.Equal(3, _engine.Settings.WaitDays);
        Assert.Equal(["GPU"], _engine.Settings.BetaDevices);
        Assert.Single(_engine.Settings.Exclusions);
    }
}
