using System.Globalization;

namespace ServiceLib.Tests.Services;

[NotInParallel]
public class WebRoutePoolTests
{
    private const long Now = 100000;

    private static E2eRoute Route(int id, int ms = 0)
    {
        var route = new E2eRoute(new() { IndexId = $"f{id}", Remarks = $"node-{id}" },
            new() { IndexId = "exit", Remarks = "exit" }, ECoreType.sing_box, new() { RouteKey = $"r{id}:0" })
        {
            Overall = new() { RouteKey = $"r{id}" }
        };
        if (ms > 0)
        {
            route.History.Record(Now, ms, false);
            route.Overall.Record(Now, ms, false);
        }
        return route;
    }

    [Test]
    public async Task ColdStart_ShouldCover108InBoundedBatchesThenRecheckLeaders()
    {
        var routes = Enumerable.Range(0, 108).Select(i => Route(i)).ToList();
        var active = routes[0];
        var policy = new WebRoutePolicy();
        var time = Now;
        var batches = 0;
        var complete = false;
        while (!complete && batches < 20)
        {
            var batch = policy.Select(routes, time, active);
            await (batch.Count <= 9 && batch.Contains(active)).Should().BeTrue();
            var results = await E2eSpeedtestService.MeasureAsync(batch, time, (r, _) =>
            {
                var ms = r == routes[25] ? 50 : 200;
                return Task.FromResult(new WebTiming(ms, ms));
            }, default, active);
            var decision = policy.Choose(results.Single(r => r.Route == active), results, time, building: true);
            await decision.Reason.Should().BeEqualTo(WebRouteReason.Building);
            var pools = WebRoutePolicy.Pools(routes, active, time);
            await pools.Explored.Should().BeEqualTo(Math.Min(108, 1 + (++batches * 8)));
            complete = pools.Explored == pools.Total;
            time += 10;
        }
        await batches.Should().BeEqualTo(14);
        await policy.Select(routes, time, active).Contains(routes[25]).Should().BeTrue();
        var nextSlot = routes.Select(r => r with { History = new() { RouteKey = r.Overall!.RouteKey + ":1" } }).ToList();
        await WebRoutePolicy.Pools(nextSlot, nextSlot[0], time).Explored.Should().BeEqualTo(108);
        var added = Route(500);
        nextSlot.Add(added);
        await policy.Select(nextSlot, time, nextSlot[0]).Contains(added).Should().BeTrue();
    }

    [Test]
    public async Task FullPool_ShouldRotateEveryEligibleRouteAndReclassifyOnRecovery()
    {
        var routes = Enumerable.Range(0, 108).Select(i => Route(i, 150 + i)).ToList();
        var active = routes[0];
        var policy = new WebRoutePolicy();
        var time = Now;
        foreach (var round in Enumerable.Range(1, 60))
        {
            time = Now + (300 * round);
            foreach (var route in policy.Select(routes, time, active))
            {
                route.History.Record(time, route.History.TypicalMs, false);
            }
        }
        await routes.All(r => r.History.Samples > 1).Should().BeTrue();
        var pools = WebRoutePolicy.Pools(routes, active, time);
        await pools.Count(WebPool.Leader).Should().BeEqualTo(2);
        await pools.Count(WebPool.Reserve).Should().BeEqualTo(12);
        await pools.Count(WebPool.Rotation).Should().BeEqualTo(93);
        var late = routes.Last();
        WebPool Band(E2eRoute r) => WebRoutePolicy.Pools(routes, active, time).Rows.Single(x => x.Name == r.Front.Remarks).Kind;
        await Band(late).Should().BeEqualTo(WebPool.Rotation);
        foreach (var cost in new[] { 160, 160, 160 })
        {
            late.History.Record(++time, cost, false);
        }
        await Band(late).Should().BeEqualTo(WebPool.Reserve);
        foreach (var cost in new[] { 80, 80, 80 })
        {
            late.History.Record(++time, cost, false);
        }
        await Band(late).Should().BeEqualTo(WebPool.Leader);
        await Band(routes[2]).Should().BeEqualTo(WebPool.Reserve);
        late.History.Record(++time, 500, true);
        await Band(late).Should().BeEqualTo(WebPool.Recheck);
        late.History.Record(++time, 500, true);
        await Band(late).Should().BeEqualTo(WebPool.Cooling);
        await policy.Select(routes, time, active).Contains(late).Should().BeFalse();
        time = late.RetryAt;
        await policy.Select(routes, time, active).Contains(late).Should().BeTrue();
        late.History.Record(time, 80, false);
        await Band(late).Should().BeEqualTo(WebPool.Leader);
    }

