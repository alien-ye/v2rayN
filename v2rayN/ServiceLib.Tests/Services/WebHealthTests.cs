namespace ServiceLib.Tests.Services;

public class WebHealthTests
{
    private static readonly DateTimeOffset Day = new(2026, 1, 3, 12, 0, 0, TimeSpan.FromHours(8));

    private static List<E2eRoute> Routes() => Enumerable.Range(0, 12).Select(i =>
    {
        var h = new E2eRouteHistory
        {
            RouteKey = i.ToString(),
            TypicalMs = 200,
            Samples = 5,
            LastProbe = Day.ToUnixTimeSeconds(),
            Reliability = 1
        };
        return new E2eRoute(new() { IndexId = i.ToString(), Subid = $"p{i % 3}", Remarks = $"r{i}" },
            new(), ECoreType.sing_box, h)
        { Slots = new Dictionary<int, E2eRouteHistory> { [4] = h } };
    }).ToList();

    private static List<E2eResult> Batch(List<E2eRoute> routes, int first, int other) =>
        routes.Select((r, i) => new E2eResult(r, i == 0 ? new(first, first) : new(other, other))).ToList();

    [Test]
    public async Task Congestion_PreservesDegradationButRequiresFreshWins()
    {
        var routes = Routes();
        var p = new WebRoutePolicy();
        var now = Day.ToUnixTimeSeconds();
        p.Switched(now);
        var normal = Batch(routes, 200, 200);
        var slow = Batch(routes, 650, 310);
        for (int i = 0; i < 5; i++)
        {
            var results = i < 3 ? normal : slow;
            p.BeginRound(routes, Day.AddSeconds(i));
            p.Select(routes, now + i, routes[0], shortlist: new(p.Adaptive.Peak, 8, routes) { ClockPeak = false });
            p.Choose(results[0], results, now + i);
            p.Adaptive.Observe(results, now + i);
        }
        await p.AwaitingConfirmation.Should().BeTrue();
        p.BeginRound(routes, Day.AddSeconds(5));
        await p.Adaptive.LastRefresh.Should().BeEqualTo(WebRefreshReason.Congestion);
        p.Select(routes, now + 5, routes[0], shortlist: new(true, 8, routes) { ClockPeak = false });
        var d = p.Choose(slow[0], slow, now + 5);
        await d.Reason.Should().BeEqualTo(WebRouteReason.Pending);
        await d.Fast.Should().BeTrue();
        await d.Wins.Should().BeEqualTo(1);
        p.Configure(new() { Shadow = new() { EmaHalfLifeSeconds = 60 } });
        await p.Choose(slow[0], slow, now + 15).Reason.Should().BeEqualTo(WebRouteReason.Degraded);
        p.BeginRound(routes, Day.AddHours(1));
        p.Select(routes, now + 3600, routes[0], shortlist: new(false, 11, routes));
        await p.Choose(slow[0], slow, now + 3600).Fast.Should().BeFalse();
    }

    [Test]
    public async Task UnreferencedOutage_OneAlertAndBoundedDistinctVerification()
    {
        var p = new WebRoutePolicy();
        var routes = Routes();
        var now = Day.ToUnixTimeSeconds();
        var batch = Batch(routes.Take(7).ToList(), 200, 0);
        batch[1] = new(routes[1], new(0, 0, TimedOut: true));
        batch[2] = new(routes[2], new(0, 0, 503));
        batch[3] = new(routes[3], new(0, 0, ProxyStatus: 503));
        p.Adaptive.Observe(batch, now);
        await p.ObserveHealth(batch, batch[0], now).Alert.Should().BeFalse();
        await p.ObserveHealth(batch, batch[0], now + 121).Alert.Should().BeFalse();
        var h = p.ObserveHealth(batch, batch[0], now + 130);
        await h.Global.Should().BeEqualTo("Inconclusive");
        await h.Active.Should().BeEqualTo("Healthy");
        await h.Availability.Should().BeEqualTo("Degraded");
        await h.Unreferenced.Should().BeEqualTo(5);
        await h.SoftFailures.Should().BeEqualTo(1);
        await h.ProxyErrors.Should().BeEqualTo(1);
        await h.Timeouts.Should().BeEqualTo(1);
        await h.Alert.Should().BeTrue();
        routes[1].History.RetryAt = now + 3600;
        var selected = p.Select(routes, now + 140, routes[0]);
        await (selected.Count <= 9).Should().BeTrue();
        await selected.Contains(routes[1]).Should().BeFalse();
        await p.Verification.Select(r => r.Front.Subid).Distinct().Count().Should().BeEqualTo(2);
        await p.ObserveHealth(batch, batch[0], now + 140).Alert.Should().BeFalse();
        p.Select(routes, now + 150, routes[0]);
        await p.Verification.Count.Should().BeEqualTo(0);
        await p.Adaptive.State.Should().BeEqualTo(WebLoadState.Normal);
    }

