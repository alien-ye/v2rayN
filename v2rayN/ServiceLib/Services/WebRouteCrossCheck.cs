namespace ServiceLib.Services;

public enum CrossCheckProbe { ConnectionFailed, NoContent, UnexpectedResponse }

public enum CrossCheckResult { Skipped, Healthy, Recovered, Inconclusive, Failover }

public static class WebRouteCrossCheck
{
    public const string Target = "https://cp.cloudflare.com/generate_204";

    public static async Task<CrossCheckResult> CheckAsync(WebRouteDecision decision, bool burst,
        string primary, Func<E2eRoute, CancellationToken, Task<CrossCheckProbe>> check, CancellationToken ct)
    {
        var current = decision.Current;
        if (decision.Selected != current || (!burst && !current.Timing.Retried && !current.Timing.SoftFailure)
            || (!current.Timing.Success && !current.Timing.SoftFailure)
            || !Uri.TryCreate(primary, UriKind.Absolute, out var uri)
            || uri.IdnHost.Equals("cp.cloudflare.com", StringComparison.OrdinalIgnoreCase))
        {
            return CrossCheckResult.Skipped;
        }

        // Compare reachability only. Never mix different destinations in latency scores.
        var first = await check(current.Route, ct);
        if (first == CrossCheckProbe.NoContent)
        {
            return CrossCheckResult.Healthy;
        }
        var backup = decision.Ranked.FirstOrDefault(r => r.Route != current.Route && r.Timing.Success);
        if (first != CrossCheckProbe.ConnectionFailed || backup == null
            || await check(backup.Route, ct) != CrossCheckProbe.NoContent)
        {
            return CrossCheckResult.Inconclusive;
        }

        var retry = await check(current.Route, ct);
        if (retry == CrossCheckProbe.NoContent)
        {
            return CrossCheckResult.Recovered;
        }
        return retry == CrossCheckProbe.ConnectionFailed ? CrossCheckResult.Failover : CrossCheckResult.Inconclusive;
    }

    public static async Task<CrossCheckProbe> ProbeAsync(HttpClient client, CancellationToken ct)
    {
        using var response = await client.GetAsync(Target, HttpCompletionOption.ResponseHeadersRead, ct);
        return response.StatusCode == HttpStatusCode.NoContent
            ? CrossCheckProbe.NoContent : CrossCheckProbe.UnexpectedResponse;
    }
}