    [Test]
    public async Task Exploration_ShouldProbeUncertainAlternativeWithoutInflatingItsRank()
    {
        var routes = Enumerable.Range(0, 30).Select(i => Route(i, 100 + i)).ToList();
        foreach (var route in routes.SkipLast(1))
        {
            for (var i = 0; i < 4; i++)
            {
                route.History.Record(Now, route.History.TypicalMs, false);
            }
        }
        var selected = new WebRoutePolicy().Select(routes, Now + 300, routes[0]);
        await selected.Contains(routes.Last()).Should().BeTrue();
        await WebRoutePolicy.Pools(routes, routes[0], Now).Rows.Last().Rank.Should().BeEqualTo(30);
    }

    [Test]
    public async Task SharedOutage_ShouldCountAttemptsWithoutInventingRankingOrBlockingRecovery()
    {
        var routes = Enumerable.Range(0, 12).Select(i => Route(i)).ToList();
        var policy = new WebRoutePolicy();
        var selected = policy.Select(routes, Now, routes[0]);
        var results = await E2eSpeedtestService.MeasureAsync(selected, Now,
            (_, _) => Task.FromResult(default(WebTiming)), default, routes[0]);
        var pools = WebRoutePolicy.Pools(routes, routes[0], Now);
        var decision = policy.Choose(results[0], results, Now, building: true);
        await pools.Explored.Should().BeEqualTo(9);
        await pools.Count(WebPool.Cooling).Should().BeEqualTo(0);
        await decision.Reason.Should().BeEqualTo(WebRouteReason.AllFailed);
        await decision.Ranked.Count.Should().BeEqualTo(0);
        await WebRouteLog.Format(decision, 9, pools).Contains("9/12").Should().BeTrue();
        var backup = new E2eResult(Route(20, 100), new(100, 100));
        await policy.Choose(results[0], [results[0], backup], Now, building: true).Reason.Should().BeEqualTo(WebRouteReason.Failover);
    }

    [Test]
    public async Task Margin_ShouldExplainJitterHoldConfirmationAndSwitch()
    {
        var policy = new WebRoutePolicy();
        var active = new E2eResult(Route(1, 200), new(200, 200));
        var other = new E2eResult(Route(2, 100), new(100, 100));
        active.Route.History.JitterMs = 40;
        other.Route.History.JitterMs = 40;
        var noisy = policy.Choose(active, [active, other], Now);
        await noisy.Margin!.RequiredMs.Should().BeEqualTo(120d);
        await noisy.Reason.Should().BeEqualTo(WebRouteReason.BelowMargin);
        active.Route.History.JitterMs = 0;
        other.Route.History.JitterMs = 0;
        var pending = policy.Choose(active, [active, other], Now + 1);
        await pending.Margin!.RequiredMs.Should().BeEqualTo(30d);
        await pending.Reason.Should().BeEqualTo(WebRouteReason.Pending);
        await policy.Choose(active, [active, other], Now + 11).Reason.Should().BeEqualTo(WebRouteReason.Confirmed);
        policy.Switched(Now + 11);
        var held = policy.Choose(active, [active, other], Now + 71);
        await held.Reason.Should().BeEqualTo(WebRouteReason.Hold);
        await held.HoldSeconds.Should().BeEqualTo(840L);
    }

    [Test]
    [Arguments("zh-Hans")]
    [Arguments("en")]
    public async Task Log_ShouldDistinguishSampleSizeFromRankAndExplainTheDecision(string language)
    {
        var previous = ResUI.Culture;
        try
        {
            ResUI.Culture = CultureInfo.GetCultureInfo(language);
            var routes = Enumerable.Range(0, 108).Select(i => Route(i, i < 9 ? 100 + i : 0)).ToList();
            var results = routes.Take(9).Select((r, i) => new E2eResult(r, new(100 + i, 100 + i))).ToList();
            var active = results[3];
            var decision = new WebRoutePolicy().Choose(active, results, Now);
            var pools = WebRoutePolicy.Pools(routes, active.Route, Now);
            var output = WebRouteLog.Format(decision, 9, pools);
            await decision.Reason.Should().BeEqualTo(WebRouteReason.BelowMargin);
            await output.Contains("9/108").Should().BeTrue();
            await output.Contains(language == "zh-Hans" ? "本轮第 4 名" : "this round #4").Should().BeTrue();
            await output.Contains("node-1").Should().BeTrue();
            await output.Contains(AutoE2ePlan.Text("ReasonBelowMargin")).Should().BeTrue();
            await output.Contains(decision.Margin!.RequiredMs.ToString("0.0")).Should().BeTrue();
            await pools.Count(WebPool.Unseen).Should().BeEqualTo(99);
            var page = new WebPageResult(results[1], 300, 170, WebPageVerdict.Switch, 3);
            var switched = WebRouteLog.Format(decision with { Selected = results[1] }, 9, pools, page);
            await switched.Contains(AutoE2ePlan.Text("PageSwitch")).Should().BeTrue();
            await switched.Contains("node-3").Should().BeTrue();
        }
        finally
        {
            ResUI.Culture = previous;
        }
    }
}
