namespace ServiceLib.Models.Entities;

// Separate table so previous download-based scores cannot influence web routing.
[Table("E2eWebHistory")]
public class E2eRouteHistory
{
    [PrimaryKey]
    public string RouteKey { get; set; }

    [Indexed]
    public long LastProbe { get; set; }
    public long RetryAt { get; set; }
    public int Strikes { get; set; }
    public int Samples { get; set; }
    public double Reliability { get; set; }
    public double TypicalMs { get; set; }
    public double JitterMs { get; set; }
    public string Window { get; set; } = "[]";

    public void Record(long now, double cost, bool slow)
    {
        var success = cost > 0;
        Reliability = Samples == 0 ? (success ? 1 : 0) : (0.75 * Reliability) + (success ? 0.25 : 0);
        Samples++;
        LastProbe = now;
        if (success)
        {
            var recent = JsonSerializer.Deserialize<List<double>>(Window) ?? [];
            recent.Add(cost);
            if (recent.Count > 5)
            {
                recent.RemoveAt(0);
            }
            Window = JsonSerializer.Serialize(recent);
            TypicalMs = Median(recent);
            JitterMs = Median(recent.Select(x => Math.Abs(x - TypicalMs)));
        }

        if (!success || slow)
        {
            Strikes = Math.Min(8, Strikes + 1);
            // Allow one immediate recheck. Repeated misses back off from 15 min to 6 h.
            RetryAt = Strikes < 2 ? 0 : now + Math.Min(21600, 900 << (Strikes - 2));
        }
        else
        {
            Strikes = 0;
            RetryAt = 0;
        }
    }

    public double Cost()
    {
        if (TypicalMs <= 0)
        {
            return double.PositiveInfinity;
        }
        return (TypicalMs + JitterMs) / Math.Max(0.2, Reliability);
    }

    private static double Median(IEnumerable<double> numbers)
    {
        var sorted = numbers.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }
}
