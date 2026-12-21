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
    private (string Active, string Candidate) _pair;
    private readonly Queue<(int Active, int Candidate, long At)> _samples = new();

    public E2eResult? Candidate(E2eResult current, IEnumerable<E2eResult> results, long now)
    {
        if (!current.Timing.Success || current.Route.History.Samples < 2
            || (_lastAttempt != 0 && now - _lastAttempt < 900))
        {
            return null;
        }

        var margin = Math.Max(12, 0.15 * current.Cost);
        var other = results.Where(r => r != current && r.Timing.Success
            && r.Route.History.Samples >= 2 && r.Route.History.Strikes == 0
            && Math.Abs(r.Cost - current.Cost) <= margin
            && Math.Abs(r.Timing.Cost - current.Timing.Cost) <= margin)
            .MinBy(r => r.Cost);
        if (other != null)
        {
            _lastAttempt = now;
        }
        return other;
    }

    public WebPageResult Compare(E2eResult current, E2eResult other, int activeMs, int otherMs, long now)
    {
        WebPageResult Result(WebPageVerdict verdict) => new(other, activeMs, otherMs, verdict, _samples.Count);
        var pair = (current.Route.History.RouteKey, other.Route.History.RouteKey);
        if (_pair != pair)
        {
            _samples.Clear();
            _pair = pair;
        }
        if (activeMs <= 0 || otherMs <= 0)
        {
            return Result(WebPageVerdict.Failed);
        }
        _samples.Enqueue((activeMs, otherMs, now));
        while (_samples.Count > 3 || now - _samples.Peek().At > 3600)
        {
            _samples.Dequeue();
        }
        if (_samples.Count < 3)
        {
            return Result(WebPageVerdict.Collecting);
        }
        if (_samples.Any(s => s.Candidate >= s.Active))
        {
            return Result(WebPageVerdict.Inconsistent);
        }

        var active = _samples.Select(s => s.Active).Order().ToArray();
        var candidate = _samples.Select(s => s.Candidate).Order().ToArray();
        static int Jitter(int[] ms) => Math.Min(ms[1] - ms[0], ms[2] - ms[1]);
        var noise = 1.5 * (Jitter(active) + Jitter(candidate));
        var margin = Math.Max(12, Math.Max(0.15 * active[1], noise));
        return Result(active[1] - candidate[1] >= margin + Math.Max(0, other.Cost - current.Cost)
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
