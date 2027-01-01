using ServiceLib.Services;

namespace v2rayN.Desktop.Views;

public partial class E2ePoolsWindow
{
    private WebRouteSettings _loaded = new();
    private readonly Dictionary<string, TextBox> _fields = new();

    private void InitializeTuning()
    {
        expTuning.Header = AutoE2ePlan.Text("Tuning");
        btnApply.Content = AutoE2ePlan.Text("Apply");
        btnDefaults.Content = AutoE2ePlan.Text("Defaults");
        btnForty.Content = AutoE2ePlan.Text("Forty");
        string[] keys = ["MinimumMs", "MaximumMs", "GainPercent", "JitterFactor", "HoldMinutes", "RequiredWins",
            "ConfirmSeconds", "IntervalMinutes", "TimeoutSeconds", "DegradedPercent", "SamplePenaltyMs", "ReserveJitterMs", "StaleMinutes", "MonthlyBonusMs"];
        foreach (var key in keys)
        {
            var input = new TextBox();
            _fields.Add(key, input);
            var label = new TextBlock { Text = AutoE2ePlan.Text(key), FontSize = 12 };
            Avalonia.Automation.AutomationProperties.SetLabeledBy(input, label);
            tuningFields.Children.Add(new StackPanel
            {
                Width = 164,
                Margin = new Thickness(0, 0, 10, 6),
                Children = { label, input }
            });
            input.TextChanged += (_, _) =>
            {
                txtStatus.Text = "";
                Preview();
            };
        }
        _loaded = CoreManager.Instance.E2eSettings;
        LoadFields(_loaded);
        btnDefaults.Click += (_, _) => LoadFields(new());
        btnForty.Click += (_, _) =>
        {
            var preset = WebRouteSettings.FortyMs;
            _fields["MinimumMs"].Text = preset.MinimumMs.ToString();
            _fields["MaximumMs"].Text = preset.MaximumMs.ToString();
            _fields["GainPercent"].Text = preset.GainPercent.ToString();
        };
        btnApply.Click += async (_, _) =>
        {
            var settings = ReadFields();
            if (!settings.IsValid)
            {
                return;
            }
            expTuning.IsEnabled = false;
            try
            {
                txtStatus.Text = await CoreManager.Instance.ApplyE2eSettingsAsync(settings)
                    ? AutoE2ePlan.Text("Applied") : ResUI.OperationFailed;
            }
            finally
            {
                expTuning.IsEnabled = true;
            }
        };
    }

    private void RefreshSettings()
    {
        var current = CoreManager.Instance.E2eSettings;
        if (current != _loaded)
        {
            if (ReadFields() == _loaded)
            {
                LoadFields(current);
            }
            else if (ReadFields() != current)
            {
                txtStatus.Text = AutoE2ePlan.Text("FileEdited");
            }
            _loaded = current;
        }
    }

    private void LoadFields(WebRouteSettings value)
    {
        _fields["MonthlyBonusMs"].Text = value.MonthlyBonusMs.ToString();
        _fields["MinimumMs"].Text = value.MinimumMs.ToString();
        _fields["MaximumMs"].Text = value.MaximumMs.ToString();
        _fields["GainPercent"].Text = value.GainPercent.ToString();
        _fields["JitterFactor"].Text = value.JitterFactor.ToString(CultureInfo.CurrentCulture);
        _fields["HoldMinutes"].Text = value.HoldMinutes.ToString();
        _fields["RequiredWins"].Text = value.RequiredWins.ToString();
        _fields["ConfirmSeconds"].Text = value.ConfirmSeconds.ToString();
        _fields["IntervalMinutes"].Text = value.IntervalMinutes.ToString();
        _fields["TimeoutSeconds"].Text = value.TimeoutSeconds.ToString();
        _fields["DegradedPercent"].Text = value.DegradedPercent.ToString();
        _fields["SamplePenaltyMs"].Text = value.SamplePenaltyMs.ToString();
        _fields["ReserveJitterMs"].Text = value.ReserveJitterMs.ToString();
        _fields["StaleMinutes"].Text = value.StaleMinutes.ToString();
    }

    private WebRouteSettings ReadFields()
    {
        int Number(string key) => int.TryParse(_fields[key].Text, out var value) ? value : -1;
        return new()
        {
            Health = CoreManager.Instance.E2eSettings.Health,
            Shadow = CoreManager.Instance.E2eSettings.Shadow,
            Scoring = CoreManager.Instance.E2eSettings.Scoring,
            TrafficStall = CoreManager.Instance.E2eSettings.TrafficStall,
            Journal = CoreManager.Instance.E2eSettings.Journal,
            AdaptivePeak = CoreManager.Instance.E2eSettings.AdaptivePeak,
            Shortlist = CoreManager.Instance.E2eSettings.Shortlist,
            CircuitBreaker = CoreManager.Instance.E2eSettings.CircuitBreaker,
            MonthlyBonusMs = Number("MonthlyBonusMs"),
            MinimumMs = Number("MinimumMs"),
            MaximumMs = Number("MaximumMs"),
            GainPercent = Number("GainPercent"),
            JitterFactor = double.TryParse(_fields["JitterFactor"].Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var factor) ? factor : -1,
            HoldMinutes = Number("HoldMinutes"),
            RequiredWins = Number("RequiredWins"),
            ConfirmSeconds = Number("ConfirmSeconds"),
            IntervalMinutes = Number("IntervalMinutes"),
            TimeoutSeconds = Number("TimeoutSeconds"),
            DegradedPercent = Number("DegradedPercent"),
            SamplePenaltyMs = Number("SamplePenaltyMs"),
            ReserveJitterMs = Number("ReserveJitterMs"),
            StaleMinutes = Number("StaleMinutes")
        };
    }

    private void Preview()
    {
        var settings = ReadFields();
        btnApply.IsEnabled = settings.IsValid;
        if (!settings.IsValid || _snapshot?.Comparison is not { } comparison)
        {
            txtPreview.Text = AutoE2ePlan.Text(settings.IsValid ? "NoPreview" : "InvalidSettings");
            return;
        }
        var margin = WebSwitchMargin.For(settings, comparison.CurrentMs);
        var verdict = comparison.Clears(margin, settings.JitterFactor) ? "Pass"
            : comparison.PrefersMonthly(settings) ? "MonthlyPreview" : "Miss";
        txtPreview.Text = string.Format(AutoE2ePlan.Text("Preview"), comparison.AdjustedGain(settings.JitterFactor),
            comparison.LiveGain, margin.RequiredMs, AutoE2ePlan.Text(verdict));
    }
}
