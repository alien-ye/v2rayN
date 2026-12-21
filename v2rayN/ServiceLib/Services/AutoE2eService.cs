using System.Net.Http.Json;

namespace ServiceLib.Services;

public sealed class AutoE2eService(AutoE2ePlan plan, SpeedTestItem settings, int apiPort, Action<string> report)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private readonly string _selectorUrl = $"http://{Global.Loopback}:{apiPort}/proxies/{Global.ProxyTag}";
    private readonly WebRoutePolicy _policy = new();
    private readonly WebPageComparison _page = new();
    private bool _unreachable;
    private bool _building;
    private volatile WebRoutePools? _pools;
    public WebRoutePools? Pools => _pools;
    private E2eProfileMap? _profiles;

    public async Task RunAsync(CancellationToken ct)
    {
        using var api = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        try
        {
            // Core startup can take longer than Process.Start, especially with TUN.
            for (var attempt = 0; attempt < 10; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                try
                {
                    await ReadActiveAsync(api, ct);
                    break;
                }
                catch (HttpRequestException)
                {
                    // Retry while the controller is starting.
                }
            }
            var followUp = false;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await RunRoundAsync(api, ct);
                    if (_building)
                    {
                        followUp = false;
                        await Task.Delay(TimeSpan.FromSeconds(2), ct);
                        continue;
                    }
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    report(AutoE2ePlan.Text("AutoFailed"));
                }
                // Allow at most one quick follow-up per regular round.
                followUp = !followUp && (_policy.AwaitingConfirmation || _unreachable);
                await Task.Delay(followUp ? TimeSpan.FromSeconds(_unreachable ? 30 : 10) : Interval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A core reload or shutdown cancels the current probe before replacing its selector.
        }
        catch (Exception ex)
        {
            Logging.SaveLog(nameof(AutoE2eService), ex);
        }
    }

    private async Task<string> ReadActiveAsync(HttpClient api, CancellationToken ct)
    {
        var selector = await api.GetFromJsonAsync<JsonObject>(_selectorUrl, ct);
        return selector?["now"]?.GetValue<string>() ?? throw new InvalidDataException();
    }

    public async Task RunRoundAsync(HttpClient api, CancellationToken ct)
    {
        var local = DateTimeOffset.Now;
        var now = local.ToUnixTimeSeconds();
        var current = await ReadActiveAsync(api, ct);
        _profiles ??= await E2eProfileMap.CreateAsync(plan.Fronts.Append(plan.Exit));
        var routes = await E2eSpeedtestService.LoadRoutesAsync(plan.Fronts, plan.Exit, settings,
            ECoreType.sing_box, local, ct, _profiles);
        var active = routes.Single(r => plan.Tag(r.Front) == current);
        _building = routes.Count > E2eSpeedtestService.ProbeLimit && !_policy.AwaitingConfirmation
            && routes.Any(r => r.LastProbe == 0);
        var selected = _policy.Select(routes, now, active, _unreachable);
        var results = await E2eSpeedtestService.MeasureAsync(selected, now, ProbeAsync, ct, active);
        _unreachable = results.All(r => !r.Timing.Success);
        await E2eSpeedtestService.SaveAsync(results);
        var previous = results.Single(r => r.Route == active);
        var decision = _policy.Choose(previous, results, now, _building);
        var next = decision.Selected;
        WebPageResult? page = null;
        if (!_building && next == previous && !_policy.AwaitingConfirmation && !_policy.Holding(now)
            && _page.Candidate(previous, results, now) is { } other)
        {
            // Sequential requests avoid measuring competition on the shared exit.
            var activeMs = await ViaRouteAsync(active, WebPageComparison.MeasureAsync, ct);
            var otherMs = await ViaRouteAsync(other.Route, WebPageComparison.MeasureAsync, ct);
            page = _page.Compare(previous, other, activeMs, otherMs, now);
            if (page.Switch)
            {
                next = other;
                decision = decision with { Selected = next };
            }
        }
        var changed = next != previous;
        if (changed)
        {
            // A manual change while measuring takes precedence.
            if (await ReadActiveAsync(api, ct) != current)
            {
                report(AutoE2ePlan.Text("ManualChange"));
                return;
            }
            var name = plan.Tag(next.Route.Front);
            using var response = await api.PutAsJsonAsync(_selectorUrl, new { name }, ct);
            response.EnsureSuccessStatusCode();
            if (await ReadActiveAsync(api, ct) != name)
            {
                throw new InvalidDataException();
            }
            _policy.Switched(now);
        }

        var pools = WebRoutePolicy.Pools(routes, next.Route, now);
        _pools = pools;
        report(WebRouteLog.Format(decision, results.Count, pools, page));
    }

    private Task<WebTiming> ProbeAsync(E2eRoute route, CancellationToken ct) =>
        ViaRouteAsync(route, (client, token) => E2eSpeedtestService.MeasureHttpAsync(client, settings.SpeedPingTestUrl, token), ct);

    private async Task<T> ViaRouteAsync<T>(E2eRoute route, Func<HttpClient, CancellationToken, Task<T>> probe, CancellationToken ct)
        where T : struct
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Global.LocalFetch);
        using var client = new HttpClient(new SocketsHttpHandler
        {
            Proxy = new WebProxy($"socks5://{Global.Loopback}:{plan.Port}")
            {
                Credentials = new NetworkCredential(plan.Tag(route.Front), plan.Password)
            },
            UseProxy = true,
            MaxResponseDrainSize = 0,
            AllowAutoRedirect = false
        });
        try
        {
            return await probe(client, timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return default;
        }
    }
}
