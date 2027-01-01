namespace ServiceLib.Services;

// A probe priority, never a selector allowlist. Only an actual probe can win.
public sealed record WebShortlist(bool Peak, int Limit, List<E2eRoute> Members)
{
    public bool? ClockPeak { get; init; }

    public static WebShortlist? Build(List<E2eRoute> routes, DateTimeOffset local, WebRouteSettings settings,
        bool? measuredPeak = null)
    {
        var options = settings.Shortlist;
        if (!options.Enabled)
        {
            return null;
        }

        var now = local.ToUnixTimeSeconds();
        var peak = measuredPeak ?? options.IsPeak(local.Hour);
        var limit = peak ? options.PeakSize : options.NormalSize;
        double Score(E2eRoute route)
        {
            if (route.RetryAt != 0 || route.History.Strikes != 0 || route.Overall?.Strikes > 0)
            {
                return double.PositiveInfinity;
            }

            if (route.Overall is { LastBusinessTrip: > 0 } history && history.RecoverySuccesses < options.MinSuccesses)
            {
                return double.PositiveInfinity;
            }

            // A poor current slot overrides yesterday's good neighbours. Across
            // slots use only observations from this part of the local day.
            var current = route.History;
            var recent = now - current.LastProbe <= 7 * 86400 && current.Samples > 0;
            if (recent && (current.Reliability < options.ReliabilityPercent / 100d
                || current.JitterMs > settings.ReserveJitterMs))
            {
                return double.PositiveInfinity;
            }
            double best = double.PositiveInfinity;
            foreach (var (slot, h) in route.Slots)
            {
                // Keep actual measurements in their wall-clock bucket. A fresh
                // live result can outrank a prior from the other time of day.
                var live = slot == local.Hour / 3 && now - h.LastProbe <= settings.StaleMinutes * 60;
                if ((!live && options.IsPeak(slot * 3) != peak) || now - h.LastProbe > 7 * 86400
                    || h.Strikes != 0 || h.TypicalMs <= 0 || h.JitterMs > settings.ReserveJitterMs
                    || h.Reliability < options.ReliabilityPercent / 100d || h.Samples < options.MinSuccesses)
                {
                    continue;
                }
                var successes = JsonSerializer.Deserialize<double[]>(h.Window)?.Length ?? 0;
                if (successes < options.MinSuccesses)
                {
                    continue;
                }
                var score = h.TypicalMs / Math.Max(0.2, h.Reliability) + settings.JitterFactor * h.JitterMs
                    + settings.SamplePenaltyMs / Math.Sqrt(successes);
                // Penalize old observations without erasing yesterday's peak
                // winners at the start of the next peak.
                score *= 1 + Math.Clamp((now - h.LastProbe) / 86400d, 0, 7) * 0.05;
                if (slot == local.Hour / 3)
                {
                    best = score;
                    break;
                }
                best = Math.Min(best, score * 1.15);
            }
            if (recent && current.TypicalMs > 0 && current.Samples < options.MinSuccesses)
            {
                best = Math.Max(best, current.Cost());
            }
            return best - (route.Source.Monthly ? settings.MonthlyBonusMs : 0);
        }

        var members = routes.Select(r => (Route: r, Score: Score(r))).Where(x => double.IsFinite(x.Score))
            .OrderBy(x => x.Score).Take(limit).Select(x => x.Route).ToList();
        return new(peak, limit, members) { ClockPeak = options.IsPeak(local.Hour) };
    }
}
