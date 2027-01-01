namespace ServiceLib.Services;

public sealed record WebProbeComparison(double Cost, double WarmMs, bool ColdSpike);

// Estimate a five-request burst. Use the mean of two warm observations
// or the median of three when the optional fourth request is enabled.
public readonly record struct WebTiming(int FirstMs, int RepeatMs, int HttpStatus = 0, bool TimedOut = false, int ProxyStatus = 0)
{
    public bool Retried { get; init; }
    public bool SoftFailure => ProxyStatus == 0 && HttpStatus is 429 or 503;
    public bool Success => FirstMs > 0 && RepeatMs > 0 && !TimedOut && HttpStatus == 0 && ProxyStatus == 0;
    public int ThirdMs { get; init; }
    public int FourthMs { get; init; }

    private static double Median3(int a, int b, int c) =>
        Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));

    public double WarmMs => FourthMs > 0 ? Median3(RepeatMs, ThirdMs, FourthMs)
        : ThirdMs > 0 ? (RepeatMs + (double)ThirdMs) / 2 : RepeatMs;
    public double Cost => Success ? (0.2 * FirstMs) + (0.8 * WarmMs) : 0;

    // Project an alternative only when writing the journal. Never replace
    // the timing used by live selection, route history or EMA.
    public WebProbeComparison? CompareScoring(WebScoringSettings scoring)
    {
        if (!Success || !scoring.Enabled)
        {
            return null;
        }
        var warm = WarmMs;
        if (scoring.RobustWarm && ThirdMs > 0 && FourthMs == 0)
        {
            var lo = Math.Min(RepeatMs, ThirdMs);
            var hi = Math.Max(RepeatMs, ThirdMs);
            if (hi > lo * 1.8 && hi - lo >= 100)
            {
                warm = lo;
            }
        }
        var cap = Math.Max(scoring.ColdCapFloorMs, warm * scoring.ColdCapMultiplier);
        var weight = scoring.FirstWeightPercent / 100.0;
        var cost = weight * Math.Min(FirstMs, cap) + (1 - weight) * warm;
        return new(Math.Round(cost, 1), warm, FirstMs > scoring.ColdSpikeMs);
    }
}

public record E2eResult(E2eRoute Route, WebTiming Timing)
{
    public double JitterWeight { get; init; } = 1;
    public double BaseMs => Timing.Success
        ? (Timing.Cost + Route.History.TypicalMs / Math.Max(0.2, Route.History.Reliability)) / 2
        : double.PositiveInfinity;
    public double Cost => BaseMs + JitterWeight * Route.History.JitterMs;
}

public enum WebRouteReason
{
    Building,
    AllFailed,
    TargetBusy,
    Degraded,
    OnlySuccess,
    Best,
    Hold,
    BelowMargin,
    Pending,
    Confirmed,
    Failover,
    BusinessFailover,
    BusinessUnverified,
    SharedFailure,
    CrossCheckFailover,
    StallCheck
}

public record WebSwitchMargin(int MinimumMs, int MaximumMs, double GainPercent, double RelativeMs)
{
    public static WebSwitchMargin For(WebRouteSettings settings, double currentMs, bool degraded = false)
    {
        var percent = settings.GainPercent * (degraded ? 0.5 : 1);
        return new(settings.MinimumMs, settings.MaximumMs, percent, currentMs * percent / 100);
    }

    public double RequiredMs => Math.Clamp(RelativeMs, MinimumMs, MaximumMs);
}

public record WebRouteComparison(double CurrentMs, double CurrentJitter, double OtherJitter, double BaseGain, double LiveGain)
{
    private bool MonthlyCandidate { get; init; }

    public static WebRouteComparison Between(E2eResult current, E2eResult other) =>
        new(current.BaseMs, current.Route.History.JitterMs, other.Route.History.JitterMs,
            current.BaseMs - other.BaseMs, current.Timing.Cost - other.Timing.Cost)
        {
            MonthlyCandidate = !current.Route.Source.Monthly && other.Route.Source.Monthly
                && other.Route.RetryAt == 0 && other.Route.History.Strikes == 0
        };

