namespace ServiceLib.Tests.Services;

public class WebCircuitTests
{
    private static WebRouteFailureMonitor Monitor()
    {
        var monitor = new WebRouteFailureMonitor();
        monitor.Select("current");
        return monitor;
    }

    [Test]
    public async Task DifferentTargets_TripEvenDuringBurstThrottle_ExpireAndReset()
    {
        var monitor = Monitor();
        bool Error(int ms, string host) => monitor.ShouldRecheck("current", "current", ms, host);
        await Error(0, "a.test").Should().BeFalse();
        await Error(1, "a.test").Should().BeFalse();
        await Error(2, "a.test").Should().BeTrue();
        await Error(3, "b.test").Should().BeFalse();
        await Error(4, "A.test").Should().BeFalse();
        await monitor.Snapshot(4).Tripped.Should().BeFalse();
        await Error(5, "c.test").Should().BeTrue();
        await monitor.Snapshot(6).Should().BeEqualTo(new WebFailureEvidence(6, 3, true, false));
        await monitor.Snapshot(60002).Tripped.Should().BeFalse();
        monitor.Select("next", 61000);
        await monitor.Snapshot(61000).Errors.Should().BeEqualTo(0);
        for (var i = 0; i < 5; i++)
        {
            monitor.ShouldRecheck("next", "next", 62000 + i, $"host{i}");
        }
        await monitor.Snapshot(63000).Shared.Should().BeTrue();
        await monitor.Snapshot(185000).Shared.Should().BeFalse();
    }

    [Test]
    public async Task ProbeHostsAndPackets_DoNotSupplyBusinessEvidence()
    {
        const string failedDial = "open connection to a.test:443 using outbound/shadowsocks[e2e-0123456789ABCDEF]: dial tcp 192.0.2.2:443: i/o timeout";
        await WebRouteFailureMonitor.TryParse(failedDial, out _, out var code).Should().BeTrue();
        await code.Should().BeEqualTo(0);
        string? Host(string value) => WebRouteFailureMonitor.Destination(
            $"connection: open connection to {value}:443 using outbound/shadowsocks[test]", "probe.test");
        foreach (var name in new[] { "probe.test", "CP.cloudflare.com.", "speed.cloudflare.com" })
        {
            await (Host(name) == null).Should().BeTrue();
        }
        await Host("Example.TEST")!.Should().BeEqualTo("example.test");
        await Host("192.0.2.1")!.Should().BeEqualTo("192.0.2.1");
        await (WebRouteFailureMonitor.Destination("listen packet connection using outbound/shadowsocks[test]", null) == null)
            .Should().BeTrue();
    }

