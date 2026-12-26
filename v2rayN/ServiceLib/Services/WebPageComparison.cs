namespace ServiceLib.Services;

public enum WebPageVerdict { Failed, Collecting, Inconsistent, BelowMargin, Switch }

public record WebPageResult(E2eResult Candidate, int CurrentMs, int CandidateMs, WebPageVerdict Verdict, int Samples)
{
    public bool Switch => Verdict == WebPageVerdict.Switch;
}

// Compare the completion time of a small resource only when response timings
// alone cannot separate the two routes. Never use this endpoint for failover.
public sealed class WebPageComparison
{
    public const int Bytes = 16 * 1024;
    private long _lastAttempt;
    private readonly Dictionary<(string Active, string Candidate), Queue<(int Active, int Candidate, long At)>> _pairs = new();

    private WebRouteSettings _settings = new();

    public void Configure(WebRouteSettings settings)
    {
        if (_settings != settings)
        {
            _settings = WebRouteSettings.Validated(settings);
            _pairs.Clear();
            // Keep the rate limit across edits.
        }
    }

    public string? FollowUp(E2eRoute active, long now)
    {
        if (now - _lastAttempt < 900)
        {
            return null;
        }
        Expire(now);
        return _pairs.Where(p => p.Key.Active == active.History.RouteKey && p.Value.Count < 3)
            .OrderByDescending(p => p.Value.Count).ThenBy(p => p.Value.Peek().At)
            .Select(p => p.Key.Candidate).FirstOrDefault();
    }

    public E2eResult? Candidate(E2eResult current, IEnumerable<E2eResult> results, long now)
    {
        if (!current.Timing.Success || current.Route.History.Samples < 2
            || (_lastAttempt != 0 && now - _lastAttempt < 900))
        {
            return null;
        }

        Expire(now);
        var margin = WebSwitchMargin.For(_settings, current.BaseMs).RequiredMs;
        var other = results.Where(r => r != current && r.Timing.Success
            && r.Route.History.Samples >= 2 && r.Route.History.Strikes == 0
            && Math.Abs(r.Cost - current.Cost) <= margin
            && Math.Abs(r.Timing.Cost - current.Timing.Cost) <= margin)
            .OrderByDescending(r => _pairs.ContainsKey((current.Route.History.RouteKey, r.Route.History.RouteKey)))
            .ThenBy(r => r.Cost).FirstOrDefault();
        if (other != null)
        {
            _lastAttempt = now;
        }
        return other;
    }

    private void Expire(long now)
    {
        foreach (var (key, samples) in _pairs.ToArray())
        {
            while (samples.Count > 0 && now - samples.Peek().At > 3600)
            {
                samples.Dequeue();
            }
            if (samples.Count == 0)
            {
                _pairs.Remove(key);
            }
        }
    }

    public WebPageResult Compare(E2eResult current, E2eResult other, int activeMs, int otherMs, long now)
    {
        Expire(now);
        var pair = (current.Route.History.RouteKey, other.Route.History.RouteKey);
        if (!_pairs.TryGetValue(pair, out var samples))
        {
            samples = new();
        }
        WebPageResult Result(WebPageVerdict verdict) => new(other, activeMs, otherMs, verdict, samples.Count);
        if (activeMs <= 0 || otherMs <= 0)
        {
            return Result(WebPageVerdict.Failed);
        }
        _pairs[pair] = samples;
        samples.Enqueue((activeMs, otherMs, now));
        while (samples.Count > 3)
        {
            samples.Dequeue();
        }
        if (samples.Count < 3)
        {
            return Result(WebPageVerdict.Collecting);
        }
        if (samples.Any(s => s.Candidate >= s.Active))
        {
            return Result(WebPageVerdict.Inconsistent);
        }

        var active = samples.Select(s => s.Active).Order().ToArray();
        var candidate = samples.Select(s => s.Candidate).Order().ToArray();
        static int Jitter(int[] ms) => Math.Min(ms[1] - ms[0], ms[2] - ms[1]);
        var margin = WebSwitchMargin.For(_settings, active[1]).RequiredMs;
        var gain = active[1] - candidate[1] + _settings.JitterFactor * (Jitter(active) - Jitter(candidate));
        return Result(gain >= margin + Math.Max(0, other.Cost - current.Cost)
            ? WebPageVerdict.Switch : WebPageVerdict.BelowMargin);
    }

    public static async Task<int> MeasureAsync(HttpClient client, CancellationToken ct)
    {
        async Task<bool> Read(int size)
        {
            using var response = await client.GetAsync($"https://speed.cloudflare.com/__down?bytes={size}",
                HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != HttpStatusCode.OK
                || (response.Content.Headers.ContentLength is long length && length != size))
            {
                return false;
            }
            await response.Content.LoadIntoBufferAsync(size, ct);
            return (await response.Content.ReadAsByteArrayAsync(ct)).Length == size;
        }

        if (!await Read(1))
        {
            return 0;
        }
        var timer = Stopwatch.StartNew();
        return await Read(Bytes) ? (int)Math.Max(1, timer.ElapsedMilliseconds) : 0;
    }
}