    public bool PrefersMonthly(WebRouteSettings settings) => MonthlyCandidate && settings.MonthlyBonusMs > 0
        && OtherJitter <= settings.ReserveJitterMs && LiveGain >= -settings.MonthlyBonusMs
        && AdjustedGain(settings.JitterFactor) >= -settings.MonthlyBonusMs;

    public double AdjustedGain(double weight) => BaseGain + weight * (CurrentJitter - OtherJitter);

    public bool Clears(WebSwitchMargin margin, double weight) =>
        AdjustedGain(weight) >= margin.RequiredMs && LiveGain >= margin.RequiredMs;
}

public record WebRouteDecision(E2eResult Current, E2eResult Selected, List<E2eResult> Ranked,
    WebRouteReason Reason, WebSwitchMargin? Margin = null, long HoldSeconds = 0,
    int Wins = 0, int RequiredWins = 0, bool Fast = false, int MonthlyBonusMs = 0);

public sealed partial class WebRoutePolicy
{
    private const int LeaderLimit = 2;
    private const int ReserveLimit = 12;
    private WebRouteSettings _settings = new();
    private int _wins;
    private bool _monthlySeries;
    private readonly Queue<double> _baseline = new();
    private string? _baselineRoute;
    private int _degradedRounds;
    private int HoldSeconds => _settings.HoldMinutes * 60;
    private string? _challenger;
    private string? _incumbent;
    private long _pendingSince;
    private long _lastSwitch;
    private readonly Dictionary<string, long> _attempts = new();
    private string? _trial;
    private int _trialRounds;

    private long LastAttempt(E2eRoute r) =>
        Math.Max(r.LastProbe, _attempts.GetValueOrDefault(r.Overall?.RouteKey ?? r.History.RouteKey));

    // Persist scheduling attempts in this worker only. A soft failure must
    // yield its place in the queue without making the actual score fresh.
    public void ObserveRotation(List<E2eResult> results, E2eRoute active, WebShortlist? list, long now)
    {
        if (list == null)
        {
            _trial = null;
            return;
        }
        foreach (var result in results)
        {
            _refresh.Remove(result.Route.Front.IndexId);
            _attempts[result.Route.Overall?.RouteKey ?? result.Route.History.RouteKey] = now;
        }
        var previous = results.FirstOrDefault(r => r.Route.History.RouteKey == _trial);
        if (previous != null)
        {
            if (previous.Timing.Success && previous.Route.History.Strikes == 0
                && !list.Members.Contains(previous.Route) && --_trialRounds > 0)
            {
                return;
            }
            _trial = null;
        }
        var reference = results.Where(r => r.Timing.Success && (r.Route == active || list.Members.Contains(r.Route)))
            .Select(r => r.Timing.Cost).DefaultIfEmpty(double.PositiveInfinity).Min();
        var candidate = results.Where(r => r != previous && r.Route != active && r.Timing.Success
            && r.Route.RetryAt == 0 && r.Route.History.Strikes == 0 && !list.Members.Contains(r.Route)
            && r.Timing.Cost <= reference * 1.15).MinBy(r => r.Timing.Cost);
        if (candidate != null)
        {
            _trial = candidate.Route.History.RouteKey;
            _trialRounds = _settings.Shortlist.MinSuccesses - 1;
        }
    }

    public void Configure(WebRouteSettings settings)
    {
        settings = settings.Live();
        if (_settings == settings)
        {
            return;
        }
        if (settings.Health != _settings.Health)
        {
            ResetHealth();
        }
        _settings = WebRouteSettings.Validated(settings);
        Adaptive.Configure(_settings);
        _trial = null;
        _degradedRounds = 0;
        // A pending win cannot count towards a newly configured threshold.
        _challenger = null;
        _wins = 0;
    }

