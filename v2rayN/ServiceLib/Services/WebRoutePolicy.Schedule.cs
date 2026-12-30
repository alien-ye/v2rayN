namespace ServiceLib.Services;

public sealed partial class WebRoutePolicy
{
    private readonly Dictionary<string, int> _refresh = new();
    private bool? _peak;
    private int _refreshTotal;
    private int _cadence;
    private WebRefreshReason _requestedRefresh;
    private WebRefreshReason _reason;
    public WebAdaptivePeak Adaptive { get; } = new();

    public void BeginRound(List<E2eRoute> routes, DateTimeOffset local)
    {
        _requestedRefresh = Adaptive.Begin(routes, local);
        if (_requestedRefresh is WebRefreshReason.Network or WebRefreshReason.Resume)
        {
            ResetHealth();
        }
    }

    private int CoverageMinutes => Adaptive.Enabled && Adaptive.Peak && _settings.Shortlist.CoverageMinutes > 0
        ? Math.Min(_settings.AdaptivePeak.PeakCoverageMinutes, _settings.Shortlist.CoverageMinutes)
        : _settings.Shortlist.CoverageMinutes;

    public bool PeriodChanged(int hour) =>
        _settings.Shortlist.Enabled && _peak.HasValue && _peak.Value != _settings.Shortlist.IsPeak(hour);

    private void PrepareSchedule(List<E2eRoute> routes, E2eRoute active, WebShortlist? shortlist, long now)
    {
        var options = _settings.Shortlist;
        _cadence = _settings.IntervalMinutes * 60;
        if (shortlist == null)
        {
            _peak = null;
            _refresh.Clear();
            _refreshTotal = 0;
            return;
        }

        var eligible = routes.Where(r => r == active || r.RetryAt <= now).ToList();
        var clock = shortlist.ClockPeak ?? shortlist.Peak;
        var changed = _requestedRefresh != WebRefreshReason.None || (_peak.HasValue && _peak != clock);
        _peak = clock;
        if (changed)
        {
            _reason = _requestedRefresh == WebRefreshReason.None ? WebRefreshReason.Boundary : _requestedRefresh;
            _requestedRefresh = WebRefreshReason.None;
        }
        if (options.RefreshSeconds == 0 || changed || _refresh.Count == 0)
        {
            _refresh.Clear();
            _refreshTotal = 0;
        }
        if (changed)
        {
            // Wins and trials from the departing period cannot count toward
            // the new comparison. Keep the live selector and its hold timer.
            _challenger = _trial = null;
            if (!_settings.Health.PreserveDegradation || _reason is not (WebRefreshReason.Congestion or WebRefreshReason.Recovery))
            {
                _baseline.Clear();
                _degradedRounds = 0;
            }
            _wins = 0;
            if (options.RefreshSeconds > 0)
            {
                foreach (var route in shortlist.Members.Concat(eligible.OrderBy(LastAttempt)))
                {
                    _refresh.TryAdd(route.Front.IndexId, _refresh.Count);
                }
                _refreshTotal = _refresh.Count;
            }
        }
        if (_refresh.Count > 0)
        {
            foreach (var route in routes.Where(r => r != active && r.RetryAt > now))
            {
                if (_refresh.Remove(route.Front.IndexId))
                {
                    _refreshTotal--;
                }
            }
        }

        if (options.CoverageMinutes > 0)
        {
            var outsiders = eligible.Count(r => r != active && !shortlist.Members.Contains(r));
            var batches = Math.Max(1, (outsiders + options.RotationSlots - 1) / options.RotationSlots);
            _cadence = Math.Clamp(CoverageMinutes * 60 / batches, 60, _cadence);
        }
    }

    private int Cadence => _verify ? _settings.ConfirmSeconds : _suspect ? SuspectSeconds : Adaptive.Pending != WebRefreshReason.None ? 5
        : _refresh.Count > 0 ? _settings.Shortlist.RefreshSeconds
        : Adaptive.Transitioning ? Math.Min(_cadence, 30) : _cadence;

    // Start-to-start budget, with breathing room after slow batches. Never
    // overlap probes or try to replay missed intervals after a long pause.
    public int WaitSeconds(long elapsedMs) =>
        _verify || _suspect || _settings.Shortlist.Enabled && _settings.Shortlist.CoverageMinutes > 0 || _refresh.Count > 0
            ? Math.Max(5, Cadence - (int)(elapsedMs / 1000))
            : _settings.IntervalMinutes * 60;

    public string ScheduleSummary(List<E2eRoute> routes, long now)
    {
        var text = "";
        var minutes = CoverageMinutes;
        if (Adaptive.Enabled)
        {
            var ratio = Adaptive.LatencyRatio?.ToString("P0") ?? "—";
            var jitter = Adaptive.JitterRatio?.ToString("F1") ?? "—";
            text = string.Format(AutoE2ePlan.Text("AdaptiveSummary"), AutoE2ePlan.Text(Adaptive.Inconclusive ? "LoadUnknown" : "Load" + Adaptive.State),
                Adaptive.Comparable, Adaptive.Failed, ratio, jitter)
                + (Adaptive.Inconclusive ? AutoE2ePlan.Text("NoQuorum") : "");
        }
        if (Health is { } h)
        {
            if (h.Alert)
            {
                text += AutoE2ePlan.Text("HealthAlert");
            }
            text += string.Format(AutoE2ePlan.Text("HealthSummary"), AutoE2ePlan.Text("Health" + h.Active),
                AutoE2ePlan.Text("Health" + h.Availability), h.Failed, h.Total, h.Unreferenced, h.FailedProviders);
        }
        if (minutes > 0)
        {
            var eligible = routes.Where(r => r.RetryAt <= now).ToList();
            var recent = eligible.Count(r => LastAttempt(r) > 0 && now - LastAttempt(r) <= minutes * 60);
            text += string.Format(AutoE2ePlan.Text("RecentCoverage"), minutes, recent, eligible.Count, Cadence);
        }
        if (_refreshTotal > 0)
        {
            text += " · " + AutoE2ePlan.Text("Refresh" + _reason);
            text += string.Format(AutoE2ePlan.Text("PeriodRefresh"), _refreshTotal - _refresh.Count, _refreshTotal);
        }
        return text;
    }
}