    [Test]
    public async Task Shadow_ElapsedHalfLifeAndTailSignals_DoNotEndHold()
    {
        var routes = Routes();
        var p = new WebRoutePolicy();
        var s = new WebRouteSettings { Shadow = new() { BaselineEnabled = false } };
        var shadow = new WebShadowComparison("", "");
        var now = Day.ToUnixTimeSeconds();
        p.Switched(now);
        WebShadowRound? result = null;
        for (var i = 0; i < 3; i++)
        {
            var at = Day.AddSeconds(i * 180);
            await shadow.Prepare(at, s);
            p.BeginRound(routes, at);
            var results = Batch(routes, i == 0 ? 200 : 600, 240);
            var d = p.Choose(results[0], results, at.ToUnixTimeSeconds());
            result = shadow.Observe(at, s, p.Adaptive, results, d, r => r.Front.IndexId);
            await d.Selected.Route.Front.IndexId.Should().BeEqualTo("0");
        }
        await result!.Samples[0].EmaMs!.Value.Should().BeEqualTo(500d);
        await result.EmaChoice.Should().BeEqualTo("1");
        await result.Tail!.WouldBypassHold.Should().BeTrue();
        await p.AwaitingConfirmation.Should().BeFalse();
        await p.Holding(now + 360).Should().BeTrue();
    }

