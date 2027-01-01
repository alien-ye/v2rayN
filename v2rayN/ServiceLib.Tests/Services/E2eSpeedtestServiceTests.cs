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
        await Key().Should().BeEqualTo(original);
        targets.SpeedPingTestUrl += "?new";
        await (Key() != original).Should().BeTrue();
    }

    [Test]
    public async Task Cancellation_ShouldNotPenalizeOrSavePartialResults()
    {
        var route = Route(1);
        using var cts = new CancellationTokenSource();
        try
        {
            await E2eSpeedtestService.MeasureAsync([route], Now, (_, _) =>
            {
                cts.Cancel();
                return Task.FromResult(default(WebTiming));
            }, cts.Token);
            throw new InvalidOperationException("Expected cancellation");
        }
        catch (OperationCanceledException)
        {
            await route.History.LastProbe.Should().BeEqualTo(0L);
        }
    }

    private class ResourceHandler(int delta) : HttpMessageHandler
    {
        public List<int> Sizes { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var size = int.Parse(request.RequestUri!.Query.Split('=')[1]);
            Sizes.Add(size);
            var length = size == 1 ? size : size + delta;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[length])
            });
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(1)]
    public async Task ResourceProbe_ShouldWarmUpAndRequireExactSmallBody(int delta)
    {
        var handler = new ResourceHandler(delta);
        using var client = new HttpClient(handler);
        var elapsed = await WebPageComparison.MeasureAsync(client, default);
        await string.Join(",", handler.Sizes).Should().BeEqualTo("1,16384");
        await (elapsed > 0).Should().BeEqualTo(delta == 0);
    }

    private class Handler(HttpStatusCode status) : HttpMessageHandler
    {
        public List<HttpMethod> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.Method);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new ForbiddenContent() });
        }
    }

    private class ForbiddenContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("Must not read a body");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Test]
    [Arguments(204, CrossCheckProbe.NoContent)]
    [Arguments(200, CrossCheckProbe.UnexpectedResponse)]
    [Arguments(503, CrossCheckProbe.UnexpectedResponse)]
    public async Task CrossCheck_SendsOneGetWithoutReadingBody(int status, CrossCheckProbe expected)
    {
        var handler = new Handler((HttpStatusCode)status);
        using var client = new HttpClient(handler);
        var result = await WebRouteCrossCheck.ProbeAsync(client, default);
        await result.Should().BeEqualTo(expected);
        await handler.Requests.Single().Should().BeEqualTo(HttpMethod.Get);
    }

    [Test]
    [Arguments("generate_204", 204, "GET", true)]
    [Arguments("generate_204", 200, "GET", false)]
    [Arguments("ping", 200, "HEAD", true)]
    [Arguments("ping", 302, "HEAD", false)]
    [Arguments("ping", 503, "HEAD", false)]
    public async Task HttpProbe_ShouldOnlyUseResponseHeaders(string path, int status, string method, bool success)
    {
        var handler = new Handler((HttpStatusCode)status);
        using var client = new HttpClient(handler);
        var timing = await E2eSpeedtestService.MeasureHttpAsync(client, $"https://example.test/{path}", default);
        await timing.Success.Should().BeEqualTo(success);
        await handler.Requests.Count.Should().BeEqualTo(success ? 2 : 1);
        await handler.Requests.All(m => m.Method == method).Should().BeTrue();
    }

    [Test]
    [Arguments(204, 3)]
    [Arguments(503, 1)]
    public async Task TripleProbe_UsesWarmMeanAndStopsOnFirstFailure(int status, int count)
    {
        var handler = new Handler((HttpStatusCode)status);
        using var client = new HttpClient(handler);
        var result = await E2eSpeedtestService.MeasureHttpAsync(client, "https://example.test/generate_204", default, 3);
        await handler.Requests.Count.Should().BeEqualTo(count);
        await (result.ThirdMs > 0).Should().BeEqualTo(count == 3);
        var sample = new WebTiming(1000, 200) { ThirdMs = 300 };
        await sample.WarmMs.Should().BeEqualTo(250d);
        await sample.Cost.Should().BeEqualTo(400d);
        await new WebTiming(1000, 200).Cost.Should().BeEqualTo(360d);
    }

    [Test]
    public async Task LargePool_ShouldExploreDespiteMajorityFailuresAndKeepHealthyLeaders()
    {
        var routes = Enumerable.Range(1, 200).Select(i => Route(i)).ToList();
        var policy = new WebRoutePolicy();
        var current = routes.Last();
        var dead = routes.Take(130).ToHashSet();
        var bounded = true;
        for (var i = 0; i < 100; i++)
        {
            var now = Now + (i * 300);
            var selected = policy.Select(routes, now, current);
            bounded &= selected.Count <= 9 && selected.Contains(current)
                && selected.All(r => r.RetryAt <= now);
            await E2eSpeedtestService.MeasureAsync(selected, now,
                (r, _) => Task.FromResult(dead.Contains(r) ? default : new WebTiming(500, 100)), default, current);
        }

        await bounded.Should().BeTrue();
        await routes.All(r => r.History.Samples > 0).Should().BeTrue();
        await dead.All(r => r.History.Strikes >= 2).Should().BeTrue();
        await (routes[130].History.Samples > routes[150].History.Samples).Should().BeTrue();
        await (routes[140].History.Samples > 1).Should().BeTrue();
    }
}
