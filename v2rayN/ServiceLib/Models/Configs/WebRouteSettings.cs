namespace ServiceLib.Models.Configs;

[Serializable]
public sealed record WebRouteSettings
{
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
    public bool IsValid => MonthlyBonusMs is >= 0 and <= 15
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
