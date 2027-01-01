namespace ServiceLib.Services;

public static class WebRouteLog
{
    private static string Text(string key, params object[] args) =>
        string.Format(AutoE2ePlan.Text(key), args);

    private static string Name(ProfileItem node) => node.Remarks.Replace('\r', ' ').Replace('\n', ' ');

    private static string Performance(E2eResult result) => result.Timing.Success
        ? result.Timing.FourthMs > 0
            ? Text("Quad", result.Timing.FirstMs, result.Timing.RepeatMs, result.Timing.ThirdMs,
                result.Timing.FourthMs, result.Timing.WarmMs, result.Cost)
            : result.Timing.ThirdMs > 0
                ? Text("Triple", result.Timing.FirstMs, result.Timing.RepeatMs, result.Timing.ThirdMs, result.Cost)
                : Text("Performance", result.Timing.FirstMs, result.Timing.RepeatMs, result.Cost)
        : ResUI.OperationFailed;

    public static string Format(WebRouteDecision decision, int tested, WebRoutePools pools, WebPageResult? page = null)
    {
        var selected = decision.Selected;
        var current = decision.Current;
        var ranked = decision.Ranked;
        var changed = selected != current;
        var route = $"{Name(selected.Route.Front)} → {Name(selected.Route.Exit)}";
        var lines = new List<string>
        {
            $"{Text(changed ? "AutoSwitch" : "AutoActive")} · {route} · {Performance(selected)}",
            Text("Coverage", tested, pools.Total, ranked.Count) + " · " + pools.Progress,
            pools.Summary
        };

        var poolRank = pools.Rows.FirstOrDefault(r => r.Kind == WebPool.Active)?.Position ?? "—";
        var runnerUp = pools.Rows.FirstOrDefault(r => r.Rank == 2);
        var second = runnerUp == null ? Text("NoSecond")
            : Text("PoolSecond", runnerUp.Name, runnerUp.Score, runnerUp.Jitter);
        lines.Add(Text(pools.Explored < pools.Total ? "Provisional" : "Historical", poolRank, second));

        string Place(int index) => Text("Place", index + 1, Name(ranked[index].Route.Front), Performance(ranked[index]));
        if (ranked.Count > 0)
        {
            var ranking = Place(0) + " · " + (ranked.Count > 1 ? Place(1) : Text("NoSecond"));
            lines.Add(selected.Timing.Success ? Text("Ranking", ranked.IndexOf(selected) + 1, ranking) : ranking);
        }

        var reason = decision.Reason switch
        {
            WebRouteReason.TargetBusy => Text("ReasonTargetBusy", current.Timing.HttpStatus),
            WebRouteReason.Degraded => Text("ReasonDegraded"),
            WebRouteReason.StallCheck => Text("ReasonStallCheck"),
            WebRouteReason.Building => Text("ReasonBuilding"),
            WebRouteReason.Hold => Text("ReasonHold", decision.HoldSeconds),
            WebRouteReason.AllFailed => Text("ReasonAllFailed"),
            WebRouteReason.OnlySuccess => Text("ReasonOnlySuccess"),
            WebRouteReason.Best => Text("ReasonBest"),
            WebRouteReason.BelowMargin => Text("ReasonBelowMargin"),
            WebRouteReason.Pending => Text("ReasonPending", decision.Wins, decision.RequiredWins),
            WebRouteReason.Confirmed => Text("ReasonConfirmed", decision.Wins),
            WebRouteReason.CrossCheckFailover => Text("CrossCheckFailover"),
            WebRouteReason.BusinessFailover => Text("BusinessFailover"),
            WebRouteReason.BusinessUnverified => Text("BusinessUnverified"),
            WebRouteReason.SharedFailure => Text("SharedFailure"),
            WebRouteReason.Failover => Text("ReasonFailover"),
            _ => throw new ArgumentOutOfRangeException(nameof(decision))
        };
        if (decision.MonthlyBonusMs > 0)
        {
            var monthly = ranked[0];
            reason += " · " + Text("MonthlyTie", decision.MonthlyBonusMs, monthly.Cost - current.Cost,
                monthly.Timing.Cost - current.Timing.Cost);
        }
        else if (decision.Margin is { } margin)
        {
            var best = ranked[0];
            reason += " · " + Text("Advantage", current.Cost - best.Cost,
                current.Timing.Cost - best.Timing.Cost, margin.RequiredMs,
                margin.MinimumMs, margin.RelativeMs, margin.MaximumMs, margin.GainPercent);
            if (decision.Fast)
            {
                reason += " · " + Text("FastPath");
            }
        }
        if (page != null)
        {
            var detail = page.Verdict switch
            {
                WebPageVerdict.Failed => Text("PageFailed"),
                WebPageVerdict.Collecting => Text("PageCollecting", page.Samples),
                WebPageVerdict.Inconsistent => Text("PageInconsistent"),
                WebPageVerdict.BelowMargin => Text("PageBelowMargin"),
                WebPageVerdict.Switch => Text("PageSwitch"),
                _ => throw new ArgumentOutOfRangeException(nameof(page))
            };
            var times = page.Verdict == WebPageVerdict.Failed ? ""
                : $" ({Text("BeforeVsCandidate")}) {page.CurrentMs} / {page.CandidateMs} ms";
            lines.Add($"16 KiB · {Name(page.Candidate.Route.Front)}{times}" + (page.Switch ? "" : $" · {detail}"));
            if (page.Switch)
            {
                reason = detail;
            }
        }
        var action = changed ? Text("SwitchedFrom", Name(current.Route.Front)) : Text("Kept");
        lines.Add($"{action} · {reason}");
        return string.Join(Environment.NewLine + "    ", lines);
    }
}
