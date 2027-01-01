namespace ServiceLib.Services;

public record WebReference(double Cost, double Jitter);

public enum WebLoadState { Normal, Rising, Peak, Recovering }
public enum WebRefreshReason { None, Startup, Resume, Network, Boundary, Congestion, Recovery }

// Owned by the probe worker. Capture each route's reference before MeasureAsync
// mutates its history. Freezing it prevents a sustained slowdown normalizing itself.
public sealed class WebAdaptivePeak
{
    private readonly Dictionary<string, (double Cost, double Jitter)> _references = new();
    private readonly Dictionary<string, long> _trips = new();
    private WebAdaptiveSettings _options = new();
    private WebShortlistSettings _schedule = new();
    private DateTimeOffset? _heartbeat;
    private DateTimeOffset? _lastRound;
    private bool? _clock;
    private bool? _measured;
    private int _bad;
    private int _good;
    private bool _resume;
    private bool _network;
    private long _lastEvidence;

    public bool Enabled => _options.Enabled && _schedule.Enabled;
    public bool? MeasuredPeak => Enabled ? _measured : null;
    public bool Peak => MeasuredPeak ?? _clock == true;
    public WebLoadState State => Peak
        ? _good > 0 ? WebLoadState.Recovering : WebLoadState.Peak
        : _bad > 0 ? WebLoadState.Rising : WebLoadState.Normal;
    public bool Transitioning => State is WebLoadState.Rising or WebLoadState.Recovering;
    public int Comparable { get; private set; }
    public double? LatencyRatio { get; private set; }
    public int Failed { get; private set; }
    public double? JitterRatio { get; private set; }
    public bool Inconclusive { get; private set; }
    public WebRefreshReason LastRefresh { get; private set; }
    public WebRefreshReason Pending { get; private set; }

    public void Configure(WebRouteSettings settings)
    {
        if (_options == settings.AdaptivePeak && _schedule == settings.Shortlist)
        {
            return;
        }
        _options = settings.AdaptivePeak;
        _schedule = settings.Shortlist;
        Reset();
        Pending = WebRefreshReason.None;
        _resume = _network = false;
    }

    private void Reset()
    {
        _measured = null;
        _good = _bad = 0;
        _references.Clear();
        _trips.Clear();
        _lastEvidence = 0;
    }

    // Compare wall time between worker heartbeats, not accumulated probe
    // intervals. Sleep may suspend a monotonic timer on some platforms.
    public bool Heartbeat(DateTimeOffset local, bool networkChanged = false)
    {
        if (Enabled)
        {
            _resume |= _heartbeat is { } last && (local - last).TotalMinutes >= _options.ResumeRefreshMinutes;
            _network |= networkChanged && _options.RefreshOnNetworkChange;
        }
        _heartbeat = local;
        return _resume || _network;
    }

    private bool Crossed(DateTimeOffset from, DateTimeOffset to)
    {
        if (from >= to || (_schedule.PeakStartHour == 0 && _schedule.PeakEndHour == 24))
        {
            return false;
        }
        var start = from.Date.AddHours(_schedule.PeakStartHour);
        var end = from.Date.AddHours(_schedule.PeakEndHour);
        if (start <= from.DateTime)
        {
            start = start.AddDays(1);
        }
        if (end <= from.DateTime)
        {
            end = end.AddDays(1);
        }
        return start <= to.DateTime || end <= to.DateTime;
    }

