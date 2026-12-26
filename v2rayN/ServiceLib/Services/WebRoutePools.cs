namespace ServiceLib.Services;

public enum WebPool { Active, Leader, Reserve, Rotation, Recheck, Cooling, Unseen, Stale, Unstable }

// Keep only display data. Never retain credentials or live profile references in the UI.
public record WebPoolRow(string Name, WebPool Kind, int Rank, double Estimate, double JitterMs,
    double Reliability, int Samples, long LastProbe, long RetryAt)
{
    public WebRouteSource Source { get; init; } = WebRouteSource.Unknown;
    public string Subscription => Source.Subscription.Length == 0 ? "—" : Source.Subscription;
    public string PolicyGroup => Source.PolicyGroup.Length == 0 ? "—" : Source.PolicyGroup;
    public bool Matches(string filter) => new[] { Name, Pool, Subscription, PolicyGroup }
        .Any(s => s.Contains(filter, StringComparison.OrdinalIgnoreCase));

    public bool Featured { get; init; }
    public string Pool => (Featured ? AutoE2ePlan.Text("Featured") + " · " : "") + AutoE2ePlan.Text("Pool" + Kind);
    public string Position => Rank == 0 ? "—" : Rank.ToString();
    public string Score => double.IsFinite(Estimate) ? Estimate.ToString("0.0") : "—";
    public string Jitter => double.IsFinite(Estimate) ? JitterMs.ToString("0.0") : "—";
    public string Success => Samples == 0 ? "—" : Reliability.ToString("P0");
    public string Last => LocalTime(LastProbe);
    public string Retry => LocalTime(RetryAt);

    private static string LocalTime(long seconds) => seconds == 0 ? "—"
        : DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("MM-dd HH:mm:ss");
}

public record WebRoutePools(IReadOnlyList<WebPoolRow> Rows, long Updated)
{
    public WebRouteComparison? Comparison { get; init; }
    public int Total => Rows.Count;
    public string Title => AutoE2ePlan.Text(Explored < Total ? "BuildingTitle" : "ReadyTitle");
    public int Explored => Rows.Count(r => r.LastProbe > 0);
    public int Count(WebPool kind) => Rows.Count(r => r.Kind == kind);
    public string ShortlistSummary { get; init; } = "";
    public string Summary => (ShortlistSummary.Length > 0 ? ShortlistSummary + " · " : "") + string.Format(AutoE2ePlan.Text("Pools"), Count(WebPool.Leader),
        Count(WebPool.Reserve), Count(WebPool.Rotation), Count(WebPool.Recheck), Count(WebPool.Cooling), Count(WebPool.Unseen),
        Count(WebPool.Stale), Count(WebPool.Unstable));
    public string Progress => string.Format(AutoE2ePlan.Text("Progress"), Explored, Total,
        Total == 0 ? 0 : (double)Explored / Total);
}
