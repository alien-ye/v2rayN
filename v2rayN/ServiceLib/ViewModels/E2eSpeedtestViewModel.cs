namespace ServiceLib.ViewModels;

public record E2eRow(string Front, string Core, string Delay, string Speed);

public partial class E2eSpeedtestViewModel(List<string> frontIds) : MyReactiveObject
{
    private CancellationTokenSource? _run;
    private string? _exitId;

    private static string Text(string key) => ResUI.ResourceManager.GetString(key, ResUI.Culture)!;

    public static string MenuTitle => Text("E2eMenu");
    public static string ChooseExit => Text("E2eExit");
    public static string Start => Text("E2eStart");
    public string Hint => string.Format(Text("E2eHint"), frontIds.Count, E2eSpeedtestService.ProbeLimit,
        E2eSpeedtestService.DownloadLimit, E2eSpeedtestService.SampleBytes / 1024 / 1024);

    [Reactive]
    public partial bool Busy { get; set; }

    [Reactive]
    public partial string ExitLabel { get; set; }

    [Reactive]
    public partial string Status { get; set; }

    [Reactive]
    public partial List<E2eRow> Results { get; set; } = [];

    public async Task PickExitAsync()
    {
        var picker = new ProfilesSelectViewModel();
        picker.SetConfigTypeFilter(Enum.GetValues<EConfigType>().Where(t => t.IsComplexType()), exclude: true);
        if (await AppManager.Instance.WindowDialog.ShowDialogAsync(picker)
            && await picker.GetProfileItem() is { } exit && !exit.IsComplex())
        {
            _exitId = exit.IndexId;
            ExitLabel = exit.GetSummary();
            Results = [];
            Status = "";
        }
    }

    public void Stop() => _run?.Cancel();

    public async Task RunAsync()
    {
        if (Busy || _exitId == null)
        {
            Status = ChooseExit;
            return;
        }

        using var run = new CancellationTokenSource();
        _run = run;
        Busy = true;
        Results = [];
        try
        {
            var results = await E2eSpeedtestService.RunAsync(frontIds, _exitId, msg => Status = msg, run.Token);
            Results = results.Select(r => new E2eRow(r.Route.Front.GetSummary(), r.Route.Core.ToString(),
                r.Delay > 0 ? r.Delay.ToString() : ResUI.OperationFailed,
                r.Download switch
                {
                    null => "—",
                    > 0 => r.Download.Value.ToString("0.00"),
                    _ => ResUI.OperationFailed
                })).ToList();
            Status = results.Count == 0 ? Text("E2eEmpty")
                : results[0].Download > 0 ? string.Format(Text("E2eBest"), Results[0].Front)
                : Text("E2eNoSpeed");
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            Status = ResUI.SpeedtestingStop;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(nameof(E2eSpeedtestViewModel), ex);
            Status = ResUI.OperationFailed;
        }
        finally
        {
            _run = null;
            Busy = false;
        }
    }
}