    public WebRefreshReason Begin(List<E2eRoute> routes, DateTimeOffset local)
    {
        Heartbeat(local);
        var reason = Pending;
        Pending = WebRefreshReason.None;
        var clock = _schedule.IsPeak(local.Hour);
        if (Enabled)
        {
            if (_lastRound == null)
            {
                var last = routes.Select(r => r.LastProbe).DefaultIfEmpty().Max();
                if (last > 0)
                {
                    var prior = DateTimeOffset.FromUnixTimeSeconds(last).ToOffset(local.Offset);
                    if (Crossed(prior, local) || (local - prior).TotalMinutes >= _options.StartupRefreshMinutes)
                    {
                        reason = WebRefreshReason.Startup;
                    }
                }
            }
            else if (_resume || _network)
            {
                reason = _resume ? WebRefreshReason.Resume : WebRefreshReason.Network;
                Reset();
            }
            else if (clock != _clock || Crossed(_lastRound.Value, local))
            {
                reason = WebRefreshReason.Boundary;
                // Continue a measured peak past midnight until recovery.
                if (_measured != true)
                {
                    _measured = null;
                }
                _bad = _good = 0;
            }
            foreach (var route in routes)
            {
                Capture(route, local.ToUnixTimeSeconds());
            }
        }
        _lastRound = local;
        _clock = clock;
        _resume = _network = false;
        LastRefresh = reason;
        return reason;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    private void Capture(E2eRoute r, long now)
    {
        if (_references.ContainsKey(r.Front.IndexId))
        {
            return;
        }
        bool Usable(E2eRouteHistory h) => h.Samples >= 3 && h.TypicalMs > 0 && h.Reliability >= 0.8
            && h.Strikes == 0 && now - h.LastProbe is >= 0 and <= 604800;
        var normal = r.Slots.Where(x => !_schedule.IsPeak(x.Key * 3) && Usable(x.Value))
            .Select(x => x.Value).ToList();
        if (normal.Count == 0 && r.Overall is { } overall && Usable(overall))
        {
            normal.Add(overall);
        }
        if (normal.Count > 0)
        {
            _references[r.Front.IndexId] = (Median(normal.Select(h => h.TypicalMs)), Median(normal.Select(h => h.JitterMs)));
        }
    }

    public WebReference? Reference(E2eRoute route) =>
        _references.TryGetValue(route.Front.IndexId, out var value)
            ? new(value.Cost, value.Jitter) : null;

    private bool _slow, _noisy, _failing;
    private int _trippedProviders;

    internal object Evidence() => new
    {
        Enabled,
        ClockPeak = _clock,
        MeasuredPeak,
        State = State.ToString(),
        Refresh = LastRefresh.ToString(),
        Pending = Pending.ToString(),
        Comparable,
        Failed,
        Inconclusive,
        LatencyRatio,
        JitterRatio,
        Slow = _slow,
        Noisy = _noisy,
        Failing = _failing,
        TrippedProviders = _trippedProviders,
        BadVotes = _bad,
        GoodVotes = _good,
        LastEvidence = _lastEvidence
    };

    internal void ObserveShadow(List<E2eResult> results, List<WebReference?> references, long now, E2eRoute? trip)
    {
        _references.Clear();
        for (var i = 0; i < results.Count; i++)
        {
            if (references[i] is { } r)
            {
                _references[results[i].Route.Front.IndexId] = (r.Cost, r.Jitter);
            }
        }
        Observe(results, now, trip);
    }

    public void Observe(List<E2eResult> results, long now, E2eRoute? businessTrip = null)
    {
        if (!Enabled)
        {
            return;
        }
        static string Provider(E2eRoute route) => string.IsNullOrEmpty(route.Front.Subid)
            ? route.Source.Subscription : route.Front.Subid;
        if (businessTrip != null && Provider(businessTrip).Length > 0)
        {
            _trips[Provider(businessTrip)] = now;
        }
        var samples = results.Where(r => !r.Timing.SoftFailure && _references.ContainsKey(r.Route.Front.IndexId))
            .Select(r => (Result: r, Provider: Provider(r.Route), Base: _references[r.Route.Front.IndexId])).ToList();
        var valid = samples.Where(s => s.Result.Timing.Success).ToList();
        Comparable = samples.Count;
        Failed = samples.Count - valid.Count;
        LatencyRatio = valid.Count == 0 ? null : Median(valid.Select(s => s.Result.Timing.Cost / s.Base.Cost));
        JitterRatio = valid.Count == 0 ? null : Median(valid.Select(s =>
            s.Result.Route.History.JitterMs / Math.Max(20, s.Base.Jitter)));
        static bool Multiple(IEnumerable<string> providers) =>
            providers.Where(p => !string.IsNullOrEmpty(p)).Distinct().Take(2).Count() == 2;
        // A confirmation pair, single-provider batch or shared outage cannot
        // establish either network-wide congestion or recovery.
        Inconclusive = Comparable < 4 || valid.Count < 2 || !Multiple(samples.Select(s => s.Provider));
        // Sparse batches must not prolong fast confirmation indefinitely.
        if (now - _lastEvidence > _options.EvidenceTimeoutMinutes * 60)
        {
            _bad = _good = 0;
        }
        _slow = _noisy = _failing = false;
        _trippedProviders = _trips.Values.Count(t => now - t is >= 0 and <= 600);
        if (Inconclusive)
        {
            return;
        }
        var latency = 1 + _options.LatencyIncreasePercent / 100d;
        _slow = LatencyRatio >= latency && Multiple(valid.Where(s => s.Result.Timing.Cost >= latency * s.Base.Cost)
            .Select(s => s.Provider));
        _noisy = JitterRatio >= _options.JitterMultiplier && Multiple(valid.Where(s =>
            s.Result.Route.History.JitterMs >= _options.JitterMultiplier * Math.Max(20, s.Base.Jitter)).Select(s => s.Provider));
        _failing = Failed * 100 >= Comparable * _options.FailureRatePercent
            && Multiple(samples.Where(s => !s.Result.Timing.Success).Select(s => s.Provider));
        var bad = _slow || _noisy || _failing || _trippedProviders >= 2;
        _lastEvidence = now;
        _bad = bad ? _bad + 1 : 0;
        _good = !bad && Multiple(valid.Select(s => s.Provider)) && LatencyRatio < latency
            && JitterRatio < _options.JitterMultiplier && Failed * 100 < Comparable * _options.FailureRatePercent ? _good + 1 : 0;
        if (_bad >= _options.EnterConfirmRounds && _measured != true)
        {
            _measured = true;
            Pending = WebRefreshReason.Congestion;
        }
        else if (_good >= _options.ExitConfirmRounds && Peak)
        {
            _measured = false;
            Pending = WebRefreshReason.Recovery;
        }
    }
}
