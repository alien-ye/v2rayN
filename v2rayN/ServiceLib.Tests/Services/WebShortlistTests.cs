namespace ServiceLib.Tests.Services;

public class WebShortlistTests
{
    private static readonly DateTimeOffset Day = new(2026, 1, 1, 9, 0, 0, TimeSpan.FromHours(8));
    private static readonly long Now = Day.ToUnixTimeSeconds();

    private static E2eRoute Route(int id, int ms, int count = 5)
    {
        var h = new E2eRouteHistory { RouteKey = $"{id}:3" };
        for (var n = 0; n < count; n++)
        {
            h.Record(Now - 3600, ms, false);
        }
        return new(new() { IndexId = id.ToString(), Remarks = $"route {id}" }, new(), ECoreType.sing_box, h)
        {
            Slots = new Dictionary<int, E2eRouteHistory> { [3] = h }
        };
    }

    [Test]
    public async Task Peak_ReusesOnlyMatchingHours_AndRechecksPreviousWinners()
    {
        var routes = Enumerable.Range(1, 25).Select(i => Route(i, 100 + i)).ToList();
        var day = WebShortlist.Build(routes, Day, new())!;
        await day.Members.Count.Should().BeEqualTo(11);
        var evening = routes.Select((r, i) =>
        {
            var h = Route(i, 300 - i).History;
            return r with
            {
                History = h,
                Slots = new Dictionary<int, E2eRouteHistory> { [3] = r.History, [6] = h }
            };
        }).ToList();
        var peak = WebShortlist.Build(evening, Day.AddHours(9), new())!;
        await peak.Members.Count.Should().BeEqualTo(8);
        await peak.Members.First().Front.IndexId.Should().BeEqualTo("25");
        var later = evening.Select(r => r with { History = new() }).ToList();
        await WebShortlist.Build(later, Day.AddHours(12), new())!.Members.Count.Should().BeEqualTo(8);
        await WebShortlist.Build(routes, Day.AddHours(9), new())!.Members.Count.Should().BeEqualTo(0);
        await WebShortlist.Build(routes, Day.AddDays(8), new())!.Members.Count.Should().BeEqualTo(0);
    }

    [Test]
    public async Task Rotation_VisitsEveryOutsider_EvenOnSoftFailures()
    {
        var routes = Enumerable.Range(0, 113).Select(i => Route(i, 100 + i)).ToList();
        var list = WebShortlist.Build(routes, Day, new())!;
        var policy = new WebRoutePolicy();
        var visited = new HashSet<string>();
        for (var i = 0; i < 26; i++)
        {
            var time = Now + 138 * i;
            var batch = policy.Select(routes, time, routes[0], shortlist: list);
            await batch.Count.Should().BeEqualTo(9);
            await policy.WaitSeconds(12000).Should().BeEqualTo(126);
            await batch.Count(r => list.Members.Contains(r)).Should().BeEqualTo(5);
            var results = batch.Select(r => new E2eResult(r, new(0, 0, 503))).ToList();
            policy.ObserveRotation(results, routes[0], list, time);
            visited.UnionWith(batch.Select(r => r.Front.IndexId));
        }
        await visited.Count.Should().BeEqualTo(113);
    }

    [Test]
    public async Task ImprovedOutsider_GetsBoundedTrials_ThenPromotesAndCanDrop()
    {
        var routes = Enumerable.Range(0, 32).Select(i => Route(i, 200 + i)).ToList();
        var active = routes[0];
        var improved = routes[11];
        var policy = new WebRoutePolicy();
        for (var i = 0; i < 3; i++)
        {
            var local = Day.AddMinutes(5 * i);
            var before = WebShortlist.Build(routes, local, new())!;
            await before.Members.Contains(improved).Should().BeFalse();
            var batch = policy.Select(routes, local.ToUnixTimeSeconds(), active, shortlist: before);
            await batch.Contains(improved).Should().BeTrue();
            var results = await E2eSpeedtestService.MeasureAsync(batch, local.ToUnixTimeSeconds(),
                (r, _) => Task.FromResult(r == improved ? new WebTiming(100, 100) : new WebTiming(200, 200)),
                default, active);
            var after = WebShortlist.Build(routes, local, new())!;
            policy.ObserveRotation(results, active, after, local.ToUnixTimeSeconds());
        }
        var list = WebShortlist.Build(routes, Day.AddMinutes(11), new())!;
        await list.Members.First().Front.IndexId.Should().BeEqualTo("11");
        var pools = WebRoutePolicy.Pools(routes, active, Now + 660, new(), list);
        await pools.Rows.Count(r => r.Featured).Should().BeEqualTo(11);
        improved.History.Record(Now + 720, 0, false, true);
        await WebShortlist.Build(routes, Day.AddMinutes(12), new())!.Members.Contains(improved).Should().BeFalse();
    }

