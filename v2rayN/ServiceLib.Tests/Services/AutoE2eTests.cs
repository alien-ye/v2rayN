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
        var groups = new Dictionary<string, List<string>>();
        var fronts = AutoE2ePlan.CollectFronts(group, exit, profiles.ToDictionary(p => p.IndexId), groups);
        await string.Join(",", groups["first"]).Should().BeEqualTo("a,b");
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
        child.Remarks = "月付 - regional";
        child.SetProtocolExtra(child.GetProtocolExtra() with { SubChildItems = front.Subid, Filter = "^keep-" });
        var root = Group($"root-{id}", child.IndexId);
        root.Subid = sub.Id;
        root.SetProtocolExtra(root.GetProtocolExtra() with { MultipleLoad = EMultipleLoad.AutoE2e });
        var config = CoreConfigTestFactory.CreateConfig(Core);
        CoreConfigTestFactory.BindAppManagerConfig(config);
        var context = CoreConfigTestFactory.CreateContext(config, root, Core);

        await db.ReplaceAsync(sub);
        await db.ReplaceAsync(new SubItem { Id = front.Subid, Remarks = "front subscription" });
        await db.InsertAllAsync(new[] { front, other, child });
        await CoreConfigContextBuilder.ResolveNodeAsync(context, root, false);
        await (await AutoE2ePlan.ResolveAsync(context)).Should().BeNull();
        await db.ReplaceAsync(exit);
        var plan = await AutoE2ePlan.ResolveAsync(context);
        await plan!.Fronts.Single().IndexId.Should().BeEqualTo(front.IndexId);
        await plan.Exit.IndexId.Should().BeEqualTo(exit.IndexId);
        await plan.Sources[front.IndexId].Should().BeEqualTo(new WebRouteSource("front subscription", child.Remarks, true));
        var duplicate = Node($"duplicate-{id}");
        duplicate.Remarks = exit.Remarks;
        await db.ReplaceAsync(duplicate);
        await (await AutoE2ePlan.ResolveAsync(context)).Should().BeNull();
    }

    private static E2eRoute Route(string id) => new(Node(id), Node("exit"), Core, new() { RouteKey = id });

    private static E2eResult Sample(string id, int ms)
    {
        var route = Route(id);
        var timing = new WebTiming(ms, ms);
        route.History.Record(Now, timing.Cost, false);
        return new E2eResult(route, timing);
    }

    [Test]
    public async Task Selection_ShouldConfirmSignificantGainTwiceAndKeepMinimumHold()
    {
        var current = Sample("current", 200);
        var similar = Sample("similar", 199);
        var fast = Sample("fast", 80);
        var policy = new WebRoutePolicy();
        for (var i = 0; i < 4; i++)
        {
            await policy.Choose(current, [current, similar], Now + i).Selected.Should().BeEqualTo(current);
        }
        await policy.AwaitingConfirmation.Should().BeFalse();
        await policy.Choose(current, [current, fast], Now + 10).Selected.Should().BeEqualTo(current);
        var confirmation = policy.Select([current.Route, similar.Route, fast.Route], Now + 20, current.Route);
        await confirmation.Count.Should().BeEqualTo(2);
        await confirmation.Contains(fast.Route).Should().BeTrue();
        await policy.Choose(current, [current, fast], Now + 20).Selected.Should().BeEqualTo(fast);
        policy.Switched(Now + 20);
        var faster = Sample("faster", 30);
        await policy.Choose(fast, [fast, faster], Now + 500).Selected.Should().BeEqualTo(fast);
        await policy.AwaitingConfirmation.Should().BeFalse();
        await policy.Choose(fast, [fast, faster], Now + 930).Selected.Should().BeEqualTo(fast);
        await policy.AwaitingConfirmation.Should().BeTrue();
    }

    [Test]
    public async Task JitterAndOutliers_ShouldNotTriggerSwitches()
    {
        var current = Sample("current", 200);
        var candidate = Sample("candidate", 150);
        foreach (var time in new[] { 100, 250, 200, 5000 })
        {
            current.Route.History.Record(Now, time, false);
        }
        await current.Route.History.TypicalMs.Should().BeEqualTo(200d);
        await current.Route.History.JitterMs.Should().BeEqualTo(50d);
        var policy = new WebRoutePolicy();
        await policy.Choose(current, [current, candidate], Now).Selected.Should().BeEqualTo(current);
        await policy.AwaitingConfirmation.Should().BeTrue();
        await policy.Choose(current, [current], Now + 10).Selected.Should().BeEqualTo(current);
        await policy.AwaitingConfirmation.Should().BeFalse();
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task ActiveFailure_ShouldRetryBypassHoldAndAvoidLearningOutages(bool recovered, bool outage)
    {
        var current = Route("current");
        var backup = Route("backup");
        var attempts = 0;
        var policy = new WebRoutePolicy();
        policy.Switched(Now - 10);
        var results = await E2eSpeedtestService.MeasureAsync([current, backup], Now, (route, _) =>
        {
            var success = route == current ? ++attempts == 2 && recovered : !outage;
            return Task.FromResult(success ? new WebTiming(500, 100) : default);
        }, default, current);
        var previous = results.Single(r => r.Route == current);
        var chosen = policy.Choose(previous, results, Now).Selected;
        await attempts.Should().BeEqualTo(2);
        await chosen.Route.Should().BeEqualTo(recovered || outage ? current : backup);
        await current.History.Strikes.Should().BeEqualTo(recovered || outage ? 0 : 1);
        await backup.History.Samples.Should().BeEqualTo(outage ? 0 : 1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Cooldown_ShouldDoubleTo48HoursThenResetOnRecovery(bool slow)
    {
        var route = Route("cooling");
        var now = Now;
        var policy = new WebRoutePolicy();
        foreach (var minutes in new[] { 0, 15, 30, 60, 120, 240, 480, 960, 1920, 2880, 2880 })
        {
            route.History.Record(now, slow ? 500 : 0, slow);
            if (minutes == 0)
            {
                await route.RetryAt.Should().BeEqualTo(0L);
                continue;
            }
            now += minutes * 60;
            await route.RetryAt.Should().BeEqualTo(now);
            await policy.Select([route], now - 1).Count.Should().BeEqualTo(0);
            await policy.Select([route], now).Count.Should().BeEqualTo(1);
        }
        route.History.Record(now, 100, false);
        await route.History.Strikes.Should().BeEqualTo(0);
        await route.RetryAt.Should().BeEqualTo(0L);
        route.History.Record(now, 0, false);
        route.History.Record(now, 0, false);
        await route.RetryAt.Should().BeEqualTo(now + 900);
    }

    [Test]
    public async Task SlowRoutes_ShouldBackOffAndRecoverWithoutBlockingActive()
    {
        var policy = new WebRoutePolicy();
        var slow = Route("slow");
        var routes = new List<E2eRoute> { Route("leader"), Route("backup"), slow };
        foreach (var now in new[] { Now - 300, Now })
        {
            await E2eSpeedtestService.MeasureAsync(routes, now,
                (r, _) => Task.FromResult(r == slow ? new WebTiming(2000, 500) : new WebTiming(500, 100)), default);
        }
        await policy.Select(routes, Now + 899).Contains(slow).Should().BeFalse();
        await policy.Select(routes, Now + 899, slow).Contains(slow).Should().BeTrue();
        await policy.Select(routes, Now + 900).Contains(slow).Should().BeTrue();
        await policy.Select(routes, Now + 1, routes[0], rescue: true).Contains(slow).Should().BeTrue();
        slow.History.Record(Now + 900, 0, false);
        await slow.RetryAt.Should().BeEqualTo(Now + 2700);
        slow.History.Record(Now + 2700, 100, false);
        await slow.RetryAt.Should().BeEqualTo(0L);
        await slow.History.Strikes.Should().BeEqualTo(0);
    }

    [Test]
    public async Task CloseRoutes_ShouldBudgetSmallComparisonsAndRequireThreeConsistentWins()
    {
        var page = new WebPageComparison();
        var current = Sample("current", 100);
        var similar = Sample("similar", 99);
        var slow = Sample("slow", 500);
        var routes = new[] { current, similar, slow };
        await page.Candidate(current, routes, Now).Should().BeNull();
        foreach (var r in routes)
        {
            r.Route.History.Record(Now, r.Timing.Cost, false);
        }
        await page.Candidate(current, [current, slow], Now).Should().BeNull();
        await page.Candidate(current, routes, Now)!.Should().BeEqualTo(similar);
        await page.Candidate(current, routes, Now + 899).Should().BeNull();
        await page.Candidate(current, routes, Now + 900)!.Should().BeEqualTo(similar);
        await page.Compare(current, similar, 0, 80, Now).Switch.Should().BeFalse();
        await page.Compare(current, similar, 100, 99, Now + 900).Switch.Should().BeFalse();
        await page.Compare(current, similar, 100, 99, Now + 1800).Switch.Should().BeFalse();
        await page.Compare(current, similar, 100, 99, Now + 2700).Switch.Should().BeFalse();
        await page.Compare(current, similar, 300, 200, Now + 7200).Switch.Should().BeFalse();
        await page.Compare(current, similar, 320, 220, Now + 8100).Switch.Should().BeFalse();
        await page.Compare(current, similar, 310, 210, Now + 9000).Switch.Should().BeTrue();
        await page.Compare(current, Sample("different", 98), 300, 200, Now + 9900).Switch.Should().BeFalse();
    }

    [Test]
    public async Task TimeSlots_ShouldPreferLocalHistoryAndFallBackToOverall()
    {
        var peak = new DateTimeOffset(2026, 1, 1, 19, 0, 0, TimeSpan.FromHours(8));
        string Key(DateTimeOffset time) => E2eSpeedtestService.PeriodKey("route", time);
        await Key(peak).Should().BeEqualTo(Key(peak.AddDays(1).AddHours(1)));
        await (Key(peak) != Key(peak.AddHours(-6))).Should().BeTrue();
        var route = Route("a") with { Overall = new E2eRouteHistory { RouteKey = "overall" } };
        route.Overall.Record(Now, 100, false);
        await route.Estimate.Should().BeEqualTo(100d);
        route.History.Record(Now, 450, false);
        await route.Estimate.Should().BeEqualTo(450d);
        route.Overall.Record(Now, 0, false);
        route.Overall.Record(Now, 0, false);
        await route.RetryAt.Should().BeEqualTo(Now + 900);
    }
}
