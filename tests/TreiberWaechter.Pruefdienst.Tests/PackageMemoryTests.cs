using TreiberWaechter.Core;

namespace TreiberWaechter.Pruefdienst.Tests;

public class PackageMemoryTests
{
    private static readonly DateTime Now = new(2027, 1, 20, 0, 0, 0, DateTimeKind.Utc);
    private const string A = "11111111-1111-1111-1111-111111111111", B = "22222222-2222-2222-2222-222222222222";

    private static CatalogEntry Entry(string update) => new()
    {
        Id = $"muc2-{update}-x", Vendor = "v", Title = "t", DriverVersion = "1.0", Url = "https://x/", Sha256 = "s", InfPath = "x.inf",
    };

    private static PackageMemory Memory(params (string Key, PackageRecord Record)[] records) =>
        new(records.ToDictionary(r => r.Key, r => r.Record), [Entry(B)], Now.AddDays(-1), "sperrliste-2", Now);

    [Fact]
    public void Unseen_packages_are_kept_only_for_the_grace_period()
    {
        var m = Memory((A, new() { LastSeenUtc = Now.AddDays(-13) }), (B, new() { LastSeenUtc = Now.AddDays(-15) }));
        Assert.True(m.MayKeepUnseen(A));
        Assert.False(m.MayKeepUnseen(B));
        Assert.True(m.MayKeepUnseen("unbekannt"));
        // Behalten verlängert die Frist nicht, nur ein echter Treffer.
        m.Remember(A, seen: false, checkedNow: false, 2);
        Assert.Equal(Now.AddDays(-13), m.Current[A].LastSeenUtc);
        m.Remember(A, seen: true, checkedNow: false, 5);
        Assert.Equal((Now, 5), (m.Current[A].LastSeenUtc, m.Current[A].MaxAgeYears));
    }

    [Fact]
    public void A_new_blocklist_forces_a_new_check()
    {
        var m = Memory((A, new() { Blocklist = "sperrliste-1" }), (B, new() { Blocklist = "sperrliste-2" }));
        Assert.False(m.IsChecked(A));
        Assert.True(m.IsChecked(B));
        Assert.False(m.IsChecked("unbekannt"));
        m.Remember(A, seen: true, checkedNow: false, 2);
        Assert.Equal("sperrliste-1", m.Current[A].Blocklist);
        m.Remember(A, seen: true, checkedNow: true, 2);
        Assert.Equal("sperrliste-2", m.Current[A].Blocklist);
    }

    [Fact]
    public void A_duplicate_is_needed_again_when_the_other_package_is_gone()
    {
        var covered = Memory((A, new() { DuplicateOf = [$"muc2-{B}-x"] }));
        Assert.True(covered.IsCoveredDuplicate(A, Entry(B).MinOsBuild));
        Assert.False(covered.LostItsDuplicate(A, Entry(B).MinOsBuild));
        var lost = Memory((A, new() { DuplicateOf = ["muc2-weg-x"] }));
        Assert.False(lost.IsCoveredDuplicate(A, Entry(B).MinOsBuild));
        Assert.True(lost.LostItsDuplicate(A, Entry(B).MinOsBuild));
        Assert.Equal(B, PackageMemory.UpdateIdOf(Entry(B)));
    }

    [Fact]
    public void The_same_package_for_Windows_10_and_Windows_11_is_no_duplicate()
    {
        var windows10 = Entry(A) with { Sha256 = "AA", InfPath = "x.inf", MinOsBuild = PackageMemory.MinOsBuildOf("Windows 10, version 22H2 and Later") };
        var windows11 = Entry(B) with { Sha256 = "AA", InfPath = "X.INF", MinOsBuild = PackageMemory.MinOsBuildOf("Windows 11 Client, version 24H2") };
        Assert.NotEqual(PackageMemory.ContentKey(windows10), PackageMemory.ContentKey(windows11));
        Assert.Equal(PackageMemory.ContentKey(windows11), PackageMemory.ContentKey(windows11 with { Id = "anderes", InfPath = "x.inf" }));
    }

    [Fact]
    public void A_package_for_Windows_10_is_loaded_again_when_only_Windows_11_is_covered()
    {
        // So stand es nach dem Lauf vom 01.01.2027 in gesehen.json; diese Pakete müssen von selbst zurückkommen.
        var memory = Memory((A, new() { DuplicateOf = [$"muc2-{B}-x"] }));
        var other = Entry(B).MinOsBuild == 19045 ? 22000 : 19045;
        Assert.False(memory.IsCoveredDuplicate(A, other));
        Assert.True(memory.LostItsDuplicate(A, other));
    }
}