    [Test]
    public async Task Admission_RequiresSuccesses_AndRespectsBusinessCooldown()
    {
        var one = Route(1, 10, 1);
        var cooling = Route(2, 20) with { Overall = new() { BusinessRetryAt = Now + 600 } };
        var unreliable = Route(3, 30);
        unreliable.History.Reliability = 0.75;
        var jittery = Route(4, 40);
        jittery.History.JitterMs = 110;
        var good = Route(5, 200);
        List<E2eRoute> routes = [one, cooling, unreliable, jittery, good];
        var list = WebShortlist.Build(routes, Day, new())!;
        await list.Members.Single().Front.IndexId.Should().BeEqualTo("5");
        await WebShortlist.Build(routes, Day, new() { Shortlist = new() { Enabled = false } }).Should().BeNull();
    }

    [Test]
    public async Task BusinessTrip_DoesNotReusePreTripScoresForImmediatePromotion()
    {
        var history = new E2eRouteHistory();
        var r = Route(1, 100) with { Overall = history };
        history.Trip(Now, new());
        var local = Day.AddMinutes(20);
        history.BusinessRetryAt = 0;
        for (var i = 0; i < 3; i++)
        {
            await WebShortlist.Build([r], local, new())!.Members.Count.Should().BeEqualTo(0);
            history.Record(local.ToUnixTimeSeconds(), 100, false);
        }
        await WebShortlist.Build([r], local, new())!.Members.Count.Should().BeEqualTo(1);
    }

    [Test]
    public async Task PhaseChange_RefreshesEligibleRoutesOnceAndKeepsLiveSelection()
    {
        var routes = Enumerable.Range(0, 113).Select(i => Route(i, 100 + i)).ToList();
        var active = routes[0];
        routes[1].History.RetryAt = Now + 3600;
        var policy = new WebRoutePolicy();
        var normal = WebShortlist.Build(routes, Day, new())!;
        policy.Select(routes, Now, active, shortlist: normal);
        await policy.PeriodChanged(18).Should().BeTrue();
        var peak = new WebShortlist(true, 8, routes.TakeLast(8).ToList());
        var visited = new HashSet<string>();
        for (var i = 0; i < 14; i++)
        {
            var now = Now + i * 30;
            var batch = policy.Select(routes, now, active, shortlist: peak);
            await batch.First().Front.IndexId.Should().BeEqualTo("0");
            await batch.Count.Should().BeEqualTo(i == 13 ? 8 : 9);
            if (i == 0)
            {
                await batch.Skip(1).SequenceEqual(peak.Members).Should().BeTrue();
            }
            foreach (var item in batch.Skip(1))
            {
                await visited.Add(item.Front.IndexId).Should().BeTrue();
            }
            policy.ObserveRotation(batch.Select(r => new E2eResult(r, new(0, 0, 503))).ToList(), active, peak, now);
            if (i < 13)
            {
                await policy.WaitSeconds(12000).Should().BeEqualTo(18);
                await policy.WaitSeconds(40000).Should().BeEqualTo(5);
            }
        }
        await visited.Count.Should().BeEqualTo(111);
        await visited.Contains("1").Should().BeFalse();
        await policy.WaitSeconds(0).Should().BeEqualTo(138);
        await policy.PeriodChanged(21).Should().BeFalse();
        await policy.PeriodChanged(0).Should().BeTrue();
        var reset = policy.Select(routes, Now + 500, active, shortlist: normal);
        await reset.Skip(1).SequenceEqual(normal.Members.Skip(1).Take(8)).Should().BeTrue();
    }

    [Test]
    public async Task FixedInterval_DisablesAccelerationAndTransitionPass()
    {
        var policy = new WebRoutePolicy();
        policy.Configure(new() { Shortlist = new() { CoverageMinutes = 0, RefreshSeconds = 0 } });
        var routes = Enumerable.Range(0, 113).Select(i => Route(i, 100 + i)).ToList();
        var list = WebShortlist.Build(routes, Day, new())!;
        policy.Select(routes, Now, routes[0], shortlist: list);
        policy.Select(routes, Now, routes[0], shortlist: list with { Peak = true });
        await policy.WaitSeconds(10000).Should().BeEqualTo(300);
    }

    [Test]
    public async Task Settings_UseAlignedBuckets_AndValidateProbeBudget()
    {
        var s = new WebShortlistSettings();
        await s.IsPeak(17).Should().BeFalse();
        await s.IsPeak(18).Should().BeTrue();
        await s.IsPeak(0).Should().BeFalse();
        await (s with { PeakStartHour = 17 }).IsValid.Should().BeFalse();
        await (s with { CoverageMinutes = -1 }).IsValid.Should().BeFalse();
        await (s with { RefreshSeconds = 5 }).IsValid.Should().BeFalse();
        await (s with { RequestsPerProbe = 4 }).IsValid.Should().BeTrue();
        await (s with { RequestsPerProbe = 5 }).IsValid.Should().BeFalse();
        await (s with { RotationSlots = 5 }).IsValid.Should().BeFalse();
        await (s with { MinSuccesses = 6 }).IsValid.Should().BeFalse();
        var custom = new WebRouteSettings { Shortlist = s with { NormalSize = 4 } };
        var routes = Enumerable.Range(1, 20).Select(i => Route(i, 100 + i)).ToList();
        await WebShortlist.Build(routes, Day, custom)!.Members.Count.Should().BeEqualTo(4);
    }
}
