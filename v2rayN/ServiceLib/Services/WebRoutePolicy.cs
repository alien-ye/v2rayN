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

public sealed class WebRoutePolicy
{
    private string? _challenger;
    private string? _incumbent;
    private long _pendingSince;
    private long _lastSwitch;

    public bool Holding(long now) => _lastSwitch > 0 && now - _lastSwitch < 900;

    public bool AwaitingConfirmation => _challenger != null;

    public List<E2eRoute> Select(IEnumerable<E2eRoute> candidates, long now, E2eRoute? active = null, bool rescue = false)
    {
        var routes = candidates.DistinctBy(r => r.History.RouteKey).ToList();
        var ready = routes.Where(r => r.RetryAt == 0 && r != active).ToList();
        var ranked = ready.Where(r => r.Estimate < double.PositiveInfinity && r.History.Strikes == 0)
            .OrderBy(r => r.Estimate).ToList();
        var leaders = ranked.Take(2).ToList();
        var reserve = ranked.Skip(2).Take(12).OrderBy(r => r.History.LastProbe);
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
        Add(leaders, 2);
        Add(reserve, 2);
        Add(due, 1);
        Add(ready.Where(r => r.History.Strikes == 1).OrderBy(r => r.History.LastProbe), 1);
        Add(ready.OrderBy(r => r.History.LastProbe).ThenBy(r => r.Overall?.LastProbe ?? 0),
            E2eSpeedtestService.ProbeLimit);
        return selected;
    }

    public E2eResult Choose(E2eResult current, List<E2eResult> results, long now)
    {
        var best = results.Where(r => r.Timing.Success).MinBy(r => r.Cost);
        var pending = _challenger;
        _challenger = null;
        if (best == null || best == current)
        {
            return current;
        }
        if (!current.Timing.Success)
        {
            return best;
        }

        var noise = current.Route.History.JitterMs + best.Route.History.JitterMs;
        var margin = Math.Max(12, Math.Max(0.15 * current.Cost, 1.5 * noise));
        if (Holding(now)
            || current.Cost - best.Cost < margin || current.Timing.Cost - best.Timing.Cost < margin)
        {
            return current;
        }

        if (pending == best.Route.History.RouteKey && _incumbent == current.Route.History.RouteKey
            && now - _pendingSince <= 600)
        {
            return best;
        }
        _incumbent = current.Route.History.RouteKey;
        _challenger = best.Route.History.RouteKey;
        _pendingSince = now;
        return current;
    }

    public void Switched(long now)
    {
        _lastSwitch = now;
        _challenger = null;
    }
}
