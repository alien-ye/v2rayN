namespace ServiceLib.Models.Entities;

// One rolling observation per pair of profiles, core and probe targets.
public class E2eRouteHistory
{
    [PrimaryKey]
    public string RouteKey { get; set; }

    [Indexed]
    public long LastProbe { get; set; }
    public long LastDownload { get; set; }
    public double LatencyMs { get; set; }
    public double SpeedMBps { get; set; }
    public double Reliability { get; set; }
    public int Failures { get; set; }

    public void Record(long now, int delay, double? download)
    {
        var success = delay > 0 && download is not <= 0;
        Reliability = LastProbe == 0 ? (success ? 1 : 0) : (0.7 * Reliability) + (success ? 0.3 : 0);
        Failures = success ? 0 : Failures + 1;
        LastProbe = now;
        if (delay > 0)
        {
            LatencyMs = LatencyMs > 0 ? (0.7 * LatencyMs) + (0.3 * delay) : delay;
        }
        if (download.HasValue)
        {
            SpeedMBps = download.Value;
            LastDownload = now;
        }
    }

    public double Score(long now)
    {
        if (Failures > 0 || LastProbe == 0 || now - LastProbe > 3600)
        {
            return 0;
        }

        var speed = now - LastDownload <= 3600 ? SpeedMBps : 0;
        return (40 * Reliability) + (30 * 200 / (200 + LatencyMs)) + (30 * speed / (speed + 5));
    }
}
