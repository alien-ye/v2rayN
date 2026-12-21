namespace ServiceLib.Services;

public record E2eRoute(ProfileItem Front, ProfileItem Exit, ECoreType Core, E2eRouteHistory History)
{
    public static string Key(ProfileItem front, ProfileItem exit, ECoreType core, SpeedTestItem targets)
    {
        // Never store endpoints, credentials or test URLs in the history table.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            front,
            exit,
            core,
            targets.SpeedPingTestUrl,
            targets.SpeedTestUrl
        });
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    public CoreConfigContext? CreateContext(Config config)
    {
        if (Core is not (ECoreType.Xray or ECoreType.sing_box) || Front.IndexId == Exit.IndexId
            || !CanUse(Front, Core) || !CanUse(Exit, Core))
        {
            return null;
        }

        // Use the exact validated snapshots. Subscription wrappers or partial group
        // resolution would change the path that the user asked us to measure.
        var chain = new ProfileItem
        {
            IndexId = Utils.GetGuid(false),
            ConfigType = EConfigType.ProxyChain,
            CoreType = Core
        };
        chain.SetProtocolExtra(new ProtocolExtraItem
        {
            GroupType = nameof(EConfigType.ProxyChain),
            ChildItems = Utils.List2String([Front.IndexId, Exit.IndexId])
        });
        return new CoreConfigContext
        {
            Node = chain,
            AppConfig = config,
            RunCoreType = Core,
            SimpleDnsItem = config.SimpleDNSItem,
            AllProxiesMap = new() { [Front.IndexId] = Front, [Exit.IndexId] = Exit },
            IsWindows = Utils.IsWindows(),
            IsLinux = Utils.IsLinux(),
            IsMacOS = Utils.IsMacOS()
        };
    }

    public static bool CanUse(ProfileItem node, ECoreType core) =>
        !string.IsNullOrWhiteSpace(node.IndexId) && node.IndexId.IndexOfAny([',', '\r', '\n']) < 0
        && !node.IsComplex() && node.IsValid() && NodeValidator.Validate(node, core).Success;
}

public record E2eResult(E2eRoute Route, int Delay, double? Download);

public static class E2eSpeedtestService
{
    public const int ProbeLimit = 9;
    public const int DownloadLimit = 2;
    public const int SampleBytes = 4 * 1024 * 1024;

    public static List<E2eRoute> Select(IEnumerable<E2eRoute> candidates, long now)
    {
        var eligible = candidates.DistinctBy(r => r.History.RouteKey)
            .Where(r => r.History.Failures < 2 || now - r.History.LastProbe >= 600).ToList();
        var best = eligible.Where(r => r.History.Score(now) > 0)
            .OrderByDescending(r => r.History.Score(now)).Take(3);
        return best.Concat(eligible.OrderBy(r => r.History.LastProbe))
            .DistinctBy(r => r.History.RouteKey).Take(ProbeLimit).ToList();
    }

    public static async Task<List<E2eResult>> MeasureAsync(IEnumerable<E2eRoute> candidates, long now,
        Func<E2eRoute, bool, CancellationToken, Task<double>> probe, CancellationToken ct,
        E2eRoute? active = null, bool sampleSpeed = true)
    {
        var results = new List<E2eResult>();
        var selected = Select(candidates, now);
        if (active != null)
        {
            selected.Remove(active);
            selected.Insert(0, active);
        }
        foreach (var route in selected.Take(ProbeLimit))
        {
            ct.ThrowIfCancellationRequested();
            var delay = await probe(route, false, ct);
            results.Add(new E2eResult(route, (int)delay, null));
        }

        // Confirm the incumbent and sample one challenger with the oldest bandwidth data.
        var healthy = results.Where(r => r.Delay > 0).ToList();
        var best = healthy.OrderByDescending(r => r.Route == active)
            .ThenByDescending(r => r.Route.History.Score(now)).ThenBy(r => r.Delay).Take(1);
        var explore = healthy.OrderBy(r => r.Route.History.LastDownload).ThenBy(r => r.Delay);
        var downloads = sampleSpeed || (active != null && results[0].Delay <= 0) ? DownloadLimit : 0;
        foreach (var result in best.Concat(explore).Distinct().Take(downloads))
        {
            ct.ThrowIfCancellationRequested();
            var speed = await probe(result.Route, true, ct);
            results[results.IndexOf(result)] = result with { Download = speed };
        }

        ct.ThrowIfCancellationRequested();
        foreach (var result in results)
        {
            result.Route.History.Record(now, result.Delay, result.Download);
        }
        return results.OrderByDescending(r => r.Download > 0)
            .ThenByDescending(r => r.Route.History.Score(now)).ToList();
    }

