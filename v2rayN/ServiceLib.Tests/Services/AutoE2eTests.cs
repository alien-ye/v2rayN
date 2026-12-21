using ServiceLib.Tests.CoreConfig;

namespace ServiceLib.Tests.Services;

public class AutoE2eTests
{
    private const ECoreType Core = ECoreType.sing_box;
    private const long Now = 100000;

    private static ProfileItem Node(string id) => CoreConfigTestFactory.CreateSocksNode(Core, id, id);

    private static ProfileItem Group(string id, params string[] children) =>
        CoreConfigTestFactory.CreatePolicyGroupNode(Core, id, id, children);

    [Test]
    public async Task NestedSubscriptions_ShouldInterleaveDeduplicateAndExcludeExitAndCycles()
    {
        var group = Group("root", "a", "b", "c");
        var exit = Node("exit");
        ProfileItem[] profiles = [
            group, exit, Group("a", "first", "fourth", "root"), Group("b", "second", "first"),
            Group("c", "exit", "missing", "third"), Node("first"), Node("second"), Node("third"), Node("fourth")
        ];
        var fronts = AutoE2ePlan.CollectFronts(group, exit, profiles.ToDictionary(p => p.IndexId));
        await string.Join(",", fronts.Select(p => p.IndexId)).Should().BeEqualTo("first,second,third,fourth");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task LiveSelectorAndAuthenticatedProbes_ShouldUseSamePairsWithoutUrltest(bool tun)
    {
        var config = CoreConfigTestFactory.CreateConfig(Core);
        config.TunModeItem.EnableTun = tun;
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var plan = new AutoE2ePlan { Fronts = [Node("a"), Node("b")], Exit = Node("exit"), Port = 28080 };
        plan.Exit.Port = 2080;
        plan.Fronts[1].Port = 1081;
        var context = CoreConfigTestFactory.CreateContext(config, Group("group", "a", "b"), Core) with
        {
            AutoE2e = plan
        };
        var generated = new CoreConfigSingboxService(context).GenerateClientConfigContent();
        await generated.Success.Should().BeTrue();
        var json = JsonUtils.Deserialize<SingboxConfig>(generated.Data!.ToString())!;
        await json.outbounds.Any(o => o.type == "urltest").Should().BeFalse();
        var selector = json.outbounds.Single(o => o.tag == Global.ProxyTag);
        await selector.type.Should().BeEqualTo("selector");
        await selector.outbounds.Count.Should().BeEqualTo(2);
        var inbound = json.inbounds.Single(i => i.tag == AutoE2ePlan.Inbound);
        await inbound.listen.Should().BeEqualTo(Global.Loopback);
        foreach (var front in plan.Fronts)
        {
            var tag = plan.Tag(front);
            await selector.outbounds.Contains(tag).Should().BeTrue();
            var exit = json.outbounds.Single(o => o.tag == tag);
            await exit.server_port!.Value.Should().BeEqualTo(plan.Exit.Port);
            await json.outbounds.Single(o => o.tag == exit.detour).server_port!.Value.Should().BeEqualTo(front.Port);
            await inbound.users.Single(u => u.username == tag).password.Should().BeEqualTo(plan.Password);
            await json.route.rules.Single(r => r.auth_user?.Contains(tag) == true).outbound.Should().BeEqualTo(tag);
        }
        await json.route.rules[2].action.Should().BeEqualTo("reject");
    }

    [Test]
    public async Task SubscriptionExit_ShouldRequireExactlyOneMatchAndKeepSubscriptionFilter()
    {
        var db = SQLiteHelper.Instance;
        db.CreateTable<SubItem>();
        db.CreateTable<ProfileItem>();
        var id = Guid.NewGuid().ToString("N");
        var exit = Node($"exit-{id}");
        var front = Node($"keep-{id}");
        var other = Node($"skip-{id}");
        front.Subid = other.Subid = $"airport-{id}";
        var sub = new SubItem { Id = id, NextProfile = exit.Remarks };
        var child = Group($"child-{id}");
        child.SetProtocolExtra(child.GetProtocolExtra() with { SubChildItems = front.Subid, Filter = "^keep-" });
        var root = Group($"root-{id}", child.IndexId);
        root.Subid = sub.Id;
        root.SetProtocolExtra(root.GetProtocolExtra() with { MultipleLoad = EMultipleLoad.AutoE2e });
        var config = CoreConfigTestFactory.CreateConfig(Core);
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var context = CoreConfigTestFactory.CreateContext(config, root, Core);

        await db.ReplaceAsync(sub);
        await db.InsertAllAsync(new[] { front, other, child });
        await CoreConfigContextBuilder.ResolveNodeAsync(context, root, false);
        await (await AutoE2ePlan.ResolveAsync(context)).Should().BeNull();
        await db.ReplaceAsync(exit);
        var plan = await AutoE2ePlan.ResolveAsync(context);
        await plan!.Fronts.Single().IndexId.Should().BeEqualTo(front.IndexId);
        await plan.Exit.IndexId.Should().BeEqualTo(exit.IndexId);
        var duplicate = Node($"duplicate-{id}");
        duplicate.Remarks = exit.Remarks;
        await db.ReplaceAsync(duplicate);
        await (await AutoE2ePlan.ResolveAsync(context)).Should().BeNull();
    }

    private static E2eResult Sample(string id, int delay, double? mbps)
    {
        var history = new E2eRouteHistory { RouteKey = id };
        history.Record(Now, delay, mbps);
        return new E2eResult(new E2eRoute(Node(id), Node("exit"), Core, history), delay, mbps);
    }

    [Test]
    public async Task Choice_ShouldAvoidFlappingAndFailOverOnlyToVerifiedAlternatives()
    {
        var current = Sample("current", 200, 5);
        var similar = Sample("similar", 195, 5.2);
        var fast = Sample("fast", 60, 20);
        var failed = Sample("failed", 0, null);
        var skipped = Sample("skipped", 20, null);

        await AutoE2eService.Choose(current, [current, similar], Now, 0).Should().BeEqualTo(current);
        await AutoE2eService.Choose(current, [current, fast], Now, Now - 30).Should().BeEqualTo(current);
        await AutoE2eService.Choose(current, [current, fast], Now, Now - 600).Should().BeEqualTo(fast);
        await AutoE2eService.Choose(failed, [failed, fast], Now, Now - 30).Should().BeEqualTo(fast);
        await AutoE2eService.Choose(failed, [failed, skipped], Now, 0).Should().BeEqualTo(failed);
    }

    [Test]
    [Arguments(false, false, 0)]
    [Arguments(true, false, 2)]
    [Arguments(false, true, 2)]
    public async Task Rounds_ShouldAlwaysCheckActiveAndBoundDownloads(bool sample, bool outage, int expected)
    {
        var routes = Enumerable.Range(1, 200).Select(i => Sample(i.ToString(), 50, null).Route).ToList();
        var current = routes.Last();
        current.History.Failures = 3;
        var results = await E2eSpeedtestService.MeasureAsync(routes, Now,
            (route, download, _) => Task.FromResult(route == current && outage ? 0d : download ? 10d : 50d),
            default, current, sample);

        await results.Count.Should().BeEqualTo(9);
        await results.Count(r => r.Route == current).Should().BeEqualTo(1);
        await results.Count(r => r.Download.HasValue).Should().BeEqualTo(expected);
    }
}
