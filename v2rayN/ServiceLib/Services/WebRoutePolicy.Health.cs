namespace ServiceLib.Services;

public sealed record WebHealthEvidence(string Global, string Active, string Availability, double? BaselineMs,
    int DegradedRounds, int Total, int Failed, int Unreferenced, int FailedProviders, int Timeouts,
    int ProxyErrors, int HttpErrors, int OtherErrors, int SoftFailures, int Votes, bool Alert, bool VerificationPending);

public sealed partial class WebRoutePolicy
{
    private int _failureVotes;
    private long _lastFailureVote;
    private bool _verify;
    private bool _suspect;
    private bool _verificationOutstanding;
    private bool _healthPending;
    private HashSet<string>? _healthKnown;
    private double? ActiveBaselineMs { get; set; }
    public List<E2eRoute> Verification { get; private set; } = [];
    public WebHealthEvidence? Health { get; private set; }

    private void ResetHealth()
    {
        _failureVotes = 0;
        _verify = _suspect = _verificationOutstanding = false;
        Health = null;
    }

    private static string HealthKey(E2eRoute r) => r.Overall?.RouteKey ?? r.History.RouteKey;

    // Snapshot before MeasureAsync mutates history. Only fronts that have
    // succeeded before and are not striking or cooling can cast a vote, so an
    // initial sweep of dead profiles or a recheck of known-bad routes cannot
    // masquerade as a batch-wide outage.
    private void CaptureHealthCandidates(IEnumerable<E2eRoute> routes)
    {
        _healthKnown = routes.Where(Eligible).Select(HealthKey).ToHashSet();
        _healthPending = true;
    }

    private bool Counted(E2eRoute r) => _healthKnown?.Contains(HealthKey(r)) ?? Eligible(r);

    // Call after every live round. If it ended before ObserveHealth, do not lose
    // a consumed verification request or keep displaying the previous batch.
    public void EndRound()
    {
        if (!_healthPending)
        {
            return;
        }
        _healthPending = false;
        if (_verificationOutstanding)
        {
            _verify = true;
            _verificationOutstanding = false;
        }
        Health = null;
    }

    private int SuspectSeconds => Math.Max(5, Math.Min(_settings.ConfirmSeconds, _settings.Health.MaxGapSeconds));

    private static string Provider(E2eRoute r) => string.IsNullOrEmpty(r.Front.Subid)
        ? r.Source.Subscription : r.Front.Subid;

    // Count fronts without a congestion reference, but only those with prior
    // success. Do not feed votes back into the global detector or attribute a
    // provider-wide incident to each route.
    public WebHealthEvidence ObserveHealth(List<E2eResult> results, E2eResult current, long now)
    {
        var options = _settings.Health;
        _verificationOutstanding = false;
        _healthPending = false;
        var counted = results.Where(r => Counted(r.Route)).ToList();
        var total = counted.Count(r => !r.Timing.SoftFailure);
        var failed = counted.Where(r => !r.Timing.Success && !r.Timing.SoftFailure).ToList();
        var providers = failed.Select(r => Provider(r.Route)).Where(p => p.Length > 0).Distinct().Count();
        var insufficient = total < options.MinimumSamples;
        var high = failed.Count * 100 >= total * options.FailurePercent;
        var bad = !insufficient && high
            && providers >= options.MinimumProviders;
        // Small batches such as confirmation pairs are neutral. The gap only
        // limits how votes accumulate before an alert; a confirmed episode lasts
        // until a qualifying healthy batch, so a sustained outage alerts once.
        if (!insufficient)
        {
            var expired = now < _lastFailureVote || now - _lastFailureVote > options.MaxGapSeconds;
            if (!bad || (expired && _failureVotes < options.ConfirmRounds))
            {
                _failureVotes = 0;
            }
            if (bad)
            {
                _failureVotes++;
                _lastFailureVote = now;
            }
        }
        var alert = bad && _failureVotes == options.ConfirmRounds;
        _verify |= alert && options.VerifyOnAlert;
        // Probe again soon enough for the next vote to fall inside the gap.
        _suspect = _failureVotes > 0 && _failureVotes < options.ConfirmRounds
            && now - _lastFailureVote is >= 0 && now - _lastFailureVote <= options.MaxGapSeconds;
        var availability = insufficient ? "Insufficient" : _failureVotes >= options.ConfirmRounds ? "Degraded"
            : high ? "Suspect" : "Available";
        var active = current.Timing.SoftFailure ? "TargetBusy" : !current.Timing.Success ? "Unreachable"
            : _degradedRounds >= 2 ? "Degraded" : _degradedRounds > 0 || current.Timing.Cost > options.ElevatedMs ? "Elevated" : "Healthy";
        var global = !Adaptive.Enabled ? "Disabled" : Adaptive.Inconclusive ? "Inconclusive" : Adaptive.State.ToString();
        var timeouts = failed.Count(r => r.Timing.TimedOut);
        var proxy = failed.Count(r => !r.Timing.TimedOut && r.Timing.ProxyStatus > 0);
        var http = failed.Count(r => !r.Timing.TimedOut && r.Timing.ProxyStatus == 0 && r.Timing.HttpStatus > 0);
        return Health = new(global, active, availability, ActiveBaselineMs, _degradedRounds, total, failed.Count,
            failed.Count(r => Adaptive.Reference(r.Route) == null), providers, timeouts, proxy, http,
            failed.Count - timeouts - proxy - http, counted.Count - total, _failureVotes, alert, _verify);
    }
}
