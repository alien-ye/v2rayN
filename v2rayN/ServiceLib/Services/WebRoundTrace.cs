namespace ServiceLib.Services;

public sealed class WebRoundTrace(AutoE2ePlan plan, WebRouteUsage usage, WebProbeJournal journal,
    WebRouteSettings options, DateTimeOffset at, string before, WebAdaptivePeak detector,
    List<E2eRoute> selected, WebShortlist? shortlist) : IDisposable
{
    private readonly string _state = detector.State.ToString();
    private readonly ConcurrentDictionary<string, List<object>> _attempts = new();
    private readonly List<object> _checks = [];
    public WebHealthEvidence? Health { get; set; }
    public IReadOnlySet<E2eRoute> HealthOnly { get; set; } = new HashSet<E2eRoute>();
    public IReadOnlySet<E2eRoute> KnownBeforeProbe { get; set; } = new HashSet<E2eRoute>();
    public IReadOnlySet<E2eRoute> CanVote { get; set; } = new HashSet<E2eRoute>();
    public object? Shadow { get; set; }
    public List<string> Verification { get; set; } = [];
    public string Outcome { get; set; } = "Interrupted";
    public List<E2eResult> Results { get; set; } = [];
    public string? After { get; set; }
    public WebRouteDecision? Decision { get; set; }
    public WebPageResult? Page { get; set; }
    public WebStallEvidence? TrafficStall { get; set; }
    public WebFailureEvidence Business { get; set; }
    public CrossCheckResult CrossCheck { get; set; }
    public int CooldownMinutes { get; set; }
    public WebShortlist? Updated { get; set; }

    private string Tag(E2eRoute route) => plan.Tag(route.Front);

    public void Attempt(E2eRoute route, WebTiming timing, List<object> requests) =>
        _attempts.GetOrAdd(Tag(route), _ => []).Add(new { Timing = timing, Requests = requests });

    public void Check(E2eRoute route, CrossCheckProbe result) =>
        _checks.Add(new { Tag = Tag(route), Result = result.ToString() });

    private object Sample(E2eRoute route)
    {
        var tag = Tag(route);
        var result = Results.FirstOrDefault(r => r.Route == route);
        var h = route.History;
        return new
        {
            Route = usage.Describe(tag),
            Provider = WebShadowHistory.Provider(route),
            Reference = detector.Reference(route),
            KnownBeforeProbe = KnownBeforeProbe.Contains(route),
            CanVote = CanVote.Contains(route),
            Attempts = _attempts.GetValueOrDefault(tag),
            Timing = result?.Timing,
            Scoring = HealthOnly.Contains(route) ? null : result?.Timing.CompareScoring(options.Scoring),
            Score = !HealthOnly.Contains(route) && result != null && double.IsFinite(result.Cost) ? result.Cost : (double?)null,
            h.TypicalMs,
            h.JitterMs,
            h.Samples,
            h.Strikes,
            h.Reliability,
            route.RetryAt
        };
    }

    public void Dispose()
    {
        if (!options.Journal.Rounds)
        {
            return;
        }
        var d = Decision;
        var p = Page;
        journal.Append(false, at, options.Journal, new
        {
            Version = 1,
            usage.Session,
            At = at,
            End = DateTimeOffset.Now,
            Outcome,
            Settings = options,
            Catalog = journal.CatalogDate == at.Date ? null : plan.Fronts.Select(f => usage.Describe(plan.Tag(f))),
            Exit = plan.Exit.Remarks,
            Before = before,
            After,
            InitialState = _state,
            Shortlist = shortlist?.Members.Select(Tag),
            Updated = Updated?.Members.Select(Tag),
            Samples = selected.Where(r => !HealthOnly.Contains(r)).Select(Sample),
            HealthChecks = selected.Where(HealthOnly.Contains).Select(Sample),
            Evidence = Outcome == "Complete" && detector.Enabled ? detector.Evidence() : null,
            Health,
            Verification,
            Shadow,
            TrafficStall,
            Business,
            CooldownMinutes,
            Checks = _checks,
            CrossCheck = CrossCheck.ToString(),
            Decision = d == null ? null : new
            {
                Reason = p?.Switch == true ? "PageComparison" : d.MonthlyBonusMs > 0 ? "MonthlyPreference" : d.Reason.ToString(),
                Proposed = Tag(d.Selected.Route),
                Ranked = d.Ranked.Select(r => Tag(r.Route)),
                d.Margin,
                d.HoldSeconds,
                d.Wins,
                d.RequiredWins,
                d.Fast,
                d.MonthlyBonusMs
            },
            Page = p == null ? null : new
            {
                Tag = Tag(p.Candidate.Route),
                p.CurrentMs,
                p.CandidateMs,
                p.Samples,
                Verdict = p.Verdict.ToString()
            }
        });
        journal.CatalogDate = at.Date;
    }
}
