namespace ServiceLib.Services;

// Core messages describe failures while opening an outbound. Only HTTP responses
// read by the probe client can establish that the destination itself was busy.
public readonly record struct WebFailureEvidence(int Errors, int Targets, bool Tripped, bool Shared);

public sealed class WebRouteFailureMonitor
{
    private readonly Queue<long> _recent = new();
    private string? _tag;
    private long _nextCheck;
    private long _nextTrip;
    private long? _lastTrip;
    private WebCircuitSettings _settings = new();
    private readonly Queue<(long At, int Target)> _errors = new();
    private readonly Dictionary<int, int> _targets = new();

    private void DropOldest()
    {
        var target = _errors.Dequeue().Target;
        if (--_targets[target] == 0)
        {
            _targets.Remove(target);
        }
    }

    public void Configure(WebCircuitSettings settings)
    {
        lock (_recent)
        {
            if (_settings != settings)
            {
                _settings = settings;
                _nextTrip = _nextCheck = 0;
                Trim(Environment.TickCount64);
                if (!settings.Enabled)
                {
                    _errors.Clear();
                    _targets.Clear();
                }
            }
        }
    }

    public void Select(string? tag, long? trippedAt = null)
    {
        lock (_recent)
        {
            if (_tag != tag)
            {
                _tag = tag;
                _recent.Clear();
                _errors.Clear();
                _targets.Clear();
                _nextTrip = _nextCheck = 0;
            }
            if (trippedAt != null)
            {
                _lastTrip = trippedAt;
            }
        }
    }

    private void Trim(long now)
    {
        while (_errors.TryPeek(out var error) && now - error.At > _settings.WindowSeconds * 1000L)
        {
            DropOldest();
        }
        while (_recent.TryPeek(out var first) && now - first > _settings.BurstSeconds * 1000L)
        {
            _recent.Dequeue();
        }
    }

    public WebFailureEvidence Snapshot(long now)
    {
        lock (_recent)
        {
            Trim(now);
            var targets = _targets.Count;
            var tripped = _settings.Enabled && _errors.Count >= _settings.Errors && targets >= _settings.DistinctTargets;
            return new(_errors.Count, targets, tripped,
                tripped && _lastTrip is long at && now - at < _settings.SharedGuardSeconds * 1000L);
        }
    }

    // The error stream does not expose the inbound. Exclude every known probe
    // host, even when its message arrives after the corresponding socket closes.
    public static string? Destination(string line, string? primary)
    {
        const string prefix = "open connection to ";
        var start = line.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }
        start += prefix.Length;
        var end = line.IndexOf(" using outbound/", start, StringComparison.Ordinal);
        if (end <= start || !Uri.TryCreate("https://" + line[start..end], UriKind.Absolute, out var uri))
        {
            return null;
        }
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        return host is "" or "cp.cloudflare.com" or "speed.cloudflare.com"
            || string.Equals(host, primary?.TrimEnd('.'), StringComparison.OrdinalIgnoreCase) ? null : host;
    }

    // TryParse has already validated the outbound and extracted its tag.
    // Match the endpoint immediately before that same outbound, independent of protocol.
    public static bool IsProbeTarget(string line, Uri target)
    {
        var end = line.LastIndexOf(" using outbound/", StringComparison.Ordinal);
        return end > 0 && line.AsSpan(0, end).EndsWith($"open connection to {target.IdnHost}:{target.Port}",
            StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryParse(string line, out string tag, out int status)
    {
        tag = "";
        status = 0;
        const string marker = "using outbound/";
        var start = line.LastIndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }
        start += marker.Length;
        var bracket = line.IndexOf('[', start);
        if (bracket <= start)
        {
            return false;
        }
        foreach (var ch in line.AsSpan(start, bracket - start))
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-'))
            {
                return false;
            }
        }
        var tagStart = bracket + 1;
        const int length = 20; // e2e- plus 16 hex digits
        if (line.Length <= tagStart + length || !line.AsSpan(tagStart).StartsWith("e2e-"))
        {
            return false;
        }
        foreach (var ch in line.AsSpan(tagStart + 4, length - 4))
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }
        var suffix = line.AsSpan(tagStart + length).TrimEnd();
        status = suffix switch
        {
            "]: unexpected HTTP response status: 503" => 503,
            "]: unexpected HTTP response status: 429" => 429,
            _ => 0
        };
        if (status == 0 && !(suffix.StartsWith("]: dial tcp ")
            && (suffix.EndsWith(": i/o timeout") || suffix.EndsWith(": connection refused")
                || suffix.EndsWith(": connect: connection refused"))))
        {
            return false;
        }
        tag = line.Substring(tagStart, length);
        return true;
    }

    // A trip must be able to wake a second round inside the burst rate limit.
    public bool ShouldRecheck(string tag, string? active, long nowMs, string? destination = null)
    {
        lock (_recent)
        {
            if (tag != active)
            {
                return false;
            }
            if (_tag == null)
            {
                Select(active);
            }
            if (tag != _tag)
            {
                return false;
            }
            Trim(nowMs);
            if (_settings.Enabled && destination != null)
            {
                if (_errors.Count >= 4096)
                {
                    DropOldest();
                }
                var target = StringComparer.OrdinalIgnoreCase.GetHashCode(destination);
                _errors.Enqueue((nowMs, target));
                _targets[target] = _targets.GetValueOrDefault(target) + 1;
                if (nowMs >= _nextTrip && _errors.Count >= _settings.Errors && _targets.Count >= _settings.DistinctTargets)
                {
                    _nextTrip = _nextCheck = nowMs + _settings.RecheckSeconds * 1000L;
                    _recent.Clear();
                    return true;
                }
            }
            if (nowMs < _nextCheck)
            {
                return false;
            }
            _recent.Enqueue(nowMs);
            if (_recent.Count < _settings.BurstErrors)
            {
                return false;
            }
            _recent.Clear();
            _nextCheck = nowMs + _settings.RecheckSeconds * 1000L;
            return true;
        }
    }

    public static async Task<WebRouteDecision> VerifyAsync(WebRouteDecision decision, WebFailureEvidence evidence,
        string primary, Func<E2eRoute, CancellationToken, Task<CrossCheckProbe>> check, CancellationToken ct)
    {
        if (!evidence.Tripped)
        {
            return decision;
        }
        var current = decision.Current;
        if (evidence.Shared)
        {
            // Never pin a confirmed dead route with an independently verified replacement.
            return decision.Reason == WebRouteReason.Failover ? decision
                : new(current, current, decision.Ranked, WebRouteReason.SharedFailure);
        }

        var backup = decision.Ranked.FirstOrDefault(r => r.Route != current.Route && r.Timing.Success);
        if (backup != null && Uri.TryCreate(primary, UriKind.Absolute, out var uri)
            && !uri.IdnHost.Equals("cp.cloudflare.com", StringComparison.OrdinalIgnoreCase)
            && await check(backup.Route, ct) == CrossCheckProbe.NoContent)
        {
            return new(current, backup, decision.Ranked, WebRouteReason.BusinessFailover);
        }
        // The primary may itself be Cloudflare. Preserve independent hard-failure
        // recovery but never force a healthy-looking route off on one target alone.
        return decision.Reason == WebRouteReason.Failover ? decision
            : new(current, current, decision.Ranked, WebRouteReason.BusinessUnverified);
    }
}
