namespace ServiceLib.Services;

// Time per request for a short page burst: a new connection followed by four
// lightweight requests. Only the first and one follow-up are actually sent.
public readonly record struct WebTiming(int FirstMs, int RepeatMs)
{
    public bool Success => FirstMs > 0 && RepeatMs > 0;
    public double Cost => Success ? (0.2 * FirstMs) + (0.8 * RepeatMs) : 0;
}

public record E2eResult(E2eRoute Route, WebTiming Timing)
{
    public double Cost => Timing.Success
        ? (0.5 * Timing.Cost) + (0.5 * Route.History.Cost())
        : double.PositiveInfinity;
}

public enum WebRouteReason
{
    Building,
    AllFailed,
    OnlySuccess,
    Best,
    Hold,
    BelowMargin,
    Pending,
    Confirmed,
    Failover
}

public record WebSwitchMargin(double RelativeMs, double JitterMs)
{
    public const int MinimumMs = 12;
    public double RequiredMs => Math.Max(MinimumMs, Math.Max(RelativeMs, JitterMs));
}

public record WebRouteDecision(E2eResult Current, E2eResult Selected, List<E2eResult> Ranked,
    WebRouteReason Reason, WebSwitchMargin? Margin = null, long HoldSeconds = 0);

public sealed class WebRoutePolicy
{
    private const int LeaderLimit = 2;
    private const int ReserveLimit = 12;
    private const int HoldSeconds = 900;
    private string? _challenger;
    private string? _incumbent;
    private long _pendingSince;
    private long _lastSwitch;

    public bool Holding(long now) => _lastSwitch > 0 && now - _lastSwitch < HoldSeconds;

    public bool AwaitingConfirmation => _challenger != null;

    private static IEnumerable<E2eRoute> RankedAlternatives(IEnumerable<E2eRoute> routes, E2eRoute? active) =>
        routes.Where(r => r != active && r.RetryAt == 0 && r.Statistics.Strikes == 0 && double.IsFinite(r.Estimate))
            .OrderBy(r => r.Estimate);

    // Rebuild after every batch. The live route has a separate slot and never
    // consumes one of the two leader slots, even when it ranks first overall.
    public static WebRoutePools Pools(List<E2eRoute> routes, E2eRoute active, long now)
    {
        var ranks = RankedAlternatives(routes, null).Select((route, index) => (route, rank: index + 1))
            .ToDictionary(item => item.route, item => item.rank);
        var activeRank = ranks.GetValueOrDefault(active);
        WebPool Kind(E2eRoute route, int rank)
        {
            if (route == active)
            {
                return WebPool.Active;
            }
            if (route.RetryAt > now)
            {
                return WebPool.Cooling;
            }
            if (route.LastProbe == 0)
            {
                return WebPool.Unseen;
            }
            if (rank == 0)
            {
                return WebPool.Recheck;
            }
            var position = rank - (activeRank > 0 && activeRank < rank ? 1 : 0);
            return position <= LeaderLimit ? WebPool.Leader
                : position <= LeaderLimit + ReserveLimit ? WebPool.Reserve : WebPool.Rotation;
        }
        var rows = routes.Select(route =>
        {
            var rank = ranks.GetValueOrDefault(route);
            return new WebPoolRow(route.Front.Remarks.Replace('\r', ' ').Replace('\n', ' '), Kind(route, rank), rank, route.Estimate,
                route.Statistics.JitterMs, route.Statistics.Reliability, route.Statistics.Samples,
                route.LastProbe, route.RetryAt);
        }).OrderBy(r => r.Rank == 0 ? int.MaxValue : r.Rank).ThenBy(r => r.Kind).ThenBy(r => r.RetryAt).ToList();
        return new WebRoutePools(rows, now);
    }

    // UCB-inspired priority for ONE probe slot only. The five-observation history
    // is a bounded proxy for sample size, discounted by age (30-minute half-life).
    // This exploration bonus never enters ranking or live switching decisions.
    private static double ProbePriority(E2eRoute route, long now, double scale, int count)
    {
        var age = Math.Max(0, now - route.LastProbe);
        var weight = Math.Min(5, route.Statistics.Samples) * Math.Pow(0.5, age / 1800d);
        var bonus = 0.25 * Math.Sqrt(2 * Math.Log(1 + count) / Math.Max(0.25, weight));
        return (scale / (scale + route.Estimate)) + bonus;
    }

