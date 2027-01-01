namespace ServiceLib.Services;

public record E2eRoute(ProfileItem Front, ProfileItem Exit, ECoreType Core, E2eRouteHistory History)
{
    public IReadOnlyDictionary<int, E2eRouteHistory> Slots { get; init; } = new Dictionary<int, E2eRouteHistory>();
    public WebRouteSource Source { get; init; } = WebRouteSource.Unknown;
    public E2eRouteHistory? Overall { get; init; }
    // Connectivity failures carry across time slots. Congestion stays local to its slot.
    public long RetryAt => Math.Max(History.RetryAt, Math.Max(Overall?.RetryAt ?? 0, Overall?.BusinessRetryAt ?? 0));
    public E2eRouteHistory Statistics => History.Samples > 0 ? History : Overall ?? History;
    public double Estimate => Statistics.Cost();
    public double RankCost(WebRouteSettings settings) => !double.IsFinite(Estimate) ? double.PositiveInfinity
        : Statistics.TypicalMs / Math.Max(0.2, Statistics.Reliability) + settings.JitterFactor * Statistics.JitterMs
            + settings.SamplePenaltyMs / Math.Sqrt(Math.Max(1, Statistics.Samples))
            - (Source.Monthly ? settings.MonthlyBonusMs : 0);
    public long LastProbe => Math.Max(History.LastProbe, Overall?.LastProbe ?? 0);

