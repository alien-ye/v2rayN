using ServiceLib.Tests.CoreConfig;

namespace ServiceLib.Tests.Services;

public class E2eSpeedtestServiceTests
{
    private const long Now = 100000;

    private static E2eRoute Route(int id, ECoreType core = ECoreType.Xray)
    {
        var front = CoreConfigTestFactory.CreateSocksNode(core, $"front-{id}", "front");
        var exit = CoreConfigTestFactory.CreateSocksNode(core, "exit", "exit");
        exit.Port = 2080;
        return new E2eRoute(front, exit, core, new E2eRouteHistory { RouteKey = front.IndexId });
    }

    [Test]
    [Arguments(ECoreType.Xray)]
    [Arguments(ECoreType.sing_box)]
    public async Task SpeedConfig_ShouldDialExitViaFront(ECoreType core)
    {
        var route = Route(1, core);
        var context = route.CreateContext(CoreConfigTestFactory.CreateConfig(core))!;
        var generated = core == ECoreType.Xray
            ? new CoreConfigV2rayService(context).GenerateClientSpeedtestConfig(18080)
            : new CoreConfigSingboxService(context).GenerateClientSpeedtestConfig(18080);

        await generated.Success.Should().BeTrue();
        var json = JsonNode.Parse(generated.Data!.ToString()!)!;
        var outbounds = json["outbounds"]!.AsArray();
        var exit = outbounds[0]!;
        await exit["tag"]!.ToString().Should().BeEqualTo(Global.ProxyTag);
        var detour = core == ECoreType.Xray
            ? exit["streamSettings"]!["sockopt"]!["dialerProxy"]!
            : exit["detour"]!;
        var front = outbounds.Single(o => o!["tag"]!.ToString() == detour.ToString())!;
        static int Port(JsonNode node) => (node["server_port"] ?? node["settings"]!["port"])!.GetValue<int>();
        await Port(exit).Should().BeEqualTo(2080);
        await Port(front).Should().BeEqualTo(1080);
    }

    [Test]
    public async Task InvalidOrRepeatedHop_ShouldRejectEntireRoute()
    {
        var route = Route(1);
        var config = CoreConfigTestFactory.CreateConfig();
        await (route with { Exit = route.Front }).CreateContext(config).Should().BeNull();
        route.Exit.Port = 0;
        await route.CreateContext(config).Should().BeNull();
        route.Exit.Port = 2080;
        route.Front.ConfigType = EConfigType.PolicyGroup;
        await route.CreateContext(config).Should().BeNull();
    }

    [Test]
    public async Task History_ShouldSeparateExitCoreAndTarget()
    {
        var route = Route(1);
        var targets = CoreConfigTestFactory.CreateConfig().SpeedTestItem;
        string Key(ECoreType core = ECoreType.Xray) => E2eRoute.Key(route.Front, route.Exit, core, targets);
        var original = Key();
        await (Key(ECoreType.sing_box) != original).Should().BeTrue();
        route.Exit.Port++;
        await (Key() != original).Should().BeTrue();
        route.Exit.Port--;
        targets.SpeedTestUrl += "?new";
        await (Key() != original).Should().BeTrue();
    }

    [Test]
    public async Task TwoHundredCandidates_ShouldBoundDownloadsAndRotate()
    {
        var routes = Enumerable.Range(1, 200).Select(i => Route(i)).ToList();
        var downloads = 0;
        var probes = 0;
        var results = await E2eSpeedtestService.MeasureAsync(routes, Now, (route, download, _) =>
        {
            if (download)
            {
                downloads++;
                return Task.FromResult(downloads * 10d);
            }
            probes++;
            return Task.FromResult(probes == 1 ? 0d : 50d);
        }, default);

        await probes.Should().BeEqualTo(9);
        await downloads.Should().BeEqualTo(2);
        await results.First().Download!.Value.Should().BeEqualTo(20d);
        await results.Single(r => r.Delay == 0).Download.HasValue.Should().BeFalse();
        var next = E2eSpeedtestService.Select(routes, Now + 60);
        await next.Contains(results.First().Route).Should().BeTrue();
        await next.Count(r => r.History.LastProbe == 0).Should().BeEqualTo(6);
    }

    [Test]
    public async Task FailureCooldown_ShouldExpireAndOldSpeedShouldLoseItsBoost()
    {
        var route = Route(1);
        route.History.Record(Now - 5000, 40, 100);
        route.History.Record(Now, 40, null);
        var fresh = Route(2);
        fresh.History.Record(Now, 40, 5);
        await (route.History.Score(Now) < fresh.History.Score(Now)).Should().BeTrue();
        route.History.Record(Now, 0, null);
        route.History.Record(Now, 0, null);
        await E2eSpeedtestService.Select([route], Now + 599).Count.Should().BeEqualTo(0);
        await E2eSpeedtestService.Select([route], Now + 600).Count.Should().BeEqualTo(1);
    }

    [Test]
    public async Task Cancellation_ShouldNotPenalizeOrSavePartialResults()
    {
        var route = Route(1);
        using var cts = new CancellationTokenSource();
        try
        {
            await E2eSpeedtestService.MeasureAsync([route], Now, (_, _, _) =>
            {
                cts.Cancel();
                return Task.FromResult(0d);
            }, cts.Token);
            throw new InvalidOperationException("Expected cancellation");
        }
        catch (OperationCanceledException)
        {
            await route.History.LastProbe.Should().BeEqualTo(0L);
        }
    }

    [Test]
    public async Task FailedDownloads_ShouldNeverRecommendCachedSpeeds()
    {
        var route = Route(1);
        route.History.Record(Now - 30, 25, 50);
        var results = await E2eSpeedtestService.MeasureAsync([route], Now,
            (_, download, _) => Task.FromResult(download ? 0d : 30d), default);
        await results.Single().Download!.Value.Should().BeEqualTo(0d);
        await route.History.Score(Now).Should().BeEqualTo(0d);
        await route.History.SpeedMBps.Should().BeEqualTo(0d);
    }

    private class Handler(Stream content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(content) });
    }

    private class SampleStream(int length) : MemoryStream(new byte[length])
    {
        public long BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            BytesRead += read;
            return read;
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task HttpProbe_ShouldLimitBodyReads(bool download)
    {
        using var stream = new SampleStream(2 * E2eSpeedtestService.SampleBytes);
        using var client = new HttpClient(new Handler(stream));
        var measured = await E2eSpeedtestService.MeasureHttpAsync(client, "https://example.test", download, default);
        await (measured > 0).Should().BeTrue();
        await stream.BytesRead.Should().BeEqualTo(download ? (long)E2eSpeedtestService.SampleBytes : 0L);
    }
}
