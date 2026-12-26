namespace ServiceLib.Tests.Services;

public class WebAdaptivePeakTests
{
    private static readonly DateTimeOffset Day = new(2026, 1, 1, 16, 30, 0, TimeSpan.FromHours(8));

    private static List<E2eRoute> Routes(DateTimeOffset at, int count = 9)
    {
        return Enumerable.Range(0, count).Select(i =>
        {
            var h = new E2eRouteHistory { RouteKey = $"route{i}:5" };
            for (int n = 0; n < 5; n++)
            {
                h.Record(at.ToUnixTimeSeconds(), 200, false);
            }
            return new E2eRoute(new() { IndexId = i.ToString(), Subid = $"provider{i % 3}" },
                new(), ECoreType.sing_box, h)
            {
                Slots = new Dictionary<int, E2eRouteHistory> { [5] = h }
            };
        }).ToList();
    }

    private static List<E2eResult> Batch(List<E2eRoute> routes, Func<int, int> time) =>
        routes.Select((r, i) => new E2eResult(r, new(time(i), time(i)))).ToList();

    [Test]
    public async Task EarlyPeak_RequiresConfirmation_ThenThreeHealthyRounds()
    {
        var routes = Routes(Day);
        var detector = new WebAdaptivePeak();
        detector.Begin(routes, Day);
        var now = Day.ToUnixTimeSeconds();
        detector.Observe(Batch(routes, _ => 300), now);
        await detector.State.Should().BeEqualTo(WebLoadState.Rising);
        detector.Observe(Batch(routes, _ => 300), now + 30);
        await detector.Pending.Should().BeEqualTo(WebRefreshReason.Congestion);
        await detector.Begin(routes, Day.AddMinutes(1)).Should().BeEqualTo(WebRefreshReason.Congestion);
        await detector.State.Should().BeEqualTo(WebLoadState.Peak);
        await WebShortlist.Build(routes, Day, new(), detector.MeasuredPeak)!.Limit.Should().BeEqualTo(8);
        detector.Observe(Batch(routes, _ => 200), now + 60);
        detector.Observe(Batch(routes, _ => 200), now + 90);
        await detector.State.Should().BeEqualTo(WebLoadState.Recovering);
        detector.Observe(Batch(routes, _ => 200), now + 120);
        await detector.Pending.Should().BeEqualTo(WebRefreshReason.Recovery);
        await detector.State.Should().BeEqualTo(WebLoadState.Normal);
    }

    [Test]
    public async Task SingleProviderAndSharedFailures_DoNotImplyCongestion()
    {
        var routes = Routes(Day);
        var detector = new WebAdaptivePeak();
        detector.Begin(routes, Day);
        var now = Day.ToUnixTimeSeconds();
        for (var i = 0; i < 3; i++)
        {
            detector.Observe(Batch(routes, n => n % 3 == 0 ? 0 : 200), now++);
            detector.Observe(Batch(routes, _ => 0), now++);
            detector.Observe(Batch(routes, n => n % 3 == 0 ? 500 : 200), now++);
            detector.Observe(Batch(routes.Take(2).ToList(), _ => 500), now++);
            detector.Observe(routes.Select(r => new E2eResult(r, new(0, 0, 503))).ToList(), now++);
        }
        await detector.Inconclusive.Should().BeTrue();
        await detector.State.Should().BeEqualTo(WebLoadState.Normal);
        detector.Observe(Batch(routes, n => n < 3 ? 0 : 200), now++);
        detector.Observe(Batch(routes, n => n < 3 ? 0 : 200), now++);
        await detector.Peak.Should().BeTrue();
    }

    [Test]
    public async Task ConfirmedPeak_ExtendsPastMidnight_AndCanEndBeforeMidnight()
    {
        var detector = new WebAdaptivePeak();
        var late = Day.DateTime.Date.AddHours(23).AddMinutes(57);
        var time = new DateTimeOffset(late, Day.Offset);
        var routes = Routes(time);
        detector.Begin(routes, time);
        var now = time.ToUnixTimeSeconds();
        detector.Observe(Batch(routes, _ => 320), now);
        detector.Observe(Batch(routes, _ => 340), now + 60);
        await detector.Begin(routes, time.AddMinutes(4)).Should().BeEqualTo(WebRefreshReason.Boundary);
        await detector.Peak.Should().BeTrue();
        var fresh = new WebAdaptivePeak();
        fresh.Begin(routes, time);
        for (int i = 0; i < 3; i++)
        {
            fresh.Observe(Batch(routes, _ => 200), now + i * 30);
        }
        await fresh.Peak.Should().BeFalse();
    }