    private bool TrackDegradation(E2eResult current)
    {
        ActiveBaselineMs = null;
        var key = current.Route.Overall?.RouteKey ?? current.Route.History.RouteKey;
        if (_baselineRoute != key)
        {
            _baselineRoute = key;
            _baseline.Clear();
            _degradedRounds = 0;
        }
        if (!current.Timing.Success)
        {
            _degradedRounds = 0;
            return false;
        }
        var cost = current.Timing.Cost;
        if (_baseline.Count >= 3)
        {
            var ordered = _baseline.Order().ToArray();
            var typical = ordered[ordered.Length / 2];
            ActiveBaselineMs = typical;
            if (cost > typical * (1 + _settings.DegradedPercent / 100d))
            {
                // Freeze the healthy reference during a short burst of congestion.
                _degradedRounds++;
                if (_degradedRounds <= 5)
                {
                    return _degradedRounds >= 2;
                }
                _baseline.Clear();
            }
        }
        _degradedRounds = 0;
        _baseline.Enqueue(cost);
        if (_baseline.Count > 5)
        {
            _baseline.Dequeue();
        }
        return false;
    }

    public bool Holding(long now) => _lastSwitch > 0 && now - _lastSwitch < HoldSeconds;

    public bool AwaitingConfirmation => _challenger != null;

    private static bool Eligible(E2eRoute route) => route.RetryAt == 0 && route.Statistics.Strikes == 0
        && double.IsFinite(route.Estimate);

    private static bool Fresh(E2eRoute route, long now, WebRouteSettings settings) =>
        now - route.Statistics.LastProbe <= settings.StaleMinutes * 60;

    private static IEnumerable<E2eRoute> RankedAlternatives(IEnumerable<E2eRoute> routes, E2eRoute? active,
        long now, WebRouteSettings settings) =>
        routes.Where(r => r != active && Eligible(r) && Fresh(r, now, settings)
            && r.Statistics.JitterMs <= settings.ReserveJitterMs).OrderBy(r => r.RankCost(settings));

    // Rebuild after every batch. The live route has a separate slot and never
    // consumes one of the two leader slots, even when it ranks first overall.
    public static WebRoutePools Pools(List<E2eRoute> routes, E2eRoute active, long now, WebRouteSettings? options = null,
        WebShortlist? shortlist = null)
    {
        var settings = options ?? new WebRouteSettings();
        var ranks = RankedAlternatives(routes, null, now, settings).Select((route, index) => (route, rank: index + 1))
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
            if (Eligible(route) && !Fresh(route, now, settings))
            {
                return WebPool.Stale;
            }
            if (Eligible(route) && route.Statistics.JitterMs > settings.ReserveJitterMs)
            {
                return WebPool.Unstable;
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
            return new WebPoolRow(route.Front.Remarks.Replace('\r', ' ').Replace('\n', ' '), Kind(route, rank), rank, route.RankCost(settings),
                route.Statistics.JitterMs, route.Statistics.Reliability, route.Statistics.Samples,
                route.LastProbe, route.RetryAt)
            {
                Featured = shortlist?.Members.Contains(route) == true,
                Source = route.Source
            };
        }).OrderBy(r => r.Rank == 0 ? int.MaxValue : r.Rank).ThenBy(r => r.Kind).ThenBy(r => r.RetryAt).ToList();
        return new WebRoutePools(rows, now)
        {
            ShortlistSummary = shortlist == null ? "" : string.Format(
                AutoE2ePlan.Text(shortlist.Peak ? "PeakList" : "NormalList"), shortlist.Members.Count, shortlist.Limit)
        };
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

