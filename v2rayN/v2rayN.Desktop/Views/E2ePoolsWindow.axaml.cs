using ServiceLib.Services;

namespace v2rayN.Desktop.Views;

public partial class E2ePoolsWindow : Window
{
    private WebRoutePools? _snapshot;

    public E2ePoolsWindow()
    {
        InitializeComponent();
        InitializeTuning();
        Title = AutoE2ePlan.Text("PoolTitle");
        txtFilter.PlaceholderText = AutoE2ePlan.Text("PoolFilter");
        txtHelp.Text = AutoE2ePlan.Text("PoolHelp");
        string[] headers = ["Rank", "Group", "Front", "Estimate", "Jitter", "Reliability", "Samples", "Last", "Retry"];
        for (var i = 0; i < headers.Length; i++)
        {
            gridNodes.Columns[i].Header = AutoE2ePlan.Text("Column" + headers[i]);
        }
        txtFilter.TextChanged += (_, _) => FilterRows();
        RefreshPools();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            RefreshSettings();
            if (!ReferenceEquals(_snapshot, CoreManager.Instance.E2ePools))
            {
                RefreshPools();
            }
        };
        Opened += (_, _) => timer.Start();
        Closed += (_, _) => timer.Stop();
    }

    private void RefreshPools()
    {
        _snapshot = CoreManager.Instance.E2ePools;
        txtProgress.Text = _snapshot == null ? AutoE2ePlan.Text("PoolEmpty")
            : $"{_snapshot.Title} · {_snapshot.Progress} · {DateTimeOffset.FromUnixTimeSeconds(_snapshot.Updated).ToLocalTime():HH:mm:ss}";
        txtSummary.Text = _snapshot?.Summary ?? "";
        var active = _snapshot?.Rows.FirstOrDefault(r => r.Kind == WebPool.Active);
        txtDetail.Text = active == null ? "" : $"{AutoE2ePlan.Text("PoolActive")} · {active.Name}";
        Preview();
        FilterRows();
    }

    private void FilterRows()
    {
        var filter = txtFilter.Text?.Trim() ?? "";
        gridNodes.ItemsSource = _snapshot?.Rows.Where(r => r.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || r.Pool.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}