    [Test]
    public async Task StartupAndResume_RefreshOnceEvenIfBothEndpointsAreOffPeak()
    {
        var policy = new WebRoutePolicy();
        var routes = Routes(Day, 113);
        var local = Day.AddHours(17);
        policy.BeginRound(routes, local);
        await policy.Adaptive.LastRefresh.Should().BeEqualTo(WebRefreshReason.Startup);
        var list = WebShortlist.Build(routes, local, new())!;
        var selected = policy.Select(routes, local.ToUnixTimeSeconds(), routes[0], shortlist: list);
        await selected.Count.Should().BeEqualTo(9);
        await policy.WaitSeconds(0).Should().BeEqualTo(30);
        policy.BeginRound(routes, local.AddSeconds(30));
        await policy.Adaptive.LastRefresh.Should().BeEqualTo(WebRefreshReason.None);
        await policy.Adaptive.Heartbeat(local.AddDays(1)).Should().BeTrue();
        policy.BeginRound(routes, local.AddDays(1));
        await policy.Adaptive.LastRefresh.Should().BeEqualTo(WebRefreshReason.Resume);
        policy.BeginRound(routes, local.AddDays(1).AddSeconds(10));
        await policy.Adaptive.LastRefresh.Should().BeEqualTo(WebRefreshReason.None);
        policy.Adaptive.Heartbeat(local.AddDays(1).AddSeconds(15), true);
        policy.BeginRound(routes, local.AddDays(1).AddSeconds(15));
        await policy.Adaptive.LastRefresh.Should().BeEqualTo(WebRefreshReason.Network);
    }

    [Test]
    public async Task ShortGapAcrossBoundary_RechecksButRecentRestartDoesNot()
    {
        var routes = Routes(Day.AddMinutes(89));
        await new WebAdaptivePeak().Begin(routes, Day.AddMinutes(91)).Should().BeEqualTo(WebRefreshReason.Startup);
        await new WebAdaptivePeak().Begin(routes, Day.AddMinutes(89)).Should().BeEqualTo(WebRefreshReason.None);
        var detector = new WebAdaptivePeak();
        detector.Configure(new() { AdaptivePeak = new() { Enabled = false } });
        await detector.Begin(routes, Day.AddDays(1)).Should().BeEqualTo(WebRefreshReason.None);
        await detector.Heartbeat(Day.AddDays(2), true).Should().BeFalse();
    }

    [Test]
    public async Task InsufficientEvidence_ExpiresPendingVotesInBothDirections()
    {
        var routes = Routes(Day);
        var detector = new WebAdaptivePeak();
        detector.Begin(routes, Day);
        var now = Day.ToUnixTimeSeconds();
        var slow = Batch(routes, _ => 300);
        detector.Observe(slow, now);
        detector.Observe([], now + 601);
        await detector.State.Should().BeEqualTo(WebLoadState.Normal);
        detector.Observe(slow, now + 630);
        await detector.State.Should().BeEqualTo(WebLoadState.Rising);
        detector.Observe(slow, now + 660);
        detector.Observe(Batch(routes, _ => 200), now + 690);
        await detector.State.Should().BeEqualTo(WebLoadState.Recovering);
        detector.Observe([], now + 1300);
        await detector.State.Should().BeEqualTo(WebLoadState.Peak);
    }

    [Test]
    public async Task JitterAndBusinessTrips_RequireIndependentProviders()
    {
        var routes = Routes(Day);
        var now = Day.ToUnixTimeSeconds();
        var detector = new WebAdaptivePeak();
        detector.Begin(routes, Day);
        var batch = Batch(routes, _ => 200);
        detector.Observe(batch, now, routes[0]);
        detector.Observe(batch, now + 30, routes[3]);
        await detector.State.Should().BeEqualTo(WebLoadState.Normal);
        detector.Observe(batch, now + 60, routes[1]);
        await detector.State.Should().BeEqualTo(WebLoadState.Rising);
        detector.Observe(batch, now + 90);
        await detector.Peak.Should().BeTrue();

        var noisy = new WebAdaptivePeak();
        noisy.Begin(routes, Day);
        foreach (var route in routes)
        {
            route.History.JitterMs = 40;
        }
        noisy.Observe(batch, now);
        noisy.Observe(batch, now + 30);
        await noisy.Peak.Should().BeTrue();
    }

    [Test]
    public async Task LiveSettings_ValidateAndRetainLastGoodThresholds()
    {
        var path = Path.GetTempFileName();
        try
        {
            var file = new WebRouteSettingsFile(path);
            await File.WriteAllTextAsync(path, """{"AdaptivePeak":{"EnterConfirmRounds":1,"LatencyIncreasePercent":50}}""");
            await (await file.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Applied);
            var detector = new WebAdaptivePeak();
            detector.Configure(file.Current);
            var routes = Routes(Day);
            detector.Begin(routes, Day);
            detector.Observe(Batch(routes, _ => 280), Day.ToUnixTimeSeconds());
            await detector.Peak.Should().BeFalse();
            detector.Observe(Batch(routes, _ => 320), Day.ToUnixTimeSeconds() + 1);
            await detector.Peak.Should().BeTrue();
            await File.WriteAllTextAsync(path, """{"AdaptivePeak":{"JitterMultiplier":0}}""");
            await (await file.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Invalid);
            await file.Current.AdaptivePeak.EnterConfirmRounds.Should().BeEqualTo(1);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
