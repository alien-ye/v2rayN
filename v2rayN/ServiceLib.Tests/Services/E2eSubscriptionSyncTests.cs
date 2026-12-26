namespace ServiceLib.Tests.Services;

public class E2eSubscriptionSyncTests
{
    private static ProfileItem Group(string id, string children, string? subscription = null, bool auto = false)
    {
        var p = new ProfileItem { IndexId = id, ConfigType = EConfigType.PolicyGroup };
        p.SetProtocolExtra(new()
        {
            ChildItems = children,
            SubChildItems = subscription,
            Filter = "sample",
            MultipleLoad = auto ? EMultipleLoad.AutoE2e : null
        });
        return p;
    }

    [Test]
    public async Task Repair_PrunesDeletedGroupsAndSubscriptions_WithoutExpandingFilters()
    {
        var root = Group("root", "b,removed,a,gone", auto: true);
        var a = Group("a", "root", "removed-sub");
        var b = Group("b", "", "live");
        var other = Group("other", "removed");
        List<ProfileItem> profiles = [root, a, b, other];
        await E2eSubscriptionSync.Repair(profiles, ["live"]).Count.Should().BeEqualTo(2);
        await root.GetProtocolExtra().ChildItems.Should().BeEqualTo("b,a");
        await a.GetProtocolExtra().SubChildItems.Should().BeNull();
        await a.GetProtocolExtra().Filter.Should().BeEqualTo("sample");
        await b.GetProtocolExtra().SubChildItems.Should().BeEqualTo("live");
        await other.GetProtocolExtra().ChildItems.Should().BeEqualTo("removed");
        await E2eSubscriptionSync.Repair(profiles, ["live"]).Count.Should().BeEqualTo(0);
    }

    [Test]
    public async Task Repair_LeavesEmptyGroupEmpty_AndDoesNotShortenChains()
    {
        var root = Group("root", "deleted", auto: true);
        var chain = Group("chain", "deleted");
        chain.ConfigType = EConfigType.ProxyChain;
        E2eSubscriptionSync.Repair([root, chain], []);
        await root.GetProtocolExtra().ChildItems.Should().BeEqualTo("");
        await chain.GetProtocolExtra().ChildItems.Should().BeEqualTo("deleted");
    }

    private static E2eRoute Route(string id, int ms, long cooldown = 0) =>
        new(new() { IndexId = id }, new(), ECoreType.sing_box,
            new() { Samples = 10, Reliability = 1, TypicalMs = ms, RetryAt = cooldown });

    [Test]
    public async Task Pick_PreservesLiveSelection_OrUsesBestAvailableReplacement()
    {
        var routes = new[] { Route("cooling", 50, 200), Route("live", 250), Route("fast", 150) };
        string? Pick(string id) => E2eSubscriptionSync.Pick(routes, id, 100, new())?.IndexId;
        await Pick("live").Should().BeEqualTo("live");
        await Pick("deleted").Should().BeEqualTo("fast");
        await Pick("cooling").Should().BeEqualTo("fast");
        await E2eSubscriptionSync.Pick([], null, 100, new()).Should().BeNull();
    }
}