    [Test]
    public async Task Shadow_OnlyUsesPriorOffPeakBucketsAndCorrectExit()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var routes = Routes();
            var path = Path.Combine(dir.FullName, "rounds-2026-01-02.jsonl");
            var provider = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("p0")))[..16];
            for (int i = 0; i < 14; i++)
            {
                var at = Day.AddDays(-1).AddMinutes(i * 30);
                var sample = new { Provider = provider, Route = new { Node = "r0" }, Timing = new WebTiming(100, 100) };
                // A sibling without timing must not discard the valid sample.
                var missing = new { Provider = provider, Route = new { Node = "r1" }, Timing = (WebTiming?)null };
                File.AppendAllText(path, JsonSerializer.Serialize(new
                {
                    At = at,
                    Exit = i != 10 && i != 11 ? "exit" : "other",
                    Outcome = "Complete",
                    Samples = i == 0 ? new object[] { sample, missing } : new object[] { sample }
                }) + "\n");
            }
            File.AppendAllText(path, "{broken\n");
            File.Copy(path, Path.Combine(dir.FullName, "rounds-2026-01-03.jsonl"));
            var s = new WebRouteSettings { Shortlist = new() { PeakStartHour = 18 } };
            var shadow = new WebShadowComparison(dir.FullName, "exit");
            await shadow.Prepare(Day, s);
            var p = new WebRoutePolicy();
            p.BeginRound(routes, Day);
            var results = Batch(routes, 220, 240);
            var d = p.Choose(results[0], results, Day.ToUnixTimeSeconds());
            var round = shadow.Observe(Day, s, p.Adaptive, results, d, r => r.Front.IndexId)!;
            await round.Skipped.Should().BeEqualTo(1);
            await round.Samples[0].History!.Samples.Should().BeEqualTo(10);
            await round.Samples[0].Guarded!.Cost.Should().BeEqualTo(100d);
            await round.Samples[0].Mixed!.Cost.Should().BeEqualTo(150d);
            await p.Adaptive.Reference(routes[0])!.Cost.Should().BeEqualTo(200d);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Test]
    public async Task HotReload_InvalidShadowOrHealthKeepsLastGoodValues()
    {
        var path = Path.GetTempFileName();
        try
        {
            var file = new WebRouteSettingsFile(path);
            await File.WriteAllTextAsync(path, """{"Shadow":{"EmaHalfLifeSeconds":90},"Health":{"FailurePercent":60}}""");
            await (await file.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Applied);
            await File.WriteAllTextAsync(path, """{"Shadow":{"TailHits":6}}""");
            await (await file.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Invalid);
            await File.WriteAllTextAsync(path, """{"Health":{"MinimumSamples":10}}""");
            await (await file.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Invalid);
            await file.Current.Shadow.EmaHalfLifeSeconds.Should().BeEqualTo(90);
            await file.Current.Health.FailurePercent.Should().BeEqualTo(60);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task Timeouts_ConfirmOriginalBatchWithoutChangingCooldownOrScores()
    {
        var routes = Routes().Take(6).ToList();
        var p = new WebRoutePolicy();
        var now = Day.ToUnixTimeSeconds();
        var active = routes[0];
        Task<WebTiming> Probe(E2eRoute route, CancellationToken _) =>
            Task.FromResult(route == active ? new WebTiming(200, 200) : new WebTiming(0, 0, TimedOut: true));
        var first = await E2eSpeedtestService.MeasureAsync(p.Select(routes, now, active), now, Probe, default, active);
        await p.ObserveHealth(first, first.Single(r => r.Route == active), now).Votes.Should().BeEqualTo(1);
        p.EndRound();
        var saved = JsonSerializer.Serialize(routes.Skip(1).Select(r => r.History));
        await routes.Skip(1).All(r => r.RetryAt > now).Should().BeTrue();
        // Recreate the routes, just as the worker does after saving the batch.
        routes = routes.Select(r => r with { History = JsonSerializer.Deserialize<E2eRouteHistory>(JsonSerializer.Serialize(r.History))! }).ToList();
        active = routes[0];
        var second = p.Select(routes, now + 10, active);
        await second.Count.Should().BeEqualTo(6);
        await p.HealthOnly.Count.Should().BeEqualTo(5);
        var measured = await E2eSpeedtestService.MeasureAsync(second, now + 10, Probe, default, active, healthOnly: p.HealthOnly);
        var h = p.ObserveHealth(measured, measured.Single(r => r.Route == active), now + 10);
        await h.Alert.Should().BeTrue();
        await h.Rechecked.Should().BeEqualTo(6);
        await h.Failed.Should().BeEqualTo(5);
        await JsonSerializer.Serialize(routes.Skip(1).Select(r => r.History)).Should().BeEqualTo(saved);
        p.EndRound();
        p.Select(routes, now + 20, active);
        await p.HealthOnly.Count.Should().BeEqualTo(0);
    }

    [Test]
    public async Task DiagnosticSuccess_DoesNotEnterLiveReferenceOrResetHistory()
    {
        var routes = Routes().Take(4).ToList();
        var now = Day.ToUnixTimeSeconds();
        var extra = routes.Skip(1).ToHashSet();
        foreach (var route in extra)
        {
            route.History.Record(now, 0, false, true);
        }
        var before = JsonSerializer.Serialize(extra.Select(r => r.History));
        var all = await E2eSpeedtestService.MeasureAsync(routes, now + 10, (r, _) =>
            Task.FromResult(extra.Contains(r) ? new WebTiming(10, 10) : new WebTiming(300, 300)),
            default, routes[0], healthOnly: extra);
        await routes[0].History.Strikes.Should().BeEqualTo(0);
        await JsonSerializer.Serialize(extra.Select(r => r.History)).Should().BeEqualTo(before);
        await all.Count.Should().BeEqualTo(4);
    }

    [Test]
    public async Task SingleProviderAndSmallRounds_CannotRearmAnOutage()
    {
        var routes = Routes();
        var now = Day.ToUnixTimeSeconds();
        var p = new WebRoutePolicy();
        WebHealthEvidence Round(int seconds, List<E2eRoute> candidates, int ms)
        {
            var picked = p.Select(candidates, now + seconds, candidates[0]);
            var batch = Batch(picked, ms, ms);
            var h = p.ObserveHealth(batch, batch[0], now + seconds);
            p.EndRound();
            return h;
        }
        var one = routes.Where(r => r.Front.Subid == "p0").ToList();
        await Round(0, routes, 0).Alert.Should().BeFalse();
        await Round(10, routes, 0).Alert.Should().BeTrue();
        await Round(30, one, 0).EpisodeActive.Should().BeTrue();
        await Round(60, one, 200).EpisodeActive.Should().BeTrue();
        await Round(90, routes.Take(2).ToList(), 200).EpisodeActive.Should().BeTrue();
        p.Configure(new() { MinimumMs = 20 });
        await Round(400, routes, 0).Alert.Should().BeFalse();
        await Round(410, routes, 0).Alert.Should().BeFalse();
        await Round(420, routes, 200).EpisodeActive.Should().BeFalse();
        await Round(430, routes, 0).Alert.Should().BeFalse();
        await Round(440, routes, 0).Alert.Should().BeTrue();
    }

    [Test]
    public async Task Confirmation_RespectsBusinessCooldownExpiryAndAbort()
    {
        var now = Day.ToUnixTimeSeconds();
        var routes = Routes().Take(6).Select(r => r with
        {
            Overall = new E2eRouteHistory { RouteKey = "all-" + r.Front.IndexId }
        }).ToList();
        var p = new WebRoutePolicy();
        p.Select(routes, now, routes[0]);
        var batch = Batch(routes, 200, 0);
        p.ObserveHealth(batch, batch[0], now);
        foreach (var r in routes.Skip(1))
        {
            r.History.Record(now, 0, false, true);
        }
        routes[1].Overall!.BusinessRetryAt = now + 600;
        var picked = p.Select(routes, now + 10, routes[0]);
        await picked.Contains(routes[1]).Should().BeFalse();
        await p.HealthOnly.Count.Should().BeEqualTo(4);
        p.EndRound();
        p.Select(routes, now + 20, routes[0]);
        await p.HealthOnly.Count.Should().BeEqualTo(4);
        p.EndRound();
        p.Select(routes, now + 121, routes[0]);
        await p.HealthOnly.Count.Should().BeEqualTo(0);
        await p.HealthCheckDue.Should().BeFalse();
    }

    [Test]
    public async Task SuspectBatch_ShortensCadence_AndSustainedOutageAlertsOnce()
    {
        var p = new WebRoutePolicy();
        var routes = Routes();
        var now = Day.ToUnixTimeSeconds();
        var list = new WebShortlist(false, 11, routes);
        var bad = Batch(routes.Take(7).ToList(), 200, 0);
        p.Select(routes, now, routes[0], shortlist: list);
        await p.WaitSeconds(0).Should().BeEqualTo(300);
        await p.ObserveHealth(bad, bad[0], now).Alert.Should().BeFalse();
        // The next vote must arrive inside MaxGapSeconds at the regular cadence.
        await p.WaitSeconds(0).Should().BeEqualTo(10);
        p.Select(routes, now + 10, routes[0], shortlist: list);
        await p.ObserveHealth(bad, bad[0], now + 10).Alert.Should().BeTrue();
        await p.WaitSeconds(0).Should().BeEqualTo(10);
        p.Select(routes, now + 20, routes[0], shortlist: list);
        await p.Verification.Count.Should().BeEqualTo(2);
        await p.ObserveHealth(bad, bad[0], now + 20).Alert.Should().BeFalse();
        await p.WaitSeconds(0).Should().BeEqualTo(300);
        // A sustained outage at the regular cadence stays one episode.
        p.Select(routes, now + 400, routes[0], shortlist: list);
        var h = p.ObserveHealth(bad, bad[0], now + 400);
        await h.Alert.Should().BeFalse();
        await h.Availability.Should().BeEqualTo("Degraded");
        await p.WaitSeconds(0).Should().BeEqualTo(300);
        // A small confirmation pair is neutral; a healthy batch ends the episode.
        await p.ObserveHealth(bad.Take(2).ToList(), bad[0], now + 410).Alert.Should().BeFalse();
        var good = Batch(routes.Take(7).ToList(), 200, 200);
        await p.ObserveHealth(good, good[0], now + 700).Votes.Should().BeEqualTo(0);
        p.ObserveHealth(bad, bad[0], now + 1000);
        await p.ObserveHealth(bad, bad[0], now + 1010).Alert.Should().BeTrue();
    }

    [Test]
    public async Task UnseenAndStrikingFronts_DoNotVote()
    {
        var p = new WebRoutePolicy();
        var routes = Routes();
        var now = Day.ToUnixTimeSeconds();
        for (var i = 1; i < 5; i++)
        {
            routes[i].History.Samples = 0;
            routes[i].History.TypicalMs = 0;
            routes[i].History.LastProbe = 0;
        }
        routes[5].History.Strikes = 1;
        routes[6].History.Strikes = 1;
        var batch = Batch(routes.Take(7).ToList(), 200, 0);
        for (var i = 0; i < 2; i++)
        {
            p.Select(routes, now + 2 * i, routes[0]);
            var h = p.ObserveHealth(batch, batch[0], now + 2 * i);
            await h.Availability.Should().BeEqualTo("Insufficient");
            await h.Votes.Should().BeEqualTo(0);
            await h.Alert.Should().BeFalse();
        }
    }

    [Test]
    public async Task AbandonedRound_KeepsVerificationRequest()
    {
        var p = new WebRoutePolicy();
        var routes = Routes();
        var now = Day.ToUnixTimeSeconds();
        var bad = Batch(routes.Take(7).ToList(), 200, 0);
        p.Select(routes, now, routes[0]);
        p.ObserveHealth(bad, bad[0], now);
        p.Select(routes, now + 10, routes[0]);
        await p.ObserveHealth(bad, bad[0], now + 10).Alert.Should().BeTrue();
        p.EndRound();
        await p.Health.Should().NotBeNull();
        p.Select(routes, now + 20, routes[0]);
        await p.Verification.Count.Should().BeEqualTo(2);
        // Settings change, manual switch or exception before ObserveHealth.
        p.EndRound();
        await p.Health.Should().BeNull();
        p.Select(routes, now + 30, routes[0]);
        await p.Verification.Count.Should().BeEqualTo(2);
        p.ObserveHealth(bad, bad[0], now + 30);
        p.EndRound();
        p.Select(routes, now + 40, routes[0]);
        await p.Verification.Count.Should().BeEqualTo(0);
    }
}
