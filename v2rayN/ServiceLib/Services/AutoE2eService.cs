using System.Net.Http.Json;

namespace ServiceLib.Services;

public sealed class AutoE2eService(AutoE2ePlan plan, SpeedTestItem settings, int apiPort, Action<string> report)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private readonly string _selectorUrl = $"http://{Global.Loopback}:{apiPort}/proxies/{Global.ProxyTag}";
    private long _lastSwitch;
    private long _lastSample;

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
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await RunRoundAsync(api, ct);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    report(AutoE2ePlan.Text("AutoFailed"));
                }
                await Task.Delay(Interval, ct);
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
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var current = await ReadActiveAsync(api, ct);
        var routes = await E2eSpeedtestService.LoadRoutesAsync(plan.Fronts, plan.Exit, settings,
            ECoreType.sing_box, now, ct);
        var active = routes.Single(r => plan.Tag(r.Front) == current);
        var results = await E2eSpeedtestService.MeasureAsync(routes, now, ProbeAsync, ct, active,
            now - _lastSample >= 900);
        if (results.Any(r => r.Download.HasValue))
        {
            _lastSample = now;
        }
        await E2eSpeedtestService.SaveAsync(results);
        var previous = results.Single(r => r.Route == active);
        var next = Choose(previous, results, now, _lastSwitch);
        var changed = next != previous;
        if (changed)
        {
            // A manual change while measuring takes precedence.
            if (await ReadActiveAsync(api, ct) != current)
            {
                return;
            }
            var name = plan.Tag(next.Route.Front);
            using var response = await api.PutAsJsonAsync(_selectorUrl, new { name }, ct);
            response.EnsureSuccessStatusCode();
            if (await ReadActiveAsync(api, ct) != name)
            {
                throw new InvalidDataException();
            }
            _lastSwitch = now;
        }

        var label = AutoE2ePlan.Text(changed ? "AutoSwitch" : "AutoActive");
        var delay = next.Delay > 0 ? $"{next.Delay} ms" : ResUI.OperationFailed;
        var samples = results.Where(r => r.Download.HasValue).Select(r =>
            $"{r.Route.Front.Remarks} {r.Download:0.00} MB/s");
        report($"{label} · {next.Route.Front.Remarks} → {plan.Exit.Remarks} · {delay} · {results.Count}/{routes.Count}"
            + (results.Any(r => r.Download.HasValue) ? $" · {string.Join(" / ", samples)}" : ""));
    }

    public static E2eResult Choose(E2eResult current, List<E2eResult> results, long now, long lastSwitch)
    {
        var best = results.Where(r => r.Delay > 0 && r.Download > 0)
            .MaxBy(r => r.Route.History.Score(now));
        if (best == null || best == current)
        {
            return current;
        }
        if (current.Delay <= 0 || current.Download <= 0)
        {
            return best;
        }
        if (now - lastSwitch < 600 || best.Route.History.Score(now) < current.Route.History.Score(now) + 5)
        {
            return current;
        }
        return best;
    }

    private async Task<double> ProbeAsync(E2eRoute route, bool download, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(download ? TimeSpan.FromSeconds(settings.SpeedTestTimeout) : Global.LocalFetch);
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
            var url = download ? settings.SpeedTestUrl : settings.SpeedPingTestUrl;
            return await E2eSpeedtestService.MeasureHttpAsync(client, url, download, timeout.Token, 1024 * 1024);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return 0;
        }
    }
}
