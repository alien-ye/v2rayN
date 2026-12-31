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
        await (pools.Count(WebPool.Rotation) + pools.Count(WebPool.Stale)).Should().BeEqualTo(93);
        // Compare promotions on equally fresh histories with the same sample counts.
        routes = Enumerable.Range(0, 108).Select(i => Route(i, 150 + i)).ToList();
        active = routes[0];
        time = Now;
        var late = routes.Last();
        WebPool Band(E2eRoute r) => WebRoutePolicy.Pools(routes, active, time).Rows.Single(x => x.Name == r.Front.Remarks).Kind;
        await Band(late).Should().BeEqualTo(WebPool.Rotation);
        foreach (var cost in new[] { 182, 182, 182 })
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
        await noisy.Margin!.RequiredMs.Should().BeEqualTo(30d);
        await noisy.Reason.Should().BeEqualTo(WebRouteReason.Pending);
        policy.Choose(active, [active], Now);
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

    [Test]
    public async Task Peak_ShouldConfirmLiveGainDespiteHighIncumbentJitter()
    {
        var policy = new WebRoutePolicy();
        var active = new E2eResult(Route(1, 512), new(1015, 253));
        var other = new E2eResult(Route(2, 334), new(489, 197));
        active.Route.History.JitterMs = 90;
        var diff = WebRouteComparison.Between(active, other);
        await Math.Round(diff.LiveGain, 1).Should().BeEqualTo(150d);
        var decision = policy.Choose(active, [active, other], Now);
        await (decision.Margin!.RequiredMs <= 80).Should().BeTrue();
        await policy.Choose(active, [active, other], Now + 10).Selected.Should().BeEqualTo(other);
        await WebSwitchMargin.For(new(), 900).RequiredMs.Should().BeEqualTo(80d);
        await WebSwitchMargin.For(new(), 20).RequiredMs.Should().BeEqualTo(15d);
        other.Route.History.JitterMs = 400;
        await policy.Choose(active, [active, other], Now + 20).Reason.Should().BeEqualTo(WebRouteReason.Best);
    }

    [Test]
    public async Task LiveSettings_ShouldRejectInvalidValuesAndResetPendingWins()
    {
        var policy = new WebRoutePolicy();
        var active = new E2eResult(Route(1, 200), new(200, 200));
        var other = new E2eResult(Route(2, 165), new(165, 165));
        await policy.Choose(active, [active, other], Now).Reason.Should().BeEqualTo(WebRouteReason.Pending);
        var settings = WebRouteSettings.FortyMs;
        await (settings with { MaximumMs = 39 }).IsValid.Should().BeFalse();
        await (settings with { TimeoutSeconds = 0 }).IsValid.Should().BeFalse();
        policy.Configure(settings);
        await policy.AwaitingConfirmation.Should().BeFalse();
        await policy.Choose(active, [active, other], Now + 10).Reason.Should().BeEqualTo(WebRouteReason.BelowMargin);
    }

    [Test]
    public async Task SustainedDegradation_ShouldBypassHoldButStillRequireConfirmation()
    {
        var policy = new WebRoutePolicy();
        var active = new E2eResult(Route(1, 280), new(280, 280));
        var slow = active with { Timing = new(500, 500) };
        var other = new E2eResult(Route(2, 350), new(350, 350));
        policy.Switched(Now);
        for (var i = 0; i < 3; i++)
        {
            policy.Choose(active, [active], Now + i);
        }
        await policy.Choose(slow, [slow, other], Now + 10).Reason.Should().BeEqualTo(WebRouteReason.Hold);
        var pending = policy.Choose(slow, [slow, other], Now + 20);
        await pending.Reason.Should().BeEqualTo(WebRouteReason.Pending);
        await pending.Margin!.GainPercent.Should().BeEqualTo(7.5d);
        await policy.Choose(slow, [slow, other], Now + 30).Reason.Should().BeEqualTo(WebRouteReason.Degraded);
    }

    [Test]
    public async Task History_ShouldPenalizeSmallSamplesAndPrioritizeStaleRoutes()
    {
        var routes = Enumerable.Range(0, 30).Select(i => Route(i, 400 + i)).ToList();
        var sparse = Route(31, 339);
        sparse.History.Record(Now, 339, false);
        var proven = Route(32, 341);
        for (var i = 1; i < 14; i++)
        {
            proven.History.Record(Now, 341, false);
        }
        var stale = Route(33, 350);
        stale.History.LastProbe -= 1801;
        var unstable = Route(34, 100);
        unstable.History.JitterMs = 140;
        routes.AddRange([sparse, proven, stale, unstable]);
        var pools = WebRoutePolicy.Pools(routes, routes[0], Now);
        await pools.Rows.First().Name.Should().BeEqualTo(proven.Front.Remarks);
        await pools.Count(WebPool.Stale).Should().BeEqualTo(1);
        await pools.Count(WebPool.Unstable).Should().BeEqualTo(1);
        await new WebRoutePolicy().Select(routes, Now, routes[0]).Contains(stale).Should().BeTrue();
    }

    [Test]
    [Arguments(503)]
    [Arguments(429)]
    public async Task ProxyHandshakeFailure_RetriesAndFailsOverDespiteHold(int status)
    {
        var active = Route(1, 200);
        var backup = Route(2, 300);
        var calls = 0;
        var results = await E2eSpeedtestService.MeasureAsync([active, backup], Now,
            (route, _) =>
            {
                if (route == active)
                {
                    calls++;
                    return Task.FromResult(new WebTiming(0, 0, ProxyStatus: status));
                }
                return Task.FromResult(new WebTiming(300, 300));
            }, default, active);
        var policy = new WebRoutePolicy();
        policy.Switched(Now - 1);
        var decision = policy.Choose(results.Single(r => r.Route == active), results, Now);
        await calls.Should().BeEqualTo(2);
        await decision.Reason.Should().BeEqualTo(WebRouteReason.Failover);
        await decision.Selected.Route.Should().BeEqualTo(backup);
        await active.History.Strikes.Should().BeEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ProxyHandshakeFailure_NoSwitchOnRecoveryOrSharedOutage(bool recover)
    {
        var active = Route(1, 200);
        var backup = Route(2, 300);
        var calls = 0;
        var results = await E2eSpeedtestService.MeasureAsync([active, backup], Now,
            (route, _) => Task.FromResult(route == active && ++calls == 2 && recover
                ? new WebTiming(200, 200) : new WebTiming(0, 0, ProxyStatus: 503)), default, active);
        var decision = new WebRoutePolicy().Choose(results.Single(r => r.Route == active), results, Now);
        await calls.Should().BeEqualTo(2);
        await decision.Selected.Route.Should().BeEqualTo(active);
        await decision.Reason.Should().BeEqualTo(recover ? WebRouteReason.OnlySuccess : WebRouteReason.AllFailed);
        await active.History.Strikes.Should().BeEqualTo(0);
    }

    [Test]
    public async Task CoreErrors_CheckOnlyTheActiveRouteAndThrottleBursts()
    {
        const string tag = "e2e-0123456789ABCDEF";
        const string suffix = $"using outbound/shadowsocks[{tag}]: unexpected HTTP response status: ";
        foreach (var prefix in new[] { "open connection to test.example:443 ", "listen packet connection using  " })
        {
            var parsed = WebRouteFailureMonitor.TryParse(prefix + suffix + "503", out var name, out var code);
            await parsed.Should().BeTrue();
            await name.Should().BeEqualTo(tag);
            await code.Should().BeEqualTo(503);
        }
        await WebRouteFailureMonitor.TryParse(suffix + "429", out _, out _).Should().BeTrue();
        await WebRouteFailureMonitor.TryParse(suffix + "5030", out _, out _).Should().BeFalse();
        await WebRouteFailureMonitor.TryParse("HTTP 503", out _, out _).Should().BeFalse();
        var monitor = new WebRouteFailureMonitor();
        await monitor.ShouldRecheck(tag, tag, 0).Should().BeFalse();
        await monitor.ShouldRecheck(tag, tag, 16000).Should().BeFalse();
        await monitor.ShouldRecheck("other", tag, 17000).Should().BeFalse();
        await monitor.ShouldRecheck(tag, tag, 18000).Should().BeFalse();
        await monitor.ShouldRecheck(tag, tag, 19000).Should().BeTrue();
        for (var i = 0; i < 5; i++)
        {
            await monitor.ShouldRecheck(tag, tag, 20000 + i).Should().BeFalse();
        }
        await monitor.ShouldRecheck(tag, tag, 79000).Should().BeFalse();
        await monitor.ShouldRecheck(tag, tag, 80000).Should().BeFalse();
        await monitor.ShouldRecheck(tag, tag, 81000).Should().BeTrue();
    }

    [Test]
    public async Task StallCheck_OnlyFailsOverWithFailedCurrentAndWorkingBackup()
    {
        var policy = new WebRoutePolicy();
        var active = new E2eResult(Route(1, 500), new(500, 500));
        var backup = new E2eResult(Route(2, 100), new(100, 100));
        var failed = active with { Timing = new(0, 0, TimedOut: true) { Retried = true } };
        var busy = active with { Timing = new(0, 0, HttpStatus: 503) };
        var check = policy.Choose(active, [active, backup], Now, verifyOnly: true);
        await check.Selected.Should().BeEqualTo(active);
        await check.Reason.Should().BeEqualTo(WebRouteReason.StallCheck);
        await policy.AwaitingConfirmation.Should().BeFalse();
        await policy.Choose(busy, [busy, backup], Now, verifyOnly: true).Selected.Should().BeEqualTo(busy);
        await policy.Choose(failed, [failed], Now, verifyOnly: true).Selected.Should().BeEqualTo(failed);
        await policy.Choose(failed, [failed, backup], Now, verifyOnly: true).Selected.Should().BeEqualTo(backup);
    }

    [Test]
    [Arguments("A", CrossCheckResult.Healthy)]
    [Arguments("FFA", CrossCheckResult.Inconclusive)]
    [Arguments("R", CrossCheckResult.Inconclusive)]
    [Arguments("FAR", CrossCheckResult.Inconclusive)]
    [Arguments("FAA", CrossCheckResult.Recovered)]
    [Arguments("FAF", CrossCheckResult.Failover)]
    public async Task CrossCheck_RequiresVerifiedBackupAndTwoConnectionFailures(string sequence, CrossCheckResult expected)
    {
        var active = new E2eResult(Route(1, 200), new(200, 200));
        var backup = new E2eResult(Route(2, 300), new(300, 300));
        var decision = new WebRoutePolicy().Choose(active, [active, backup], Now);
        List<E2eRoute> checkedRoutes = [];
        var result = await WebRouteCrossCheck.CheckAsync(decision, true, "https://example.test/generate_204",
            (route, _) =>
            {
                checkedRoutes.Add(route);
                return Task.FromResult(sequence[checkedRoutes.Count - 1] switch
                {
                    'A' => CrossCheckProbe.NoContent,
                    'R' => CrossCheckProbe.UnexpectedResponse,
                    _ => CrossCheckProbe.ConnectionFailed,
                });
            }, default);
        await result.Should().BeEqualTo(expected);
        await checkedRoutes[0].Should().BeEqualTo(active.Route);
        if (checkedRoutes.Count > 1)
        {
            await checkedRoutes[1].Should().BeEqualTo(backup.Route);
        }
        if (checkedRoutes.Count > 2)
        {
            await checkedRoutes[2].Should().BeEqualTo(active.Route);
        }
        await active.Route.History.Samples.Should().BeEqualTo(1);
    }

    [Test]
    public async Task CrossCheck_SkipsNormalRoundsAndDuplicateTargetsButChecksRecoveredRoutes()
    {
        var active = new E2eResult(Route(1, 200), new(200, 200));
        var policy = new WebRoutePolicy();
        var normal = policy.Choose(active, [active], Now);
        const string primary = "https://example.test/generate_204";
        var calls = 0;
        Task<CrossCheckProbe> Probe(E2eRoute route, CancellationToken ct)
        {
            calls++;
            return Task.FromResult(CrossCheckProbe.NoContent);
        }
        await WebRouteCrossCheck.CheckAsync(normal, false, primary, Probe, default);
        await WebRouteCrossCheck.CheckAsync(normal, true, WebRouteCrossCheck.Target, Probe, default);
        await calls.Should().BeEqualTo(0);
        var samples = await E2eSpeedtestService.MeasureAsync([active.Route], Now,
            (_, _) => Task.FromResult(++calls == 1 ? default : new WebTiming(200, 200)), default, active.Route);
        var decision = policy.Choose(samples.Single(), samples, Now);
        var result = await WebRouteCrossCheck.CheckAsync(decision, false, primary, Probe, default);
        await calls.Should().BeEqualTo(3);
        await result.Should().BeEqualTo(CrossCheckResult.Healthy);
    }

    [Test]
    [Arguments(429)]
    [Arguments(503)]
    public async Task BusyTarget_ShouldNotRefreshHistoryOrPenalizeRoute(int status)
    {
        var active = Route(1, 200);
        var backup = Route(2, 100);
        var failed = Route(3);
        var results = await E2eSpeedtestService.MeasureAsync([active, backup, failed], Now + 2000,
            (r, _) => Task.FromResult(r == active ? new WebTiming(0, 0, status)
                : r == failed ? new WebTiming(0, 0, TimedOut: true) : new WebTiming(100, 100)), default, active);
        var decision = new WebRoutePolicy().Choose(results.Single(r => r.Route == active), results, Now + 2000);
        await decision.Reason.Should().BeEqualTo(WebRouteReason.TargetBusy);
        await active.History.Samples.Should().BeEqualTo(1);
        await active.LastProbe.Should().BeEqualTo(Now);
        await failed.RetryAt.Should().BeEqualTo(Now + 2900);
    }

    [Test]
    public async Task PageComparison_ShouldResumeAnInterleavedPairWithinOneHour()
    {
        var page = new WebPageComparison();
        var active = new E2eResult(Route(1, 200), new(200, 200));
        var a = new E2eResult(Route(2, 200), new(200, 200));
        var b = new E2eResult(Route(3, 200), new(200, 200));
        page.Compare(active, a, 300, 200, Now);
        page.Compare(active, b, 300, 200, Now + 900);
        await page.FollowUp(active.Route, Now + 1800)!.Should().BeEqualTo(a.Route.History.RouteKey);
        await page.Compare(active, a, 300, 200, Now + 1800).Samples.Should().BeEqualTo(2);
        await page.Compare(active, a, 300, 200, Now + 2700).Switch.Should().BeTrue();
        await page.Compare(active, b, 300, 200, Now + 4600).Samples.Should().BeEqualTo(1);
    }

    [Test]
    public async Task SettingsFile_ShouldCreateReloadAndKeepLastGoodOnInvalidEdits()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, WebRouteSettingsFile.FileName);
            var file = new WebRouteSettingsFile(path);
            await file.RefreshAsync(create: true);
            await File.Exists(path).Should().BeTrue();
            await (await file.SaveAsync(WebRouteSettings.FortyMs)).Should().BeTrue();
            var reader = new WebRouteSettingsFile(path);
            await (await reader.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Applied);
            await reader.Current.Should().BeEqualTo(WebRouteSettings.FortyMs);
            await (await reader.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.None);
            await File.WriteAllTextAsync(path, """{"GainPercen":10}""");
            await (await reader.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.None);
            await reader.UnknownFields.Should().BeEqualTo(1);
            await reader.Current.Should().BeEqualTo(WebRouteSettings.FortyMs);
            string[] bad = ["{", "null", """{"MaximumMs":7}""",
                """{"MinimumMs":50,"MinimumMs":45}""", """{"RequiredWins":1}"""];
            foreach (var json in bad)
            {
                await File.WriteAllTextAsync(path, json);
                await (await reader.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Invalid);
                await reader.Current.Should().BeEqualTo(WebRouteSettings.FortyMs);
                await (await File.ReadAllTextAsync(path)).Should().BeEqualTo(json);
            }
            await File.WriteAllTextAsync(path, """{"HoldMinutes":0,"JitterFactor":1.5}""");
            await (await reader.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Applied);
            await reader.Current.Should().BeEqualTo(new WebRouteSettings { HoldMinutes = 0, JitterFactor = 1.5 });
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Test]
    public async Task Sources_ShouldRecognizeExplicitBillingLabelsAndSearchBothColumns()
    {
        var source = WebRouteSource.From("Example", ["月付 - Regional", "West", "West"]);
        await source.Monthly.Should().BeTrue();
        await source.PolicyGroup.Should().BeEqualTo("月付 - Regional / West");
        await WebRouteSource.From("[Monthly] Example", []).Monthly.Should().BeTrue();
        await WebRouteSource.From("非月付", ["West"]).Monthly.Should().BeFalse();
        await WebRouteSource.From("Example", ["月付 - West", "不限时 - East"]).Monthly.Should().BeFalse();

        var active = Route(1, 200);
        var other = Route(2, 203) with { Source = source };
        var pools = WebRoutePolicy.Pools([active, other], active, Now);
        var first = pools.Rows.First();
        await first.Matches("example").Should().BeTrue();
        await first.Matches("regional").Should().BeTrue();
        await first.Matches("月付").Should().BeTrue();
        await first.Estimate.Should().BeEqualTo(248d);
        await other.History.TypicalMs.Should().BeEqualTo(203d);
        var disabled = new WebRouteSettings { MonthlyBonusMs = 0 };
        await WebRoutePolicy.Pools([active, other], active, Now, disabled).Rows.First().Kind.Should().BeEqualTo(WebPool.Active);
        await (disabled with { MonthlyBonusMs = 16 }).IsValid.Should().BeFalse();
    }

    [Test]
    public async Task MonthlyTie_ShouldRespectHoldAndRequireThreeWinsWithoutChangingTimings()
    {
        var policy = new WebRoutePolicy();
        var current = new E2eResult(Route(1, 200), new(200, 200));
        var monthly = new E2eResult(Route(2, 205) with { Source = WebRouteSource.From("月付", []) }, new(205, 205));
        policy.Switched(Now);
        WebRouteDecision Choose(int offset) => policy.Choose(current, [current, monthly], Now + offset);
        await Choose(100).Reason.Should().BeEqualTo(WebRouteReason.Hold);
        var pending = Choose(900);
        await pending.MonthlyBonusMs.Should().BeEqualTo(5);
        await pending.RequiredWins.Should().BeEqualTo(3);
        await policy.Select([current.Route, monthly.Route, Route(3)], Now + 910, current.Route).Count.Should().BeEqualTo(2);
        await Choose(910).Selected.Should().BeEqualTo(current);
        var confirmed = Choose(920);
        await confirmed.Selected.Should().BeEqualTo(monthly);
        await confirmed.Selected.Cost.Should().BeEqualTo(205d);
        var pools = WebRoutePolicy.Pools([current.Route, monthly.Route], monthly.Route, Now + 920);
        var detail = string.Format(AutoE2ePlan.Text("MonthlyTie"), 5, 5d, 5d);
        await WebRouteLog.Format(confirmed, 2, pools).Contains(detail).Should().BeTrue();
        policy.Configure(new() { MonthlyBonusMs = 0 });
        await Choose(930).Reason.Should().BeEqualTo(WebRouteReason.Best);
    }

    [Test]
    public async Task MonthlyTie_ShouldRejectWorseLiveOrAdjustedCostsAndAllowFailover()
    {
        var policy = new WebRoutePolicy();
        var current = new E2eResult(Route(1, 200), new(200, 200));
        var monthly = new E2eResult(Route(2, 200) with { Source = WebRouteSource.From("Example", ["月付"]) }, new(200, 200));
        var slowLive = monthly with { Timing = new(206, 206) };
        await policy.Choose(current, [current, slowLive], Now).Selected.Should().BeEqualTo(current);
        await policy.AwaitingConfirmation.Should().BeFalse();
        monthly.Route.History.JitterMs = 6;
        await policy.Choose(current, [current, monthly], Now + 10).Reason.Should().BeEqualTo(WebRouteReason.Best);
        monthly.Route.History.JitterMs = 0;
        monthly.Route.History.Strikes = 1;
        await policy.Choose(current, [current, monthly], Now + 20).Reason.Should().BeEqualTo(WebRouteReason.Best);
        monthly.Route.History.Strikes = 0;
        await policy.Choose(current, [current, monthly], Now + 30).Reason.Should().BeEqualTo(WebRouteReason.Pending);
        var failed = monthly with { Timing = default };
        await policy.Choose(failed, [current, failed], Now + 40).Selected.Should().BeEqualTo(current);
        var faster = new E2eResult(Route(3, 140), new(140, 140));
        await policy.Choose(monthly, [monthly, faster], Now + 50).Reason.Should().BeEqualTo(WebRouteReason.Pending);
        await policy.Choose(monthly, [monthly, faster], Now + 60).Selected.Should().BeEqualTo(faster);
    }
}