    public static async Task<List<E2eResult>> RunAsync(List<string> frontIds, string exitId,
        Action<string> progress, CancellationToken ct)
    {
        var app = AppManager.Instance;
        var config = app.Config;
        var exit = await app.GetProfileItem(exitId);
        if (exit == null || exit.IsComplex())
        {
            return [];
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var routes = await LoadRoutesAsync(await app.GetProfileItemsOrderedByIndexIds(frontIds), exit,
            config.SpeedTestItem, null, now, ct);
        var results = await MeasureAsync(routes, now, async (route, download, token) =>
        {
            var label = download ? ResUI.LvTestSpeed : ResUI.LvTestDelay;
            progress($"{label} · {route.Front.Remarks} → {exit.Remarks}");
            return await ProbeAsync(route, config, download, token);
        }, ct);
        await SaveAsync(results);
        return results;
    }

    internal static async Task<List<E2eRoute>> LoadRoutesAsync(List<ProfileItem> fronts, ProfileItem exit,
        SpeedTestItem settings, ECoreType? forcedCore, long now, CancellationToken ct)
    {
        var db = SQLiteHelper.Instance;
        var cutoff = now - (30 * 86400);
        await db.ExecuteAsync($"delete from E2eRouteHistory where LastProbe < {cutoff}");
        var candidates = new Dictionary<string, (ProfileItem Front, ECoreType Core)>();
        foreach (var front in fronts)
        {
            var core = forcedCore ?? AppManager.Instance.GetCoreType(front, front.ConfigType);
            if (front.IndexId == exit.IndexId || core is not (ECoreType.Xray or ECoreType.sing_box)
                || !E2eRoute.CanUse(front, core) || !E2eRoute.CanUse(exit, core))
            {
                continue;
            }
            var key = E2eRoute.Key(front, exit, core, settings);
            candidates[key] = (front, core);
        }

        var routes = new List<E2eRoute>();
        foreach (var chunk in candidates.Keys.Chunk(Global.SqliteMaxBatchSize))
        {
            ct.ThrowIfCancellationRequested();
            var keys = chunk.ToList();
            var history = (await db.TableAsync<E2eRouteHistory>().Where(h => keys.Contains(h.RouteKey))
                .ToListAsync()).ToDictionary(h => h.RouteKey);
            foreach (var key in keys)
            {
                var (front, core) = candidates[key];
                routes.Add(new E2eRoute(front, exit, core, history.GetValueOrDefault(key) ?? new() { RouteKey = key }));
            }
        }

        return routes;
    }

    internal static async Task SaveAsync(List<E2eResult> results)
    {
        foreach (var result in results)
        {
            await SQLiteHelper.Instance.ReplaceAsync(result.Route.History);
        }
    }

    private static async Task<double> ProbeAsync(E2eRoute route, Config config, bool download, CancellationToken ct)
    {
        var context = route.CreateContext(config);
        if (context == null)
        {
            return 0;
        }

        var fileName = string.Format(Global.CoreSpeedtestConfigFileName, Utils.GetGuid(false));
        var path = Utils.GetBinConfigPath(fileName);
        try
        {
            var item = new ServerTestItem();
            var generated = await CoreConfigHandler.GenerateClientSpeedtestConfig(config, context, item, path);
            if (generated.Success != true)
            {
                return 0;
            }

            using var process = await CoreManager.Instance.RunSpeedtestCoreAsync(route.Core, fileName);
            if (process == null)
            {
                return 0;
            }
            try
            {
                await Task.Delay(500, ct);
                if (process.HasExited)
                {
                    return 0;
                }
                using var client = new HttpClient(new SocketsHttpHandler
                {
                    Proxy = new WebProxy($"socks5://{Global.Loopback}:{item.Port}"),
                    UseProxy = true,
                    MaxResponseDrainSize = 0,
                    AllowAutoRedirect = false
                });
                var settings = config.SpeedTestItem;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(download ? TimeSpan.FromSeconds(settings.SpeedTestTimeout) : Global.LocalFetch);
                var url = download ? settings.SpeedTestUrl : settings.SpeedPingTestUrl;
                var value = await MeasureHttpAsync(client, url, download, timeout.Token);
                return process.HasExited ? 0 : value;
            }
            finally
            {
                await process.StopAsync();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return 0;
        }
        finally
        {
            File.Delete(path);
        }
    }

    public static async Task<double> MeasureHttpAsync(HttpClient client, string url, bool download, CancellationToken ct,
        int byteLimit = SampleBytes)
    {
        var timer = Stopwatch.StartNew();
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (!download)
        {
            return Math.Max(1, timer.ElapsedMilliseconds);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[64 * 1024];
        var total = 0;
        while (total < byteLimit)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, byteLimit - total)), ct);
            if (read == 0)
            {
                break;
            }
            total += read;
        }
        // Include connection setup. Tiny error documents are not bandwidth samples.
        return total < buffer.Length ? 0 : total / 1_000_000d / timer.Elapsed.TotalSeconds;
    }
}
