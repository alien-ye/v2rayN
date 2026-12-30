namespace ServiceLib.Services;

public sealed record WebHistoryWindow(long Last, int Count, double Cost, double First, double Warm);
public sealed record WebHistoryBaseline(WebReference Center, double First, double Warm, double FirstMad,
    double WarmMad, int Samples, int Buckets, long Last, List<WebHistoryWindow> Windows);

// A daily immutable snapshot. Only prior local dates can contribute. Never open
// traffic logs, profile files or the selector database for an experiment.
internal sealed class WebShadowHistory
{
    private sealed record Node([property: JsonPropertyName("Node")] string Name);
    private sealed record Sample(Node Route, WebTiming? Timing, string Provider);
    private sealed record Round(string Outcome, DateTimeOffset At, string Exit, List<Sample> Samples);
    private sealed record Observation(long At, WebTiming Timing);
    private readonly Dictionary<(string, string), WebHistoryBaseline> _values = new();
    public int Skipped { get; private set; }

    internal static string Provider(E2eRoute route)
    {
        var value = string.IsNullOrEmpty(route.Front.Subid) ? route.Source.Subscription : route.Front.Subid;
        return string.IsNullOrEmpty(value) ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];
    }

    internal WebHistoryBaseline? Find(E2eRoute route) => _values.GetValueOrDefault((Provider(route), route.Front.Remarks));

    private static double Median(IEnumerable<double> sequence)
    {
        var a = sequence.Order().ToArray();
        return (a[(a.Length - 1) / 2] + a[a.Length / 2]) / 2;
    }

    internal static WebShadowHistory Read(string directory, string exit, DateTime today, WebRouteSettings settings,
        CancellationToken cancellation)
    {
        var options = settings.Shadow;
        var result = new WebShadowHistory();
        var groups = new Dictionary<(string, string), List<Observation>>();
        for (int i = 1; i <= Math.Min(options.HistoryDays, settings.Journal.RetentionDays); i++)
        {
            var date = today.AddDays(-i);
            var file = Path.Combine(directory, FormattableString.Invariant($"rounds-{date:yyyy-MM-dd}.jsonl"));
            if (!File.Exists(file))
            {
                continue;
            }
            try
            {
                foreach (var line in File.ReadLines(file))
                {
                    cancellation.ThrowIfCancellationRequested();
                    Round? round;
                    try
                    {
                        round = JsonSerializer.Deserialize<Round>(line);
                    }
                    catch (JsonException)
                    {
                        result.Skipped++;
                        continue;
                    }
                    if (round is not { Outcome: "Complete", Samples: not null } || round.Exit != exit
                        || round.At.Date != date || settings.Shortlist.IsPeak(round.At.Hour))
                    {
                        continue;
                    }
                    var samples = round.Samples.Where(s => s?.Route != null && !string.IsNullOrEmpty(s.Route.Name)
                        && !string.IsNullOrEmpty(s.Provider));
                    foreach (var group in samples.GroupBy(s => (s.Provider, s.Route.Name)))
                    {
                        // A missing timing invalidates only this sample, not the whole round.
                        if (group.Count() != 1 || group.First().Timing is not { Success: true } timing)
                        {
                            continue;
                        }
                        if (!groups.TryGetValue(group.Key, out var values))
                        {
                            groups[group.Key] = values = [];
                        }
                        values.Add(new(round.At.ToUnixTimeSeconds(), timing));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.Skipped++;
            }
        }
        foreach (var (key, values) in groups)
        {
            if (values.Count < options.MinimumSamples)
            {
                continue;
            }
            var windows = values.GroupBy(v => v.At / (options.BucketMinutes * 60))
                .Select(g => new WebHistoryWindow(g.Max(v => v.At), g.Count(), Median(g.Select(v => v.Timing.Cost)),
                    Median(g.Select(v => (double)v.Timing.FirstMs)), Median(g.Select(v => v.Timing.WarmMs)))).ToList();
            if (windows.Count < options.MinimumBuckets)
            {
                continue;
            }
            var cost = Median(windows.Select(w => w.Cost));
            var first = Median(windows.Select(w => w.First));
            var warm = Median(windows.Select(w => w.Warm));
            result._values[key] = new(new(cost, Median(values.Select(v => Math.Abs(v.Timing.Cost - cost)))),
                first, warm, Median(values.Select(v => Math.Abs(v.Timing.FirstMs - first))),
                Median(values.Select(v => Math.Abs(v.Timing.WarmMs - warm))), values.Count, windows.Count, windows.Max(w => w.Last), windows);
        }
        return result;
    }
}
