using System.Net.Http.Json;

namespace ServiceLib.Services;

public sealed class AutoE2eService(AutoE2ePlan plan, SpeedTestItem settings, int apiPort, Action<string> report,
    WebRouteSettings? initial = null)
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<int>> _probing = new();

    private readonly WebRouteFailureMonitor _failures = new();
    private readonly WebRouteUsage _usage = new(plan, Utils.GetConfigPath(WebRouteUsage.FileName), report);
    private readonly WebProbeJournal _journal = new(Utils.GetConfigPath("e2e-history"), report);
    private volatile string? _activeTag;
    private string? _burstTag;
    private WebStallEvidence? _stall;

    private void OnStall(WebStallEvidence signal)
    {
        lock (_changed)
        {
            if (signal.Tag == _activeTag && _requested.TrafficStall.Enabled)
            {
                _stall = signal;
                WakeWorker();
            }
        }
    }

    internal bool UsesAny(HashSet<string> ids) =>
        plan.GroupSubscriptions.Overlaps(ids) || ids.Contains(plan.Exit.Subid) || plan.Fronts.Any(p => ids.Contains(p.Subid));

    internal string? SelectedId
    {
        get
        {
            var tag = _activeTag;
            return plan.Fronts.FirstOrDefault(f => plan.Tag(f) == tag)?.IndexId;
        }
    }

    internal void ObserveCoreLine(string line)
    {
        if (!WebRouteFailureMonitor.TryParse(line, out var tag, out var status))
        {
            return;
        }
        if (status != 0 && _probing.TryGetValue(tag, out var signal)
            && Uri.TryCreate(settings.SpeedPingTestUrl, UriKind.Absolute, out var uri)
            && line.Contains($"open connection to {uri.IdnHost}:{uri.Port} using outbound/shadowsocks[{tag}]",
                StringComparison.OrdinalIgnoreCase))
        {
            signal.TrySetResult(status);
            return;
        }
        if (tag != _activeTag)
        {
            return;
        }
        var primary = Uri.TryCreate(settings.SpeedPingTestUrl, UriKind.Absolute, out var target) ? target.IdnHost : null;
        var destination = WebRouteFailureMonitor.Destination(line, primary);
        if (destination == null && line.Contains("open connection to ", StringComparison.Ordinal))
        {
            return;
        }
        if (_failures.ShouldRecheck(tag, _activeTag, Environment.TickCount64, destination))
        {
            Interlocked.Exchange(ref _burstTag, tag);
            lock (_changed)
            {
                WakeWorker();
            }
        }
    }

    private void WakeWorker()
    {
        if (_changed.CurrentCount == 0)
        {
            _changed.Release();
        }
    }

    private volatile WebRouteSettings _requested = WebRouteSettings.Validated(initial);
    private readonly SemaphoreSlim _changed = new(0, 1);
    private WebRouteSettings _round = new();

    public void Apply(WebRouteSettings options)
    {
        lock (_changed)
        {
            ApplyLocked(options);
        }
    }

    private void ApplyLocked(WebRouteSettings options)
    {
        if (options.IsValid && options != _requested)
        {
            var liveChanged = options.Live() != _requested.Live();
            if (options.TrafficStall != _requested.TrafficStall)
            {
                _stall = null;
            }
            _requested = options;
            if (!liveChanged)
            {
                return;
            }
            _failures.Configure(options.CircuitBreaker);
            WakeWorker();
        }
    }

    private readonly string _selectorUrl = $"http://{Global.Loopback}:{apiPort}/proxies/{Global.ProxyTag}";
    private readonly WebShadowComparison _shadow = new(Utils.GetConfigPath("e2e-history"), plan.Exit.Remarks);
    private readonly WebRoutePolicy _policy = new();
    private WebPageComparison _page = new();
    private readonly WebNetworkChange _network = new();

    private bool NeedsRefresh()
    {
        var changed = _policy.Adaptive.Enabled && _round.AdaptivePeak.RefreshOnNetworkChange && _network.Poll();
        return _policy.Adaptive.Heartbeat(DateTimeOffset.Now, changed);
    }
    private bool _unreachable;
    private bool _building;
    private volatile WebRoutePools? _pools;
    public WebRoutePools? Pools => _pools;
    private E2eProfileMap? _profiles;

    public async Task RunAsync(CancellationToken ct)
    {
        _failures.Configure(_requested.CircuitBreaker);
        using var background = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sampling = new WebTrafficSampler(plan).RunAsync(apiPort, _usage, _journal, () => _requested,
            () => _activeTag, OnStall, background.Token);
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
            var outageRetry = false;
            while (!ct.IsCancellationRequested)
            {
                var started = Environment.TickCount64;
                try
                {
                    await RunRoundAsync(api, ct);
                    if (_building)
                    {
                        outageRetry = false;
                        await Task.Delay(TimeSpan.FromSeconds(2), ct);
                        continue;
                    }
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    report(AutoE2ePlan.Text("AutoFailed"));
                    await _changed.WaitAsync(TimeSpan.FromMinutes(_round.IntervalMinutes), ct);
                    continue;
                }
                outageRetry = !outageRetry && _unreachable;
                var wait = _policy.WaitSeconds(Environment.TickCount64 - started);
                var seconds = _policy.AwaitingConfirmation ? _round.ConfirmSeconds
                    : outageRetry && !_policy.HealthCheckDue ? 30 : wait;
                // Observe manual selector changes independently of the probe interval.
                var until = Environment.TickCount64 + seconds * 1000L;
                while (true)
                {
                    var remaining = until - Environment.TickCount64;
                    if (NeedsRefresh() || remaining <= 0 || _policy.PeriodChanged(DateTimeOffset.Now.Hour))
                    {
                        break;
                    }
                    if (await _changed.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(5000L, remaining)), ct)
                        || remaining <= 5000)
                    {
                        break;
                    }
                    try
                    {
                        var before = _activeTag;
                        if (await ReadActiveAsync(api, ct) != before)
                        {
                            break;
                        }
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        _usage.Observe(null, "ControllerUnavailable");
                        break;
                    }
                }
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
        finally
        {
            _usage.Observe(null, ct.IsCancellationRequested ? "MonitorStopped" : "MonitorError");
            background.Cancel();
            try
            {
                await sampling;
            }
            catch (OperationCanceledException) when (background.IsCancellationRequested)
            {
            }
        }
    }

    private async Task<string> ReadActiveAsync(HttpClient api, CancellationToken ct, string? expected = null,
        WebRouteDecision? decision = null, WebFailureEvidence evidence = default, int minutes = 0, bool pageSwitch = false)
    {
        var selector = await api.GetFromJsonAsync<JsonObject>(_selectorUrl, ct);
        var tag = selector?["now"]?.GetValue<string>() ?? throw new InvalidDataException();
        if (tag == expected && decision != null)
        {
            var reason = pageSwitch ? "PageComparison"
                : decision.MonthlyBonusMs > 0 ? "MonthlyPreference" : decision.Reason.ToString();
            _usage.Observe(tag, reason, evidence, minutes, decision);
        }
        else
        {
            _usage.Observe(tag);
        }
        if (_activeTag != tag)
        {
            _failures.Select(tag, tag == expected && minutes > 0 ? Environment.TickCount64 : null);
            lock (_changed)
            {
                _stall = null;
                _activeTag = tag;
            }
        }
        return tag;
    }

    public async Task RunRoundAsync(HttpClient api, CancellationToken ct)
    {
        try
        {
            await RunRoundCoreAsync(api, ct);
        }
        finally
        {
            // Early returns and exceptions skip ObserveHealth.
            _policy.EndRound();
        }
    }

    private async Task RunRoundCoreAsync(HttpClient api, CancellationToken ct)
    {
        // A single immutable snapshot governs the whole round. Apply on this
        // worker only so the UI cannot mutate pending wins or page samples.
        var snapshot = _requested;
        _round = snapshot.Live();
        _policy.Configure(_round);
        NeedsRefresh();
        var local = DateTimeOffset.Now;
        var now = local.ToUnixTimeSeconds();
        _ = _shadow.Prepare(local, snapshot, ct);
        var current = await ReadActiveAsync(api, ct);
        _profiles ??= await E2eProfileMap.CreateAsync(plan.Fronts.Append(plan.Exit));
        var routes = await E2eSpeedtestService.LoadRoutesAsync(plan.Fronts, plan.Exit, settings,
            ECoreType.sing_box, local, ct, _profiles, plan.Sources, _round.Shortlist, _policy.Adaptive.Enabled);
        _policy.BeginRound(routes, local);
        if (_policy.Adaptive.LastRefresh != WebRefreshReason.None)
        {
            _page = new();
        }
        _page.Configure(_round);
        WebStallEvidence? stall;
        lock (_changed)
        {
            stall = _stall;
            _stall = null;
        }
        if (stall != null && (stall.Tag != current || snapshot.TrafficStall != _requested.TrafficStall
            || (local - stall.At).TotalSeconds > stall.WindowSeconds))
        {
            stall = null;
        }
        var burst = Interlocked.Exchange(ref _burstTag, null) == current;
        var active = routes.Single(r => plan.Tag(r.Front) == current);
        _building = routes.Count > E2eSpeedtestService.ProbeLimit && !_policy.AwaitingConfirmation
            && routes.Any(r => r.LastProbe == 0);
        var initialEvidence = _failures.Snapshot(Environment.TickCount64);
        var followUp = _policy.Holding(now) ? null : _page.FollowUp(active, now);
        var shortlist = WebShortlist.Build(routes, local, _round, _policy.Adaptive.MeasuredPeak);
        var selected = _policy.Select(routes, now, active, _unreachable, followUp, shortlist);
        using var trace = new WebRoundTrace(plan, _usage, _journal, snapshot, local, current, _policy.Adaptive, selected, shortlist);
        trace.TrafficStall = stall;
        if (stall != null)
        {
            report(string.Format(AutoE2ePlan.Text("TrafficStall"), stall.WindowSeconds, stall.Connections, stall.Domains));
        }
        trace.HealthOnly = _policy.HealthOnly;
        trace.KnownBeforeProbe = selected.Where(_policy.KnownBeforeProbe).ToHashSet();
        trace.CanVote = selected.Where(_policy.CanVote).ToHashSet();
        trace.Verification = _policy.Verification.Select(r => plan.Tag(r.Front)).ToList();
        var measured = await E2eSpeedtestService.MeasureAsync(selected, now,
            (route, token) => ProbeAsync(route, token, trace), ct, active, _round.JitterFactor, _policy.HealthOnly);
        trace.Results = measured;
        var results = measured.Where(r => !_policy.HealthOnly.Contains(r.Route)).ToList();
        if (NeedsRefresh())
        {
            trace.Outcome = "NetworkOrResume";
            // Do not save timeouts that span sleep or a network handover.
            _building = true;
            return;
        }
        _unreachable = results.All(r => !r.Timing.Success && !r.Timing.SoftFailure);
        await E2eSpeedtestService.SaveAsync(results);
        if (_round != _requested.Live())
        {
            trace.Outcome = "SettingsChanged";
            return;
        }
        var previous = results.Single(r => r.Route == active);
        var decision = _policy.Choose(previous, results, now, _building, verifyOnly: stall != null);
        var evidence = _failures.Snapshot(Environment.TickCount64);
        if (initialEvidence.Tripped && !evidence.Tripped)
        {
            evidence = initialEvidence;
        }
        trace.Business = evidence;
        async Task<CrossCheckProbe> Check(E2eRoute route, CancellationToken token)
        {
            var check = await ViaRouteAsync(route, WebRouteCrossCheck.ProbeAsync, token);
            trace.Check(route, check);
            return check;
        }
        decision = await WebRouteFailureMonitor.VerifyAsync(decision, evidence, settings.SpeedPingTestUrl, Check, ct);
        var crossCheck = evidence.Tripped ? CrossCheckResult.Skipped
            : await WebRouteCrossCheck.CheckAsync(decision, burst || stall != null, settings.SpeedPingTestUrl, Check, ct);
        if (crossCheck == CrossCheckResult.Failover)
        {
            var backup = decision.Ranked.First(r => r.Route != active && r.Timing.Success);
            decision = new(previous, backup, decision.Ranked, WebRouteReason.CrossCheckFailover);
        }
        if (stall != null && snapshot.TrafficStall != _requested.TrafficStall)
        {
            trace.Outcome = "SettingsChanged";
            return;
        }
        var next = decision.Selected;
        WebPageResult? page = null;
        if (stall == null && !evidence.Tripped && crossCheck == CrossCheckResult.Skipped && !_building && next == previous && !_policy.AwaitingConfirmation && !_policy.Holding(now)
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
        trace.CrossCheck = crossCheck;
        trace.Decision = decision;
        trace.Page = page;
        var cooldownMinutes = 0;
        var changed = next != previous;
        if (changed)
        {
            // Discard a stale latency win across a period boundary, but let
            // verified failure recovery proceed even during the transition.
            if (_policy.PeriodChanged(DateTimeOffset.Now.Hour) && previous.Timing.Success
                && !evidence.Tripped && crossCheck != CrossCheckResult.Failover)
            {
                trace.Outcome = "PeriodChanged";
                return;
            }
            // A manual change while measuring takes precedence.
            if (await ReadActiveAsync(api, ct) != current)
            {
                trace.Outcome = "ManualChange";
                trace.After = _activeTag;
                report(AutoE2ePlan.Text("ManualChange"));
                return;
            }
            if (_round != _requested.Live())
            {
                trace.Outcome = "SettingsChanged";
                return;
            }
            var name = plan.Tag(next.Route.Front);
            using var response = await api.PutAsJsonAsync(_selectorUrl, new { name }, ct);
            response.EnsureSuccessStatusCode();
            if (evidence.Tripped && active.Overall != null)
            {
                cooldownMinutes = active.Overall.Trip(DateTimeOffset.Now.ToUnixTimeSeconds(), _round.CircuitBreaker);
            }
            if (await ReadActiveAsync(api, ct, name, decision, evidence, cooldownMinutes, page?.Switch == true) != name)
            {
                throw new InvalidDataException();
            }
            _policy.Switched(DateTimeOffset.Now.ToUnixTimeSeconds());
            if (cooldownMinutes > 0)
            {
                await SQLiteHelper.Instance.ReplaceAsync(active.Overall!);
            }
        }

        _policy.Adaptive.Observe(results, now, cooldownMinutes > 0 ? active : null);
        trace.Health = _policy.ObserveHealth(measured, previous, now);
        try
        {
            trace.Shadow = _shadow.Observe(local, snapshot, _policy.Adaptive, results, decision,
                r => plan.Tag(r.Front), cooldownMinutes > 0 ? active : null);
        }
        catch (Exception)
        {
            // Never abort live scheduling or log potentially sensitive input.
            trace.Shadow = new { HistoryStatus = "Failed" };
        }
        var updated = WebShortlist.Build(routes, local, _round, _policy.Adaptive.MeasuredPeak);
        trace.Updated = updated;
        trace.After = _activeTag;
        trace.CooldownMinutes = cooldownMinutes;
        trace.Outcome = "Complete";
        _policy.ObserveRotation(results, next.Route, updated, now);
        var pools = WebRoutePolicy.Pools(routes, next.Route, now, _round, updated);
        pools = pools with { ShortlistSummary = pools.ShortlistSummary + _policy.ScheduleSummary(routes, now) };
        if (next.Timing.Success && decision.Ranked.FirstOrDefault(r => r != next) is { } alternative)
        {
            pools = pools with { Comparison = WebRouteComparison.Between(next, alternative) };
        }
        _pools = pools;
        var failures = results.Where(r => !r.Timing.Success).Select(r =>
        {
            var cause = r.Timing.TimedOut ? AutoE2ePlan.Text("Deadline")
                : r.Timing.ProxyStatus > 0 ? $"{AutoE2ePlan.Text("ProxyHandshake")} HTTP {r.Timing.ProxyStatus}"
                : r.Timing.HttpStatus > 0 ? $"{AutoE2ePlan.Text("ProbeTarget")} HTTP {r.Timing.HttpStatus}" : ResUI.OperationFailed;
            var name = r.Route.Front.Remarks.Replace('\r', ' ').Replace('\n', ' ');
            return $"{plan.Tag(r.Route.Front)} · {name} → {plan.Exit.Remarks} · {cause}";
        });
        var details = string.Join(Environment.NewLine + "    ", failures);
        report(WebRouteLog.Format(decision, results.Count, pools, page) + Environment.NewLine + "    "
            + string.Format(AutoE2ePlan.Text("ProbeErrors"), _round.TimeoutSeconds, results.Count(r => r.Timing.TimedOut),
                results.Count(r => r.Timing.HttpStatus == 503), results.Count(r => r.Timing.HttpStatus == 429))
            + (results.Any(r => r.Timing.ProxyStatus > 0)
                ? $" · {AutoE2ePlan.Text("ProxyHandshake")} × {results.Count(r => r.Timing.ProxyStatus > 0)}" : "")
            + (crossCheck is CrossCheckResult.Skipped or CrossCheckResult.Failover ? "" : Environment.NewLine + "    Cloudflare · "
                + AutoE2ePlan.Text("CrossCheck" + crossCheck))
            + (evidence.Tripped ? Environment.NewLine + "    " + string.Format(AutoE2ePlan.Text("BusinessEvidence"),
                evidence.Errors, evidence.Targets, cooldownMinutes) : "")
            + (details.Length == 0 ? "" : Environment.NewLine + "    " + AutoE2ePlan.Text("FailedRoutes") + " · " + details));
    }

    private async Task<WebTiming> ProbeAsync(E2eRoute route, CancellationToken ct, WebRoundTrace trace)
    {
        var requests = new List<object>();
        WebTiming timing = default;
        try
        {
            timing = await ProbeCoreAsync(route, ct, (status, ms) => requests.Add(new { Status = status, Ms = ms }));
            return timing;
        }
        finally
        {
            trace.Attempt(route, timing, requests);
        }
    }

    private async Task<WebTiming> ProbeCoreAsync(E2eRoute route, CancellationToken ct, Action<int, long> observe)
    {
        var tag = plan.Tag(route.Front);
        var signal = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _probing[tag] = signal;
        try
        {
            var result = await ViaRouteAsync(route, (client, token) =>
                E2eSpeedtestService.MeasureHttpAsync(client, settings.SpeedPingTestUrl, token,
                    _round.Shortlist.Enabled ? _round.Shortlist.RequestsPerProbe : 2, observe), ct, new WebTiming(0, 0, TimedOut: true));
            if (result == default)
            {
                // Process output may arrive just after the socket closes.
                await Task.WhenAny(signal.Task, Task.Delay(100, ct));
                if (signal.Task.IsCompletedSuccessfully)
                {
                    return new(0, 0, ProxyStatus: await signal.Task);
                }
            }
            return result;
        }
        finally
        {
            _probing.TryRemove(tag, out _);
        }
    }

    private async Task<T> ViaRouteAsync<T>(E2eRoute route, Func<HttpClient, CancellationToken, Task<T>> probe, CancellationToken ct, T timeoutResult = default)
        where T : struct
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_round.TimeoutSeconds));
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
            return timeout.IsCancellationRequested ? timeoutResult : default;
        }
    }
}
