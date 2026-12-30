using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TreiberWaechter.Core;

namespace TreiberWaechter.Core.Tests;

public class SelfUpdateTests
{
    private const string Prefix = "https://github.com/x/y/releases/download/";
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    private static ProgramRelease Release(string version = "0.6.1") => new()
    {
        Version = version, Url = Prefix + "v0.6.1/a.zip", Sha256 = new string('a', 64), Size = 100,
    };

    private ProgramRelease Verify(string json) => ProgramReleaseSignature.Verify(json, _key.ExportSubjectPublicKeyInfoPem(), Prefix);

    [Fact]
    public void Signed_release_is_accepted() =>
        Assert.Equal("0.6.1", Verify(ProgramReleaseSignature.Sign(Release(), _key)).Version);

    [Fact]
    public void Foreign_key_is_rejected()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<CatalogException>(() => Verify(ProgramReleaseSignature.Sign(Release(), other)));
    }

    [Fact]
    public void Changed_data_is_rejected()
    {
        var signed = JsonSerializer.Deserialize<SignedProgramRelease>(ProgramReleaseSignature.Sign(Release(), _key), Json.Options)!;
        var data = Encoding.UTF8.GetString(Convert.FromBase64String(signed.Data)).Replace("0.6.1", "0.6.2");
        var forged = signed with { Data = Convert.ToBase64String(Encoding.UTF8.GetBytes(data)) };
        Assert.Throws<CatalogException>(() => Verify(JsonSerializer.Serialize(forged, Json.Options)));
    }

    [Fact]
    public void Signature_made_for_the_driver_list_is_rejected()
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(Release(), Json.Compact);
        var json = JsonSerializer.Serialize(new SignedProgramRelease(Convert.ToBase64String(data), Convert.ToBase64String(CatalogSignature.Sign(data, _key))), Json.Options);
        Assert.Throws<CatalogException>(() => Verify(json));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"data\":\"?\",\"signature\":\"?\"}")]
    [InlineData("null")]
    public void Garbage_is_rejected(string json) => Assert.Throws<CatalogException>(() => Verify(json));

    [Fact]
    public void Implausible_details_are_rejected_even_when_signed()
    {
        foreach (var bad in new[]
                 {
                     Release() with { Url = "https://evil.example/a.zip" }, Release() with { Url = Prefix + "../../../../evil/a.zip" },
                     Release() with { Sha256 = "abc" }, Release() with { Size = 0 }, Release("0.6"), Release("..\\0.6.1"),
                 })
            Assert.Throws<CatalogException>(() => Verify(ProgramReleaseSignature.Sign(bad, _key)));
    }

    [Theory]
    [InlineData("0.6.0", true)]
    [InlineData("0.5.10", true)]
    [InlineData("0.6.1", false)]
    [InlineData("0.10.0", false)]
    public void Only_newer_versions_are_installed(string current, bool install) =>
        Assert.Equal(install, SelfUpdateRules.WhyNot(Release(), current, new(), 19045, manual: false) is null);

    [Fact]
    public void Version_that_failed_twice_is_only_retried_by_hand()
    {
        var state = new SelfUpdateState();
        for (var i = 0; i < 2; i++)
        {
            Assert.Null(SelfUpdateRules.WhyNot(Release(), "0.6.0", state, 19045, manual: false));
            (state, var entry) = SelfUpdateRules.Reconcile(state with { PendingVersion = "0.6.1", PendingFrom = "0.6.0" }, "0.6.0", "Grund");
            Assert.Equal(HistoryKind.Fehlgeschlagen, entry!.Kind);
        }
        Assert.NotNull(SelfUpdateRules.WhyNot(Release(), "0.6.0", state, 19045, manual: false));
        Assert.Null(SelfUpdateRules.WhyNot(Release(), "0.6.0", state, 19045, manual: true));
        Assert.Null(SelfUpdateRules.WhyNot(Release("0.6.2"), "0.6.0", state, 19045, manual: false));
    }

    [Fact]
    public void Successful_switch_is_reported_once()
    {
        var (state, entry) = SelfUpdateRules.Reconcile(new() { PendingVersion = "0.6.1", PendingFrom = "0.6.0" }, "0.6.1", null);
        Assert.Equal(HistoryKind.Installiert, entry!.Kind);
        Assert.Null(SelfUpdateRules.Reconcile(state, "0.6.1", null).Entry);
    }
}