    public List<E2eRoute> Select(IEnumerable<E2eRoute> candidates, long now, E2eRoute? active = null, bool rescue = false, string? followUp = null,
        WebShortlist? shortlist = null)
    {
        var routes = candidates.DistinctBy(r => r.History.RouteKey).ToList();
        var ready = routes.Where(r => r.RetryAt == 0 && r != active).ToList();
        var ranked = RankedAlternatives(routes, active, now, _settings).Take(LeaderLimit + ReserveLimit).ToList();
        var leaders = ranked.Take(LeaderLimit);
        var reserve = ranked.Skip(LeaderLimit).OrderBy(r => r.LastProbe);
        // Prioritize overdue routes, with a bounded head start for past winners.
        var due = routes.Where(r => r.RetryAt > 0 && r.RetryAt <= now && r != active)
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
            PrepareSchedule(routes, active, shortlist, now);
            CaptureHealthCandidates(routes);
            selected.Add(active);
            Add(ConfirmationBatch(routes, active, now), E2eSpeedtestService.ProbeLimit - 1);
            Verification = [];
            if (_verify && !AwaitingConfirmation)
            {
                _verify = false;
                // After a long disruption allow a stale backup to be measured
                // again. Its history alone can never authorize a switch.
                Verification = routes.Where(r => r != active && Eligible(r) && Provider(r).Length > 0
                        && r.Statistics.JitterMs <= _settings.ReserveJitterMs
                        && r.Statistics.Reliability >= _settings.Shortlist.ReliabilityPercent / 100d
                        && r.Statistics.Samples >= _settings.Shortlist.MinSuccesses)
                    .OrderByDescending(r => Fresh(r, now, _settings)).ThenBy(r => r.RankCost(_settings))
                    .DistinctBy(Provider).Take(2).ToList();
                _verificationOutstanding = true;
                Add(Verification, 2);
            }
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
            Add(routes.Where(r => r != active && r.RetryAt > now && (r.Overall?.BusinessRetryAt ?? 0) <= now)
                .OrderBy(r => r.History.LastProbe).ThenBy(r => r.Estimate), 1);
        }
        if (_refresh.Count > 0 && shortlist != null && active != null && !rescue)
        {
            // Refresh the new period's historical leaders first, then all
            // remaining fronts exactly once, even if their scores change.
            var pending = routes.Where(r => r != active && _refresh.ContainsKey(r.Front.IndexId))
                .OrderBy(r => _refresh[r.Front.IndexId]);
            Add(pending, E2eSpeedtestService.ProbeLimit);
            if (selected.Count > 1 + Verification.Count)
            {
                return selected;
            }
        }
        if (shortlist != null && active != null && !rescue
            && (routes.Count > E2eSpeedtestService.ProbeLimit || shortlist.Members.Count >= 3))
        {
            var options = _settings.Shortlist;
            var members = shortlist.Members.Where(ready.Contains).ToList();
            // Guarantee a background turn even if the shortlist is full.
            var background = ready.Where(r => !members.Contains(r) && now - LastAttempt(r) >= options.RotationMinutes * 60)
                .OrderBy(LastAttempt);
            Add(background, options.RotationSlots);
            Add(due.OrderBy(r => Math.Max(r.RetryAt, LastAttempt(r))), 1);
            Add(members, 1);
            Add(members.OrderBy(LastAttempt), 1);
            Add(ready.Where(r => r.History.RouteKey == _trial), 1);
            if (followUp != null)
            {
                Add(ready.Where(r => r.History.RouteKey == followUp && Eligible(r)), 1);
            }
            Add(members, 1);
            if (members.Count > 0)
            {
                var scale = members[0].Estimate;
                if (double.IsFinite(scale))
                {
                    Add(members.Where(r => double.IsFinite(r.Estimate))
                        .OrderByDescending(r => ProbePriority(r, now, scale, routes.Count)), 1);
                }
            }
            Add(members.OrderBy(LastAttempt), E2eSpeedtestService.ProbeLimit);
            // Bootstrap thin periods with promising provisional candidates.
            // Once the list is populated unused budget stays unused.
            if (shortlist.Members.Count < shortlist.Limit)
            {
                Add(ready.Where(r => r.Statistics.Strikes == 0 && double.IsFinite(r.Estimate)
                    && r.History.Samples < options.MinSuccesses)
                    .OrderBy(r => r.RankCost(_settings)), E2eSpeedtestService.ProbeLimit);
            }
            if (selected.Count < 3)
            {
                Add(ready.OrderBy(LastAttempt), 3 - selected.Count);
            }
            return selected;
        }
        Add(leaders, LeaderLimit);
        var stale = ready.Where(r => Eligible(r) && !Fresh(r, now, _settings))
            .OrderBy(r => r.RankCost(_settings)).Take(ReserveLimit).OrderBy(r => r.Statistics.LastProbe);
        Add(stale.Concat(reserve), 1);
        if (followUp != null)
        {
            Add(ready.Where(r => r.History.RouteKey == followUp && Eligible(r)), 1);
        }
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

