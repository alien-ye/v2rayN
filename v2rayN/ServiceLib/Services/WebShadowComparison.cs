namespace ServiceLib.Services;

public sealed record WebShadowSample(string Tag, double? EmaMs, WebReference? Guarded, WebReference? Mixed,
    bool Adjusted, double? FirstRatio, double? WarmRatio, WebHistoryBaseline? History);
public sealed record WebTailSignal(double? ThresholdMs, bool Spike, int Hits, int Count, bool WouldRecheck, bool WouldBypassHold);
public sealed record WebShadowRound(string HistoryStatus, int Skipped, List<WebShadowSample> Samples,
    string? ScoreChoice, string? EmaChoice, double? MarginMs, WebTailSignal? Tail, object? GuardedEvidence, object? MixedEvidence);

// Passive observers have no way to enqueue probes, change the selector, or
// write to live route statistics. All choices use only this batch and its past.
public sealed class WebShadowComparison(string directory, string exit)
{
    private readonly Dictionary<string, (long At, double Value)> _ema = new();
    private readonly HashSet<string> _reported = [];
    private readonly Queue<bool> _tail = new();
    private string? _active;
    private long _last;
    private WebShadowSettings? _options;
    private WebAdaptivePeak _guarded = new(), _mixed = new();
    private (DateTime, int, int, int, int, int, int, int)? _key;
    private Task<WebShadowHistory>? _load;
    private CancellationTokenSource? _cancel;

    public Task Prepare(DateTimeOffset at, WebRouteSettings settings, CancellationToken cancellation = default)
    {
        var o = settings.Shadow;
        var key = (at.Date, o.HistoryDays, o.BucketMinutes, o.MinimumSamples, o.MinimumBuckets,
            settings.Shortlist.PeakStartHour, settings.Shortlist.PeakEndHour, settings.Journal.RetentionDays);
        if (_options != o || !settings.Journal.Rounds)
        {
            Reset();
            _options = o;
        }
        if (!settings.Journal.Rounds || !o.BaselineEnabled || _key != key || _load?.IsCanceled == true)
        {
            _cancel?.Cancel();
            _cancel?.Dispose();
            _cancel = null;
            _load = null;
            _key = null;
            _reported.Clear();
            if (settings.Journal.Rounds && o.BaselineEnabled)
            {
                _key = key;
                _cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                var token = _cancel.Token;
                _load = Task.Run(() => WebShadowHistory.Read(directory, exit, at.Date, settings, token), token);
            }
        }
        return _load ?? Task.CompletedTask;
    }

    private void Reset()
    {
        _guarded = new();
        _mixed = new();
        _ema.Clear();
        _reported.Clear();
        _tail.Clear();
        _active = null;
    }

    public WebShadowRound? Observe(DateTimeOffset at, WebRouteSettings settings, WebAdaptivePeak live,
        List<E2eResult> results, WebRouteDecision decision, Func<E2eRoute, string> tag, E2eRoute? trip = null)
    {
        var o = settings.Shadow;
        if (!settings.Journal.Rounds || !(o.BaselineEnabled || o.TailEnabled || o.EmaEnabled))
        {
            return null;
        }
        if (live.LastRefresh is WebRefreshReason.Resume or WebRefreshReason.Network || at.ToUnixTimeSeconds() < _last)
        {
            Reset();
        }
        var history = _load?.IsCompletedSuccessfully == true ? _load.Result : null;
        var status = _load == null ? "Disabled" : history != null ? "Ready" : _load.IsCompleted ? "Failed" : "Loading";
        var now = at.ToUnixTimeSeconds();
        var samples = new List<WebShadowSample>();
        foreach (var r in results)
        {
            var id = tag(r.Route);
            double? ema = null;
            if (o.EmaEnabled && r.Timing.Success)
            {
                var weight = _ema.TryGetValue(id, out var old) ? Math.Pow(0.5, (now - old.At) / (double)o.EmaHalfLifeSeconds) : 0;
                ema = weight * old.Value + (1 - weight) * r.Timing.Cost;
                _ema[id] = (now, ema.Value);
            }
            var original = live.Reference(r.Route);
            var h = history?.Find(r.Route);
            var adjust = h != null && original != null && (original.Jitter > original.Cost * o.JitterPercent / 100
                || original.Cost > h.Center.Cost * (1 + o.ExcessPercent / 100d));
            double Blend(double a, double b) => a + (b - a) * o.BlendPercent / 100;
            var guarded = adjust ? h!.Center : original;
            var mixed = adjust ? new WebReference(Blend(original!.Cost, guarded!.Cost), Blend(original.Jitter, guarded.Jitter)) : original;
            // Include the source windows once per route and snapshot, then refer to them by tag.
            if (h != null && !_reported.Add(id))
            {
                h = h with { Windows = [] };
            }
            samples.Add(new(id, ema, guarded, mixed, adjust,
                r.Timing.Success ? r.Timing.FirstMs / h?.First : null, r.Timing.Success ? r.Timing.WarmMs / h?.Warm : null, h));
        }
        var current = decision.Current;
        var active = tag(current.Route);
        var currentSample = samples.Single(s => s.Tag == active);
        var margin = current.Timing.Success ? WebSwitchMargin.For(settings, current.BaseMs).RequiredMs : (double?)null;
        var valid = results.Where(r => r.Timing.Success).ToList();
        string? Choice(Func<E2eResult, double> score)
        {
            if (margin == null)
            {
                return null;
            }
            var best = valid.MinBy(score)!;
            return score(current) - score(best) >= margin && current.Timing.Cost - best.Timing.Cost >= margin
                ? tag(best.Route) : active;
        }
        var scoreChoice = Choice(r => r.Cost);
        var emaChoice = o.EmaEnabled ? Choice(r => _ema[tag(r.Route)].Value) : null;
        WebTailSignal? tail = null;
        if (o.TailEnabled)
        {
            if (active != _active || now - _last > o.TailGapSeconds || !current.Timing.Success)
            {
                _tail.Clear();
            }
            double? threshold = currentSample.Guarded is { } b ? Math.Max(o.TailFloorMs, b.Cost * o.TailMultiplier) : null;
            var spike = current.Timing.Success && current.Timing.Cost > threshold;
            if (current.Timing.Success && threshold.HasValue)
            {
                _tail.Enqueue(spike);
                if (_tail.Count > o.TailWindow)
                {
                    _tail.Dequeue();
                }
            }
            var hits = _tail.Count(v => v);
            var request = spike && hits >= o.TailHits && scoreChoice != active;
            tail = new(threshold, spike, hits, _tail.Count, request, request && decision.Reason == WebRouteReason.Hold);
        }
        _last = now;
        _active = active;

        object? Compare(WebAdaptivePeak detector, Func<WebShadowSample, WebReference?> select)
        {
            if (!o.BaselineEnabled || !live.Enabled)
            {
                return null;
            }
            detector.Configure(settings);
            detector.Begin([], at);
            detector.ObserveShadow(results, samples.Select(select).ToList(), now, trip);
            return detector.Evidence();
        }
        return new(status, history?.Skipped ?? 0, samples, scoreChoice, emaChoice, margin, tail,
            Compare(_guarded, s => s.Guarded), Compare(_mixed, s => s.Mixed));
    }
}
