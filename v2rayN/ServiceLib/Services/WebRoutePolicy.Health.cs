namespace ServiceLib.Services;

public sealed record WebHealthEvidence(string Global, string Active, string Availability, double? BaselineMs,
    int DegradedRounds, int Total, int Failed, int Unreferenced, int FailedProviders, int Timeouts,
    int ProxyErrors, int HttpErrors, int OtherErrors, int SoftFailures, int Votes, bool Alert, bool VerificationPending);

public sealed partial class WebRoutePolicy
{
    private int _failureVotes;
    private long _lastFailureVote;
    private bool _verify;
    private double? ActiveBaselineMs { get; set; }
    public List<E2eRoute> Verification { get; private set; } = [];
    public WebHealthEvidence? Health { get; private set; }

    private void ResetHealth()
    {
        _failureVotes = 0;
        _verify = false;
        Health = null;
    }

    private static string Provider(E2eRoute r) => string.IsNullOrEmpty(r.Front.Subid)
        ? r.Source.Subscription : r.Front.Subid;

    // Count even the fronts which never succeeded. Do not feed votes back into
    // the global detector or attribute a provider-wide incident to each route.
    public WebHealthEvidence ObserveHealth(List<E2eResult> results, E2eResult current, long now)
    {
        var options = _settings.Health;
        var total = results.Count(r => !r.Timing.SoftFailure);
        var failed = results.Where(r => !r.Timing.Success && !r.Timing.SoftFailure).ToList();
        var providers = failed.Select(r => Provider(r.Route)).Where(p => p.Length > 0).Distinct().Count();
        var insufficient = total < options.MinimumSamples;
        var high = failed.Count * 100 >= total * options.FailurePercent;
        var bad = !insufficient && high
            && providers >= options.MinimumProviders;
        if (!bad || now < _lastFailureVote || now - _lastFailureVote > options.MaxGapSeconds)
        {
            _failureVotes = 0;
        }
        if (bad)
        {
            _failureVotes++;
            _lastFailureVote = now;
        }
        var alert = _failureVotes == options.ConfirmRounds;
        _verify |= alert && options.VerifyOnAlert;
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
            failed.Count - timeouts - proxy - http, results.Count - total, _failureVotes, alert, _verify);
    }
}
