namespace ServiceLib.Services;

public sealed record WebHealthEvidence(string Global, string Active, string Availability, double? BaselineMs,
    int DegradedRounds, int Total, int Failed, int Unreferenced, int FailedProviders, int Timeouts,
    int ProxyErrors, int HttpErrors, int OtherErrors, int SoftFailures, int Votes, bool Alert, bool VerificationPending)
{
    public int SuccessfulProviders { get; init; }
    public bool EpisodeActive { get; init; }
    public int Rechecked { get; init; }
    public int RawFailed { get; init; }
    public int RawTotal { get; init; }
}

public sealed partial class WebRoutePolicy
{
    private int _failureVotes;
    private long _lastFailureVote;
    private bool _verify;
    private bool _suspect;
    private bool _episode;
    private readonly HashSet<string> _cohort = [];
    private bool _checkingCohort;
    private readonly HashSet<E2eRoute> _healthOnly = [];
    public IReadOnlySet<E2eRoute> HealthOnly => _healthOnly;
    public bool HealthCheckDue => _suspect || _verify;
    private bool _verificationOutstanding;
    private bool _healthPending;
    private HashSet<string>? _healthKnown;
    private double? ActiveBaselineMs { get; set; }
    public List<E2eRoute> Verification { get; private set; } = [];
    public WebHealthEvidence? Health { get; private set; }

    private void ResetHealth()
    {
        _failureVotes = 0;
        _verify = _suspect = _verificationOutstanding = _episode = _checkingCohort = false;
        _healthKnown = null;
        _healthPending = false;
        _cohort.Clear();
        _healthOnly.Clear();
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

    internal bool KnownBeforeProbe(E2eRoute r) => _healthKnown?.Contains(HealthKey(r)) ?? Eligible(r);

    internal bool CanVote(E2eRoute r) => _checkingCohort
        ? _cohort.Contains(HealthKey(r)) : KnownBeforeProbe(r);

    private void ExpireVotes(long now)
    {
        if (!_episode && (now < _lastFailureVote || now - _lastFailureVote > _settings.Health.MaxGapSeconds))
        {
            _failureVotes = 0;
            _suspect = false;
            _cohort.Clear();
        }
    }

    // Keep the denominator of a suspect batch stable for one confirmation.
    // Reacquire routes by identity since the worker reloads them every round.
    private List<E2eRoute> ConfirmationBatch(List<E2eRoute> routes, E2eRoute active, long now)
    {
        ExpireVotes(now);
        _healthOnly.Clear();
        _checkingCohort = false;
        if (!_suspect || AwaitingConfirmation || _cohort.Count == 0)
        {
            return [];
        }
        var peers = routes.Where(r => r != active && _cohort.Contains(HealthKey(r))
            && (r.Overall?.BusinessRetryAt ?? 0) <= now).Take(E2eSpeedtestService.ProbeLimit - 1).ToList();
        if (peers.Count + (_cohort.Contains(HealthKey(active)) ? 1 : 0) < _settings.Health.MinimumSamples)
        {
            return [];
        }
        _checkingCohort = true;
        _healthOnly.UnionWith(peers.Where(r => !Eligible(r)));
        return peers;
    }

    // Call after every live round. If it ended before ObserveHealth, do not lose
    // a consumed verification request or keep displaying the previous batch.
    public void EndRound()
    {
        if (!_healthPending)
        {
            return;
        }
        _healthPending = false;
        _checkingCohort = false;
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
        var counted = results.Where(r => CanVote(r.Route)).ToList();
        var total = counted.Count(r => !r.Timing.SoftFailure);
        var failed = counted.Where(r => !r.Timing.Success && !r.Timing.SoftFailure).ToList();
        var providers = failed.Select(r => Provider(r.Route)).Where(p => p.Length > 0).Distinct().Count();
        var insufficient = total < options.MinimumSamples;
        var high = failed.Count * 100 >= total * options.FailurePercent;
        var bad = !insufficient && high
            && providers >= options.MinimumProviders;
        var successes = counted.Where(r => r.Timing.Success).Select(r => Provider(r.Route))
            .Where(p => p.Length > 0).Distinct().Count();
        var recovered = !insufficient && !high && successes >= options.MinimumProviders;
        var rechecked = _checkingCohort ? counted.Count : 0;
        _checkingCohort = false;
        ExpireVotes(now);
        // A completed confirmation consumes its one-shot exemption. A pair or
        // an aborted round cannot consume it. Only fresh failures earn a new one.
        if (rechecked > 0)
        {
            _cohort.Clear();
        }
        var alert = false;
        if (recovered)
        {
            _episode = _verify = false;
            _failureVotes = 0;
            _cohort.Clear();
        }
        else if (bad && !_episode)
        {
            _lastFailureVote = now;
            _failureVotes++;
            if (_failureVotes >= options.ConfirmRounds)
            {
                _episode = alert = true;
                _verify = options.VerifyOnAlert;
                _cohort.Clear();
            }
            else
            {
                _cohort.Clear();
                _cohort.UnionWith(counted.Where(r => !r.Timing.SoftFailure).Select(r => HealthKey(r.Route)));
            }
        }
        _suspect = !_episode && _failureVotes > 0;
        var availability = insufficient ? "Insufficient" : _episode ? "Degraded"
            : high ? "Suspect" : "Available";
        var active = current.Timing.SoftFailure ? "TargetBusy" : !current.Timing.Success ? "Unreachable"
            : _degradedRounds >= 2 ? "Degraded" : _degradedRounds > 0 || current.Timing.Cost > options.ElevatedMs ? "Elevated" : "Healthy";
        var global = !Adaptive.Enabled ? "Disabled" : Adaptive.Inconclusive ? "Inconclusive" : Adaptive.State.ToString();
        var timeouts = failed.Count(r => r.Timing.TimedOut);
        var proxy = failed.Count(r => !r.Timing.TimedOut && r.Timing.ProxyStatus > 0);
        var http = failed.Count(r => !r.Timing.TimedOut && r.Timing.ProxyStatus == 0 && r.Timing.HttpStatus > 0);
        return Health = new(global, active, availability, ActiveBaselineMs, _degradedRounds, total, failed.Count,
            failed.Count(r => Adaptive.Reference(r.Route) == null), providers, timeouts, proxy, http,
            failed.Count - timeouts - proxy - http, counted.Count - total, _failureVotes, alert, _verify)
        {
            SuccessfulProviders = successes,
            EpisodeActive = _episode,
            Rechecked = rechecked,
            RawTotal = results.Count(r => !r.Timing.SoftFailure),
            RawFailed = results.Count(r => !r.Timing.Success && !r.Timing.SoftFailure)
        };
    }
}
