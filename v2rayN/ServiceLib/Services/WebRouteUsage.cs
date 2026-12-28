namespace ServiceLib.Services;

// The selector is authoritative. Never serialize profiles, core messages or target names.
public sealed class WebRouteUsage(AutoE2ePlan plan, string path, Action<string> report, TimeProvider? clock = null)
{
    public const string FileName = "e2e-usage.jsonl";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly string _session = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, ProfileItem> _fronts = plan.Fronts.ToDictionary(plan.Tag);
    private string? _active;
    private DateTimeOffset _since;
    private long _start;
    private long _lastWrite;
    private bool _warned;

    public string Session => _session;

    internal object? Describe(string? tag)
    {
        if (tag == null || !_fronts.TryGetValue(tag, out var front))
        {
            return null;
        }
        var source = plan.Sources.GetValueOrDefault(front.IndexId) ?? WebRouteSource.Unknown;
        return new { Tag = tag, Node = front.Remarks, source.Subscription, source.PolicyGroup, source.Monthly };
    }

    public void Observe(string? tag, string reason = "External", WebFailureEvidence evidence = default,
        int cooldownMinutes = 0, WebRouteDecision? decision = null)
    {
        var tick = _clock.GetTimestamp();
        var now = _clock.GetLocalNow();
        var checkpoint = tag == _active;
        if (checkpoint && (tag == null || _clock.GetElapsedTime(_lastWrite, tick).TotalSeconds < 60))
        {
            return;
        }
        var evt = checkpoint ? "Checkpoint" : tag == null ? "Stop" : _active == null ? "Start" : "Switch";
        var entry = new
        {
            Session = _session,
            Event = evt,
            At = now,
            Since = _active == null ? now : _since,
            DurationMs = _active == null ? 0L : (long)_clock.GetElapsedTime(_start, tick).TotalMilliseconds,
            From = Describe(_active),
            To = Describe(tag),
            Exit = plan.Exit.Remarks,
            Reason = checkpoint ? "Observed" : _active == null ? "Initial" : reason,
            evidence.Errors,
            evidence.Targets,
            CooldownMinutes = cooldownMinutes,
            PreviousMs = decision?.Current.Timing.Success == true ? decision.Current.Timing.Cost : (double?)null,
            SelectedMs = decision?.Selected.Timing.Cost,
            PreviousTimedOut = decision?.Current.Timing.TimedOut,
            PreviousRetried = decision?.Current.Timing.Retried,
            PreviousProxyStatus = decision?.Current.Timing.ProxyStatus,
            PreviousHttpStatus = decision?.Current.Timing.HttpStatus,
            MonthlyBonusMs = decision?.MonthlyBonusMs,
            RequiredMs = decision?.Margin?.RequiredMs,
            Wins = decision?.Wins,
            Fast = decision?.Fast
        };
        if (!checkpoint)
        {
            _active = tag;
            _since = now;
            _start = tick;
        }
        _lastWrite = tick;
        try
        {
            File.AppendAllText(path, JsonSerializer.Serialize(entry) + "\n");
            _warned = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_warned)
            {
                report(AutoE2ePlan.Text("UsageFailed"));
                _warned = true;
            }
        }
    }
}
