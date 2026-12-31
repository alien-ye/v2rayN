namespace ServiceLib.Services;

public sealed record WebStallEvidence(string Tag, DateTimeOffset At, int WindowSeconds, long Connections, int Domains);

// One instance per sampler. Rows are deltas ending at 'at', never a snapshot
// of all open connections. A new baseline cannot contribute "new" connections.
public sealed class WebTrafficStall
{
    private readonly Queue<(DateTimeOffset At, long Count, HashSet<int> Hosts)> _window = new();
    private WebStallSettings? _settings;
    private string? _tag;
    private DateTimeOffset _last, _since, _next;
    private int _interval;

    public void Reset()
    {
        _window.Clear();
        _tag = null;
        _next = default;
    }

    public WebStallEvidence? Observe(string? tag, IReadOnlyList<WebTrafficDelta> rows, DateTimeOffset at,
        WebStallSettings settings, int sampleSeconds)
    {
        if (!settings.Enabled || string.IsNullOrEmpty(tag) || tag == "direct")
        {
            Reset();
            return null;
        }
        if (_tag != tag || settings != _settings || sampleSeconds != _interval || at <= _last
            || (at - _last).TotalSeconds > Math.Min(settings.WindowSeconds, sampleSeconds * 3))
        {
            Reset();
            _settings = settings;
            _interval = sampleSeconds;
            _tag = tag;
            _since = _last = at;
            return null;
        }
        _last = at;
        long count = 0;
        HashSet<int> hosts = [];
        foreach (var row in rows)
        {
            if (row.Tag != tag)
            {
                continue;
            }
            if (row.Down > 0)
            {
                _window.Clear();
                _since = at;
                return null;
            }
            if (row.Connections > 0)
            {
                count += row.Connections;
                // The sampler has already removed IP literals and invalid names.
                if (row.Host.Length > 0)
                {
                    hosts.Add(StringComparer.OrdinalIgnoreCase.GetHashCode(row.Host));
                }
            }
        }
        var cutoff = at.AddSeconds(-settings.WindowSeconds);
        while (_window.TryPeek(out var first) && first.At <= cutoff)
        {
            _window.Dequeue();
        }
        if (count > 0)
        {
            _window.Enqueue((at, count, hosts));
        }
        if (_since > cutoff || at < _next || _window.Sum(x => x.Count) < settings.MinConnections)
        {
            return null;
        }
        var domains = _window.SelectMany(x => x.Hosts).Distinct().Count();
        if (domains < settings.MinDomains)
        {
            return null;
        }
        _next = at.AddSeconds(settings.RecheckSeconds);
        return new(tag, at, settings.WindowSeconds, _window.Sum(x => x.Count), domains);
    }
}