    [Test]
    public async Task HotReload_ValidatesNestedOptionsAndPreservesOldFiles()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, WebRouteSettingsFile.FileName);
            var file = new WebRouteSettingsFile(path);
            await File.WriteAllTextAsync(path, """{"MinimumMs": 30}""");
            await file.RefreshAsync();
            await file.Current.CircuitBreaker.Errors.Should().BeEqualTo(5);
            await File.WriteAllTextAsync(path, """{"CircuitBreaker":{"Errors":8,"DistinctTargets":4}}""");
            await (await file.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Applied);
            await file.Current.CircuitBreaker.Errors.Should().BeEqualTo(8);
            foreach (var bad in new[] { "null", """{"Errors":2,"DistinctTargets":3}""",
                """{"WindowSeconds":0}""", """{"CooldownMinutes":30,"MaxCooldownMinutes":15}""" })
            {
                await File.WriteAllTextAsync(path, "{\"CircuitBreaker\":" + bad + "}");
                await (await file.RefreshAsync()).Should().BeEqualTo(WebSettingsChange.Invalid);
                await file.Current.CircuitBreaker.Errors.Should().BeEqualTo(8);
            }
            var monitor = Monitor();
            monitor.Configure(new() { Errors = 2, DistinctTargets = 2 });
            monitor.ShouldRecheck("current", "current", 10, "a");
            await monitor.ShouldRecheck("current", "current", 20, "b").Should().BeTrue();
            monitor.Configure(new() { Enabled = false });
            await monitor.Snapshot(21).Tripped.Should().BeFalse();
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private static E2eResult Sample(string name, int ms)
    {
        var route = new E2eRoute(new() { IndexId = name, Remarks = name, Password = "secret-value" },
            new() { IndexId = "exit", Remarks = "exit" }, ECoreType.sing_box, new() { RouteKey = name + ":0" })
        {
            Overall = new() { RouteKey = name }
        };
        route.History.Record(100, ms, false);
        return new(route, new(ms, ms));
    }

    [Test]
    [Arguments(true, false, WebRouteReason.BusinessFailover)]
    [Arguments(false, false, WebRouteReason.BusinessUnverified)]
    [Arguments(true, true, WebRouteReason.SharedFailure)]
    public async Task SuccessfulActiveProbe_RequiresVerifiedAlternative(bool verified, bool shared, WebRouteReason expected)
    {
        var active = Sample("active", 100);
        var backup = Sample("backup", 250);
        var policy = new WebRoutePolicy();
        policy.Switched(99);
        var ordinary = policy.Choose(active, [active, backup], 100);
        var calls = 0;
        var decision = await WebRouteFailureMonitor.VerifyAsync(ordinary, new(5, 3, true, shared),
            "https://primary.test/generate_204", (route, _) =>
            {
                if (route != backup.Route)
                {
                    throw new InvalidOperationException();
                }
                calls++;
                return Task.FromResult(verified ? CrossCheckProbe.NoContent : CrossCheckProbe.ConnectionFailed);
            }, default);
        await decision.Reason.Should().BeEqualTo(expected);
        await calls.Should().BeEqualTo(shared ? 0 : 1);
        await decision.Selected.Should().BeEqualTo(verified && !shared ? backup : active);
    }

    [Test]
    public async Task BusinessCooldown_SurvivesSuccessAndRescue_DoublesAndCaps()
    {
        var route = Sample("old", 100).Route;
        var other = Sample("new", 200).Route;
        var history = route.Overall!;
        long now = 1000;
        foreach (var expected in new[] { 15, 30, 60, 120, 240, 480, 960, 1920, 2880, 2880 })
        {
            await history.Trip(now, new()).Should().BeEqualTo(expected);
            history.Record(now, 100, false);
            await route.RetryAt.Should().BeEqualTo(now + expected * 60);
            await new WebRoutePolicy().Select([route, other], now, other, true).Contains(route).Should().BeFalse();
            now = route.RetryAt;
        }
        await history.Trip(now + 172801, new()).Should().BeEqualTo(15);
    }

    private sealed class Clock : TimeProvider
    {
        public long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(Milliseconds);
    }

    [Test]
    public async Task Usage_RecordsIntervalsAndReasonsWithoutSecretsOrDuplicateCheckpoints()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, WebRouteUsage.FileName);
            var a = Sample("a", 100);
            var b = Sample("b", 300);
            var plan = new AutoE2ePlan { Fronts = [a.Route.Front, b.Route.Front], Exit = a.Route.Exit, Port = 0 };
            var clock = new Clock();
            var usage = new WebRouteUsage(plan, path, _ => throw new IOException(), clock);
            usage.Observe(plan.Tag(a.Route.Front));
            clock.Milliseconds = 61000;
            usage.Observe(plan.Tag(a.Route.Front));
            usage.Observe(plan.Tag(a.Route.Front));
            clock.Milliseconds += 3000;
            usage.Observe(plan.Tag(b.Route.Front), "BusinessFailover", new(5, 3, true, false), 15);
            clock.Milliseconds += 2000;
            usage.Observe(plan.Tag(a.Route.Front));
            clock.Milliseconds += 3500;
            usage.Observe(null, "MonitorStopped");
            usage.Observe(null, "MonitorStopped");
            var lines = await File.ReadAllLinesAsync(path);
            await lines.Any(l => l.Contains("secret-value")).Should().BeFalse();
            var rows = lines.Select(l => JsonNode.Parse(l)!).ToArray();
            await string.Join(",", rows.Select(r => r["Event"]!.ToString())).Should().BeEqualTo("Start,Checkpoint,Switch,Switch,Stop");
            await rows[2]["DurationMs"]!.GetValue<long>().Should().BeEqualTo(64000L);
            await rows[2]["Targets"]!.GetValue<int>().Should().BeEqualTo(3);
            await rows[2]["Reason"]!.ToString().Should().BeEqualTo("BusinessFailover");
            await rows[3]["Reason"]!.ToString().Should().BeEqualTo("External");
            await rows[4]["DurationMs"]!.GetValue<long>().Should().BeEqualTo(3500L);
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