    public List<E2eRoute> Select(IEnumerable<E2eRoute> candidates, long now, E2eRoute? active = null, bool rescue = false)
    {
        var routes = candidates.DistinctBy(r => r.History.RouteKey).ToList();
        var ready = routes.Where(r => r.RetryAt == 0 && r != active).ToList();
        var ranked = RankedAlternatives(routes, active).Take(LeaderLimit + ReserveLimit).ToList();
        var leaders = ranked.Take(LeaderLimit);
        var reserve = ranked.Skip(LeaderLimit).OrderBy(r => r.LastProbe);
        var due = routes.Where(r => r.RetryAt > 0 && r.RetryAt <= now && r != active)
            // Prioritize overdue routes, with a bounded head start for past winners.
            .OrderBy(r => r.RetryAt + Math.Min(1800, r.Estimate));
        var selected = new List<E2eRoute>();

        void Add(IEnumerable<E2eRoute> pool, int slots)
        {
            foreach (var route in pool)
            {
                if (slots <= 0 || selected.Count >= E2eSpeedtestService.ProbeLimit)
                {
                    return;
                }
                if (!selected.Contains(route))
                {
                    selected.Add(route);
                    slots--;
                }
            }
        }

        if (active != null)
        {
            selected.Add(active);
            // Cover missing profiles once, including additions after a subscription refresh.
            // Never displace a pending confirmation or repeat the sweep on time-slot changes.
            if (!AwaitingConfirmation && routes.Count > E2eSpeedtestService.ProbeLimit)
            {
                Add(ready.Where(r => r.LastProbe == 0), E2eSpeedtestService.ProbeLimit - 1);
                if (selected.Count == E2eSpeedtestService.ProbeLimit)
                {
                    return selected;
                }
            }
        }
        if (_challenger != null && active?.History.RouteKey == _incumbent
            && now - _pendingSince <= 600)
        {
            Add(ready.Where(r => r.History.RouteKey == _challenger), 1);
            if (selected.Count == 2)
            {
                return selected;
            }
        }
        if (rescue)
        {
            // During an outage, try a previously working backup even if it is still cooling.
            Add(routes.Where(r => r != active && r.RetryAt > now)
                .OrderBy(r => r.History.LastProbe).ThenBy(r => r.Estimate), 1);
        }
        Add(leaders, LeaderLimit);
        Add(reserve, 1);
        if (active != null && ranked.Count > 0)
        {
            var scale = ranked[0].Estimate;
            Add(ready.Where(r => r.Statistics.Strikes == 0 && double.IsFinite(r.Estimate))
                .OrderByDescending(r => ProbePriority(r, now, scale, routes.Count)), 1);
        }
        else
        {
            Add(reserve, 1);
        }
        Add(due, 1);
        Add(ready.Where(r => r.Statistics.Strikes == 1).OrderBy(r => r.LastProbe), 1);
        // At least two slots in a regular round go to the oldest remaining
        // candidates. Use cross-period timestamps so a new time slot cannot starve them.
        Add(ready.OrderBy(r => r.LastProbe), E2eSpeedtestService.ProbeLimit);
        Add(due, E2eSpeedtestService.ProbeLimit);
        return selected;
    }

    public WebRouteDecision Choose(E2eResult current, List<E2eResult> results, long now, bool building = false)
    {
        var ranked = results.Where(r => r.Timing.Success).OrderBy(r => r.Cost).ToList();
        var best = ranked.FirstOrDefault();
        var pending = _challenger;
        _challenger = null;
        if (best == null)
        {
            return new(current, current, ranked, WebRouteReason.AllFailed);
        }
        if (building && current.Timing.Success)
        {
            return new(current, current, ranked, WebRouteReason.Building);
        }
        if (best == current)
        {
            var reason = ranked.Count == 1 ? WebRouteReason.OnlySuccess : WebRouteReason.Best;
            return new(current, current, ranked, reason);
        }
        if (!current.Timing.Success)
        {
            return new(current, best, ranked, WebRouteReason.Failover);
        }

        var noise = current.Route.History.JitterMs + best.Route.History.JitterMs;
        var margin = new WebSwitchMargin(0.15 * current.Cost, 1.5 * noise);
        if (Holding(now))
        {
            return new(current, current, ranked, WebRouteReason.Hold, margin, HoldSeconds - (now - _lastSwitch));
        }
        if (current.Cost - best.Cost < margin.RequiredMs || current.Timing.Cost - best.Timing.Cost < margin.RequiredMs)
        {
            return new(current, current, ranked, WebRouteReason.BelowMargin, margin);
        }

        if (pending == best.Route.History.RouteKey && _incumbent == current.Route.History.RouteKey
            && now - _pendingSince <= 600)
        {
            return new(current, best, ranked, WebRouteReason.Confirmed, margin);
        }
        _incumbent = current.Route.History.RouteKey;
        _challenger = best.Route.History.RouteKey;
        _pendingSince = now;
        return new(current, current, ranked, WebRouteReason.Pending, margin);
    }

    public void Switched(long now)
    {
        _lastSwitch = now;
        _challenger = null;
    }
}