    public static string Key(ProfileItem front, ProfileItem exit, ECoreType core, SpeedTestItem targets,
        E2eProfileMap? map = null)
    {
        // Never store endpoints, credentials or test URLs in the history table.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            front = map?.Identity(front) ?? front,
            exit = map?.Identity(exit) ?? exit,
            core,
            targets.SpeedPingTestUrl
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

public static class E2eSpeedtestService
{
    public const int ProbeLimit = 9;

    public static async Task<List<E2eResult>> MeasureAsync(List<E2eRoute> selected, long now,
        Func<E2eRoute, CancellationToken, Task<WebTiming>> probe, CancellationToken ct, E2eRoute? active = null, double jitterWeight = 1,
        IReadOnlySet<E2eRoute>? healthOnly = null)
    {
        var results = new E2eResult[selected.Count];
        var options = new ParallelOptions { MaxDegreeOfParallelism = active == null ? 1 : 2, CancellationToken = ct };
        await Parallel.ForEachAsync(Enumerable.Range(0, selected.Count), options, async (i, token) =>
        {
            var route = selected[i];
            var timing = await probe(route, token);
            if (route == active && !timing.Success && !timing.SoftFailure)
            {
                // Confirm a failure on a fresh connection before interrupting a healthy route.
                timing = (await probe(route, token)) with { Retried = true };
            }
            results[i] = new E2eResult(route, timing) { JitterWeight = jitterWeight };
        });

        ct.ThrowIfCancellationRequested();
        // Diagnostic probes of newly cooling fronts have no effect on the
        // reference, strikes, reliability, recovery or persisted history.
        var live = results.Where(r => healthOnly?.Contains(r.Route) != true).ToList();
        var valid = live.Where(r => r.Timing.Success).OrderBy(r => r.Timing.Cost).ToList();
        // A shared outage should not demote the whole pool. Still rotate untested routes.
        var reference = valid.Count == 0 ? 0 : valid[Math.Min(1, valid.Count - 1)].Timing.Cost;
        foreach (var result in live)
        {
            if (valid.Count == 0 || result.Timing.SoftFailure)
            {
                // Cover new profiles once without refreshing stale scores on failed probes.
                if (result.Route.History.Samples == 0)
                {
                    result.Route.History.LastProbe = now;
                }
                if (result.Route.Overall is { Samples: 0 } overall)
                {
                    overall.LastProbe = now;
                }
                continue;
            }
            if (result.Route.Overall is { BusinessRetryAt: > 0 } history && history.BusinessRetryAt <= now)
            {
                history.BusinessRetryAt = 0;
            }
            var cost = result.Timing.Cost;
            var slow = cost > Math.Max(reference * 1.65, reference + 60);
            result.Route.History.Record(now, cost, slow, result.Timing.TimedOut);
            result.Route.Overall?.Record(now, cost, false, result.Timing.TimedOut);
        }
        return results.OrderBy(r => r.Cost).ToList();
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

        var now = DateTimeOffset.Now;
        var routes = await LoadRoutesAsync(await app.GetProfileItemsOrderedByIndexIds(frontIds), exit,
            config.SpeedTestItem, null, now, ct);
        var seconds = now.ToUnixTimeSeconds();
        var selected = new WebRoutePolicy().Select(routes, seconds);
        var results = await MeasureAsync(selected, seconds, async (route, token) =>
        {
            progress($"{route.Front.Remarks} → {exit.Remarks}");
            return await ProbeAsync(route, config, token);
        }, ct);
        await SaveAsync(results);
        return results;
    }

    public static string PeriodKey(string key, DateTimeOffset local) => $"{key}:{local.Hour / 3}";

    public static async Task<List<E2eRoute>> LoadRoutesAsync(List<ProfileItem> fronts, ProfileItem exit,
        SpeedTestItem settings, ECoreType? forcedCore, DateTimeOffset local, CancellationToken ct,
        E2eProfileMap? map = null, IReadOnlyDictionary<string, WebRouteSource>? sources = null,
        WebShortlistSettings? shortlist = null, bool allPeriods = false)
    {
        var db = SQLiteHelper.Instance;
        var cutoff = local.AddDays(-30).ToUnixTimeSeconds();
        await db.ExecuteAsync($"delete from E2eWebHistory where LastProbe < {cutoff}");
        map ??= await E2eProfileMap.CreateAsync(fronts.Append(exit));
        var candidates = new Dictionary<string, (ProfileItem Front, ECoreType Core)>();
        foreach (var front in fronts)
        {
            var core = forcedCore ?? AppManager.Instance.GetCoreType(front, front.ConfigType);
            if (front.IndexId == exit.IndexId || core is not (ECoreType.Xray or ECoreType.sing_box)
                || !E2eRoute.CanUse(front, core) || !E2eRoute.CanUse(exit, core))
            {
                continue;
            }
            var key = E2eRoute.Key(front, exit, core, settings, map);
            candidates[key] = (front, core);
        }

        await map.MigrateHistoryAsync(candidates, exit, settings, ct);
        var routes = new List<E2eRoute>();
        var slots = Enumerable.Range(0, 8).Where(i => allPeriods || i == local.Hour / 3
            || (shortlist is { Enabled: true } && shortlist.IsPeak(i * 3) == shortlist.IsPeak(local.Hour))).ToList();
        foreach (var chunk in candidates.Keys.Chunk(Global.SqliteMaxBatchSize / (1 + slots.Count)))
        {
            ct.ThrowIfCancellationRequested();
            var keys = chunk.Concat(chunk.SelectMany(k => slots.Select(i => $"{k}:{i}"))).ToList();
            var history = (await db.TableAsync<E2eRouteHistory>().Where(h => keys.Contains(h.RouteKey))
                .ToListAsync()).ToDictionary(h => h.RouteKey);
            E2eRouteHistory Lookup(string key) => history.GetValueOrDefault(key) ?? new() { RouteKey = key };
            foreach (var key in chunk)
            {
                var (front, core) = candidates[key];
                var periods = slots.ToDictionary(i => i, i => Lookup($"{key}:{i}"));
                routes.Add(new E2eRoute(front, exit, core, periods[local.Hour / 3])
                {
                    Slots = periods,
                    Overall = Lookup(key),
                    Source = sources?.GetValueOrDefault(front.IndexId) ?? WebRouteSource.Unknown
                });
            }
        }
        return routes;
    }

    internal static async Task SaveAsync(List<E2eResult> results)
    {
        foreach (var result in results)
        {
            await SQLiteHelper.Instance.ReplaceAsync(result.Route.History);
            if (result.Route.Overall is { } overall && overall.LastProbe == result.Route.History.LastProbe)
            {
                await SQLiteHelper.Instance.ReplaceAsync(overall);
            }
        }
    }

    private static async Task<WebTiming> ProbeAsync(E2eRoute route, Config config, CancellationToken ct)
    {
        var context = route.CreateContext(config);
        if (context == null)
        {
            return default;
        }

        var fileName = string.Format(Global.CoreSpeedtestConfigFileName, Utils.GetGuid(false));
        var path = Utils.GetBinConfigPath(fileName);
        try
        {
            var item = new ServerTestItem();
            var generated = await CoreConfigHandler.GenerateClientSpeedtestConfig(config, context, item, path);
            if (generated.Success != true)
            {
                return default;
            }

            using var process = await CoreManager.Instance.RunSpeedtestCoreAsync(route.Core, fileName);
            if (process == null)
            {
                return default;
            }
            try
            {
                await Task.Delay(500, ct);
                if (process.HasExited)
                {
                    return default;
                }
                using var client = new HttpClient(new SocketsHttpHandler
                {
                    Proxy = new WebProxy($"socks5://{Global.Loopback}:{item.Port}"),
                    UseProxy = true,
                    MaxResponseDrainSize = 0,
                    AllowAutoRedirect = false
                });
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(Global.LocalFetch);
                var value = await MeasureHttpAsync(client, config.SpeedTestItem.SpeedPingTestUrl, timeout.Token);
                return process.HasExited ? default : value;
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
            return default;
        }
        finally
        {
            File.Delete(path);
        }
    }

    public static async Task<WebTiming> MeasureHttpAsync(HttpClient client, string url, CancellationToken ct, int requests = 2,
        Action<int, long>? observe = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || target.Scheme is not ("http" or "https"))
        {
            return default;
        }
        var empty = target.AbsolutePath.EndsWith("204", StringComparison.OrdinalIgnoreCase);
        var status = 0;
        async Task<int> TimeRequest()
        {
            using var request = new HttpRequestMessage(empty ? HttpMethod.Get : HttpMethod.Head, target);
            var timer = Stopwatch.StartNew();
            var code = 0;
            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                code = (int)response.StatusCode;
                if (!response.IsSuccessStatusCode || (empty && response.StatusCode != HttpStatusCode.NoContent))
                {
                    status = code;
                    return 0;
                }
                return (int)Math.Max(1, timer.ElapsedMilliseconds);
            }
            finally
            {
                observe?.Invoke(code, timer.ElapsedMilliseconds);
            }
        }

        var first = await TimeRequest();
        var repeat = first == 0 ? 0 : await TimeRequest();
        var third = repeat > 0 && requests >= 3 ? await TimeRequest() : 0;
        var fourth = third > 0 && requests >= 4 ? await TimeRequest() : 0;
        return new WebTiming(first, repeat, status) { ThirdMs = third, FourthMs = fourth };
    }
}