    public WebRouteDecision Choose(E2eResult current, List<E2eResult> results, long now, bool building = false, bool verifyOnly = false)
    {
        var ranked = results.Where(r => r.Timing.Success).OrderBy(r => r.Cost).ToList();
        // Compare to the raw winner, never chain several small concessions.
        // The preference changes ordering only, leaving all measured costs intact.
        if (ranked.FirstOrDefault() is { } leader && !leader.Route.Source.Monthly && _settings.MonthlyBonusMs > 0)
        {
            var preferred = ranked.FindIndex(r => WebRouteComparison.Between(leader, r).PrefersMonthly(_settings));
            if (preferred > 0)
            {
                var monthly = ranked[preferred];
                ranked.RemoveAt(preferred);
                ranked.Insert(0, monthly);
            }
        }
        var best = ranked.FirstOrDefault();
        // An extra stall check cannot earn a latency win or consume one.
        if (verifyOnly && current.Timing.Success)
        {
            return new(current, current, ranked, WebRouteReason.StallCheck);
        }
        var degraded = TrackDegradation(current);
        var pending = _challenger;
        _challenger = null;
        if (current.Timing.SoftFailure)
        {
            return new(current, current, ranked, WebRouteReason.TargetBusy);
        }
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

        var comparison = WebRouteComparison.Between(current, best);
        var margin = WebSwitchMargin.For(_settings, comparison.CurrentMs, degraded);
        if (Holding(now) && !degraded)
        {
            return new(current, current, ranked, WebRouteReason.Hold, margin, HoldSeconds - (now - _lastSwitch));
        }
        var clears = comparison.Clears(margin, current.JitterWeight);
        var monthlyTie = !clears && !Holding(now) && comparison.PrefersMonthly(_settings);
        if (!clears && !monthlyTie)
        {
            return new(current, current, ranked, WebRouteReason.BelowMargin, margin, Fast: degraded);
        }

        var consecutive = pending == best.Route.History.RouteKey && _incumbent == current.Route.History.RouteKey
            && now - _pendingSince <= 600;
        _wins = consecutive ? _wins + 1 : 1;
        _monthlySeries = monthlyTie || (consecutive && _monthlySeries);
        var required = _monthlySeries ? Math.Max(3, _settings.RequiredWins) : degraded ? 2 : _settings.RequiredWins;
        var bonus = monthlyTie ? _settings.MonthlyBonusMs : 0;
        if (_wins >= required)
        {
            return new(current, best, ranked, degraded && !monthlyTie ? WebRouteReason.Degraded : WebRouteReason.Confirmed,
                margin, Wins: _wins, RequiredWins: required, Fast: degraded && !monthlyTie, MonthlyBonusMs: bonus);
        }
        _incumbent = current.Route.History.RouteKey;
        _challenger = best.Route.History.RouteKey;
        _pendingSince = now;
        return new(current, current, ranked, WebRouteReason.Pending,
            margin, Wins: _wins, RequiredWins: required, Fast: degraded && !monthlyTie, MonthlyBonusMs: bonus);
    }

    public void Switched(long now)
    {
        _lastSwitch = now;
        _challenger = null;
    }
}
