namespace ServiceLib.Tests.Services;

public class WebJournalTests
{
    private static AutoE2ePlan Plan() => new()
    {
        Port = 1,
        Fronts = [new() { IndexId = "first", Remarks = "front", Address = "secret.invalid", Subid = "private-id" }],
        Exit = new() { IndexId = "exit", Remarks = "exit" },
        Sources = new Dictionary<string, WebRouteSource> { ["first"] = new("sub", "policy", true) }
    };

    [Test]
    public async Task Traffic_OnlyCountsObservedDeltasAndExcludesPinnedProbes()
    {
        var plan = Plan();
        var sampler = new WebTrafficSampler(plan);
        var tag = plan.Tag(plan.Fronts[0]);
        var item = new ConnectionItem
        {
            id = "a",
            chains = [tag, Global.ProxyTag],
            upload = 20,
            download = 200,
            metadata = new() { host = "Site.EXAMPLE.", processPath = "secret" }
        };
        var first = sampler.Sample([item, item, item with { id = "probe", chains = [tag] },
            item with { id = "unknown", chains = ["other", Global.ProxyTag] }]);
        await first.Single().Should().BeEqualTo(new WebTrafficDelta(tag, "site.example", 1, 20, 200));
        await sampler.Sample([item]).Count.Should().BeEqualTo(0);
        var next = sampler.Sample([item with { download = 500 }, item with { id = "b" }]);
        await next.Single().Should().BeEqualTo(new WebTrafficDelta(tag, "site.example", 1, 20, 500));
        foreach (var value in new[] { "127.0.0.1", "fd00::1", "site.test/path?secret", "a@b.test" })
        {
            var direct = item with { id = value, chains = ["direct"], metadata = new() { host = value } };
            await sampler.Sample([direct]).Single().Host.Should().BeEqualTo("");
        }
    }

    [Test]
    public async Task Round_ProjectsOnlyReplayFieldsAndKeepsRetries()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var plan = Plan();
            var journal = new WebProbeJournal(dir.FullName, _ => { });
            var usage = new WebRouteUsage(plan, "", _ => { });
            var now = DateTimeOffset.Now;
            var h = new E2eRouteHistory { RouteKey = "hidden" };
            for (var i = 0; i < 4; i++)
            {
                h.Record(now.ToUnixTimeSeconds(), 200, false);
            }
            var route = new E2eRoute(plan.Fronts[0], plan.Exit, ECoreType.sing_box, h) { Overall = h };
            var diagnostic = new E2eRoute(new() { IndexId = "diag" }, plan.Exit, ECoreType.sing_box, new() { RouteKey = "hidden" });
            var detector = new WebAdaptivePeak();
            detector.Begin([route], now);
            var good = new WebTiming(400, 110) { ThirdMs = 120, Retried = true };
            var tag = plan.Tag(route.Front);
            var options = new WebRouteSettings { Scoring = new() { Enabled = true, ColdSpikeMs = 350 } };
            using (var trace = new WebRoundTrace(plan, usage, journal, options, now, tag, detector, [route, diagnostic], null))
            {
                trace.HealthOnly = new HashSet<E2eRoute> { diagnostic };
                trace.KnownBeforeProbe = new HashSet<E2eRoute> { route };
                trace.CanVote = new HashSet<E2eRoute> { route, diagnostic };
                trace.Attempt(route, new(0, 0, TimedOut: true), []);
                trace.Attempt(route, good, [new { Status = 204, Ms = 400 }]);
                trace.Results = [new(route, good), new(diagnostic, good)];
                detector.Observe([trace.Results[0]], now.ToUnixTimeSeconds());
                trace.Outcome = "Complete";
                trace.After = tag;
            }
            var text = await File.ReadAllTextAsync(dir.GetFiles().Single().FullName);
            foreach (var secret in new[] { plan.Password, "secret.invalid", "private-id", "hidden" })
            {
                await text.Contains(secret).Should().BeFalse();
            }
            var entry = JsonNode.Parse(text)!;
            await entry["Session"]!.ToString().Should().BeEqualTo(usage.Session);
            await entry["Evidence"]!["Inconclusive"]!.GetValue<bool>().Should().BeTrue();
            await entry["Samples"]!.AsArray().Count.Should().BeEqualTo(1);
            var check = entry["HealthChecks"]![0]!;
            await check["KnownBeforeProbe"]!.GetValue<bool>().Should().BeFalse();
            await check["CanVote"]!.GetValue<bool>().Should().BeTrue();
            await check["Score"].Should().BeNull();
            await check["Scoring"].Should().BeNull();
            var row = entry["Samples"]![0]!;
            await row["KnownBeforeProbe"]!.GetValue<bool>().Should().BeTrue();
            await row["Reference"]!["Cost"]!.GetValue<double>().Should().BeEqualTo(200d);
            await row["Attempts"]!.AsArray().Count.Should().BeEqualTo(2);
            await row["Timing"]!["ThirdMs"]!.GetValue<int>().Should().BeEqualTo(120);
            await row["Timing"]!["Cost"]!.GetValue<double>().Should().BeEqualTo(172d);
            await row["Scoring"]!["Cost"]!.GetValue<double>().Should().BeEqualTo(143.5);
            await row["Scoring"]!["ColdSpike"]!.GetValue<bool>().Should().BeTrue();
            await row["Route"]!["PolicyGroup"]!.ToString().Should().BeEqualTo("policy");
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Test]
    public async Task Journal_OptInAndRetentionProtectOtherFiles()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var journal = new WebProbeJournal(dir.FullName, _ => { });
            var day = DateTimeOffset.Now;
            journal.Append(true, day, new(), new { });
            journal.Append(false, day, new() { Rounds = false }, new { });
            await dir.GetFiles().Length.Should().BeEqualTo(0);
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "custom-2020-01-01.jsonl"), "");
            journal.Append(true, day.AddDays(-15), new() { Domains = true }, new { });
            journal.Append(false, day.AddDays(-13), new(), new { });
            journal.Append(false, day, new(), new { });
            await dir.GetFiles().Length.Should().BeEqualTo(3);
            await dir.GetFiles("traffic-*").Length.Should().BeEqualTo(0);
            await (new WebRouteSettings { Journal = new() { SampleSeconds = 0 } }).IsValid.Should().BeFalse();
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
