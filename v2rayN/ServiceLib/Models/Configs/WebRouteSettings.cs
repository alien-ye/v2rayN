namespace ServiceLib.Models.Configs;

public sealed record WebCircuitSettings
{
    public bool Enabled { get; init; } = true;
    public int BurstSeconds { get; init; } = 15;
    public int BurstErrors { get; init; } = 3;
    public int RecheckSeconds { get; init; } = 60;
    public int WindowSeconds { get; init; } = 60;
    public int Errors { get; init; } = 5;
    public int DistinctTargets { get; init; } = 3;
    public int SharedGuardSeconds { get; init; } = 120;
    public int CooldownMinutes { get; init; } = 15;
    public int MaxCooldownMinutes { get; init; } = 2880;

    [JsonIgnore]
    public bool IsValid => BurstSeconds is >= 1 and <= 300 && BurstErrors is >= 2 and <= 100
        && RecheckSeconds is >= 5 and <= 600 && WindowSeconds is >= 5 and <= 600
        && Errors is >= 2 and <= 500 && DistinctTargets >= 2 && DistinctTargets <= Errors
        && SharedGuardSeconds is >= 10 and <= 3600 && CooldownMinutes is >= 1 and <= 2880
        && MaxCooldownMinutes >= CooldownMinutes && MaxCooldownMinutes <= 2880;
}

public sealed record WebShortlistSettings
{
    public bool Enabled { get; init; } = true;
    public int NormalSize { get; init; } = 11;
    public int PeakSize { get; init; } = 8;
    public int PeakStartHour { get; init; } = 18;
    public int PeakEndHour { get; init; } = 24;
    public int RotationSlots { get; init; } = 4;
    public int CoverageMinutes { get; init; } = 60;
    public int RefreshSeconds { get; init; } = 30;
    public int RequestsPerProbe { get; init; } = 3;
    public int RotationMinutes { get; init; } = 30;
    public int MinSuccesses { get; init; } = 3;
    public int ReliabilityPercent { get; init; } = 80;

    public bool IsPeak(int hour) => hour >= PeakStartHour && hour < PeakEndHour;

    [JsonIgnore]
    public bool IsValid => NormalSize is >= 2 and <= 100 && PeakSize is >= 2 and <= 100
        && PeakStartHour >= 0 && PeakEndHour <= 24 && PeakStartHour < PeakEndHour
        && PeakStartHour % 3 == 0 && PeakEndHour % 3 == 0
        && RotationSlots is >= 1 and <= 4 && RotationMinutes is >= 5 and <= 1440
        && CoverageMinutes is >= 0 and <= 1440 && RefreshSeconds is 0 or >= 15 and <= 300
        && RequestsPerProbe is 2 or 3 or 4
        && MinSuccesses is >= 2 and <= 5 && ReliabilityPercent is >= 50 and <= 100;
}

public sealed record WebAdaptiveSettings
{
    public bool Enabled { get; init; } = true;
    public int LatencyIncreasePercent { get; init; } = 30;
    public int FailureRatePercent { get; init; } = 25;
    public double JitterMultiplier { get; init; } = 1.5;
    public int EnterConfirmRounds { get; init; } = 2;
    public int ExitConfirmRounds { get; init; } = 3;
    public int EvidenceTimeoutMinutes { get; init; } = 10;
    public int PeakCoverageMinutes { get; init; } = 30;
    public int ResumeRefreshMinutes { get; init; } = 30;
    public int StartupRefreshMinutes { get; init; } = 60;
    public bool RefreshOnNetworkChange { get; init; } = true;

    [JsonIgnore]
    public bool IsValid => LatencyIncreasePercent is >= 5 and <= 300 && FailureRatePercent is >= 5 and <= 100
        && JitterMultiplier is >= 1.1 and <= 10 && EnterConfirmRounds is >= 1 and <= 10
        && ExitConfirmRounds is >= 1 and <= 10
        && EvidenceTimeoutMinutes is >= 1 and <= 1440 && PeakCoverageMinutes is >= 1 and <= 1440
        && ResumeRefreshMinutes is >= 1 and <= 1440 && StartupRefreshMinutes is >= 1 and <= 1440;
}

public sealed record WebJournalSettings
{
    public bool Rounds { get; init; } = true;
    public bool Domains { get; init; }
    public int SampleSeconds { get; init; } = 3;
    public int RetentionDays { get; init; } = 14;
}

public sealed record WebStallSettings
{
    public bool Enabled { get; init; } = true;
    public int WindowSeconds { get; init; } = 30;
    public int MinConnections { get; init; } = 15;
    public int MinDomains { get; init; } = 5;
    public int RecheckSeconds { get; init; } = 60;

    [JsonIgnore]
    public bool IsValid => WindowSeconds is >= 10 and <= 300 && MinConnections is >= 2 and <= 10000
        && MinDomains is >= 2 and <= 100 && RecheckSeconds is >= 10 and <= 3600;
}

public sealed record WebHealthSettings
{
    public bool PreserveDegradation { get; init; } = true;
    public int ElevatedMs { get; init; } = 400;
    public int MinimumSamples { get; init; } = 4;
    public int FailurePercent { get; init; } = 50;
    public int MinimumProviders { get; init; } = 2;
    public int ConfirmRounds { get; init; } = 2;
    public int MaxGapSeconds { get; init; } = 120;
    public bool VerifyOnAlert { get; init; } = true;

    [JsonIgnore]
    public bool IsValid => ElevatedMs is >= 50 and <= 10000 && MinimumSamples is >= 3 and <= 9
        && FailurePercent is >= 10 and <= 100 && MinimumProviders is >= 2 and <= 9
        && ConfirmRounds is >= 1 and <= 10 && MaxGapSeconds is >= 5 and <= 3600;
}

public sealed record WebShadowSettings
{
    public bool BaselineEnabled { get; init; } = true;
    public bool TailEnabled { get; init; } = true;
    public bool EmaEnabled { get; init; } = true;
    public int EmaHalfLifeSeconds { get; init; } = 180;
    public int HistoryDays { get; init; } = 7;
    public int BucketMinutes { get; init; } = 30;
    public int MinimumSamples { get; init; } = 8;
    public int MinimumBuckets { get; init; } = 3;
    public int JitterPercent { get; init; } = 25;
    public int ExcessPercent { get; init; } = 35;
    public int BlendPercent { get; init; } = 50;
    public int TailFloorMs { get; init; } = 400;
    public double TailMultiplier { get; init; } = 1.5;
    public int TailWindow { get; init; } = 5;
    public int TailHits { get; init; } = 2;
    public int TailGapSeconds { get; init; } = 600;

    [JsonIgnore]
    public bool IsValid => EmaHalfLifeSeconds is >= 1 and <= 3600 && HistoryDays is >= 1 and <= 30
        && BucketMinutes is >= 1 and <= 180 && MinimumSamples is >= 1 and <= 1000 && MinimumBuckets is >= 1 and <= 500
        && JitterPercent is >= 1 and <= 200 && ExcessPercent is >= 1 and <= 300 && BlendPercent is >= 0 and <= 100
        && TailFloorMs is >= 50 and <= 10000 && TailMultiplier is >= 1 and <= 10
        && TailWindow is >= 1 and <= 50 && TailHits >= 1 && TailHits <= TailWindow && TailGapSeconds is >= 5 and <= 3600;
}

public sealed record WebScoringSettings
{
    public bool Enabled { get; init; }
    public int FirstWeightPercent { get; init; } = 10;
    public int ColdCapFloorMs { get; init; } = 1200;
    public double ColdCapMultiplier { get; init; } = 4.5;
    public bool RobustWarm { get; init; }
    public int ColdSpikeMs { get; init; } = 1500;

    [JsonIgnore]
    public bool IsValid => FirstWeightPercent is >= 0 and <= 50
        && ColdCapFloorMs is >= 200 and <= 10000
        && ColdCapMultiplier is >= 1.5 and <= 20
        && ColdSpikeMs is >= 300 and <= 10000;
}

[Serializable]
public sealed record WebRouteSettings
{
    public WebScoringSettings Scoring { get; init; } = new();
    public WebHealthSettings Health { get; init; } = new();
    public WebShadowSettings Shadow { get; init; } = new();

    public WebStallSettings TrafficStall { get; init; } = new();

    // Sampler and shadow tuning must not reset the live scoring policy.
    public WebRouteSettings Live() => this with { Shadow = new(), TrafficStall = new(), Scoring = new() };

    public WebJournalSettings Journal { get; init; } = new();
    public WebAdaptiveSettings AdaptivePeak { get; init; } = new();
    public WebShortlistSettings Shortlist { get; init; } = new();
    public WebCircuitSettings CircuitBreaker { get; init; } = new();
    public int MonthlyBonusMs { get; init; } = 5;
    public int MinimumMs { get; init; } = 15;
    public int MaximumMs { get; init; } = 80;
    public int StaleMinutes { get; init; } = 30;
    public int ReserveJitterMs { get; init; } = 100;
    public int SamplePenaltyMs { get; init; } = 50;
    public int TimeoutSeconds { get; init; } = 5;
    public int DegradedPercent { get; init; } = 50;
    public int GainPercent { get; init; } = 15;
    public double JitterFactor { get; init; } = 1.0;
    public int HoldMinutes { get; init; } = 15;
    public int RequiredWins { get; init; } = 2;
    public int ConfirmSeconds { get; init; } = 10;
    public int IntervalMinutes { get; init; } = 5;

    [JsonIgnore]
    public bool IsValid => Scoring is { IsValid: true } && TrafficStall is { IsValid: true } && Health is { IsValid: true } && Shadow is { IsValid: true }
        && Journal is { SampleSeconds: >= 1 and <= 60, RetentionDays: >= 1 and <= 90 }
        && AdaptivePeak is { IsValid: true } && Shortlist is { IsValid: true }
        && CircuitBreaker is { IsValid: true } && MonthlyBonusMs is >= 0 and <= 15
        && MinimumMs is >= 1 and <= 1000 && MaximumMs >= MinimumMs && MaximumMs <= 1000
        && StaleMinutes is >= 5 and <= 180 && ReserveJitterMs is >= 10 and <= 500
        && SamplePenaltyMs is >= 0 and <= 200 && TimeoutSeconds is >= 2 and <= 10
        && DegradedPercent is >= 20 and <= 200 && GainPercent is >= 0 and <= 50
        && JitterFactor is >= 0 and <= 5 && HoldMinutes is >= 0 and <= 120
        && RequiredWins is >= 2 and <= 5 && ConfirmSeconds is >= 3 and <= 120
        && IntervalMinutes is >= 1 and <= 60;

    public static WebRouteSettings Validated(WebRouteSettings? value) => value is { IsValid: true } ? value : new();

    public static WebRouteSettings FortyMs => new() { MinimumMs = 40, MaximumMs = 40, GainPercent = 0 };
}
