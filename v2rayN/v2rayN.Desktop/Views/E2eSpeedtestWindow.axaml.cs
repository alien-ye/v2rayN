using v2rayN.Desktop.Base;

namespace v2rayN.Desktop.Views;

public partial class E2eSpeedtestWindow : WindowBase<E2eSpeedtestViewModel>
{
    public E2eSpeedtestWindow()
    {
        InitializeComponent();
        btnExit.Click += async (_, _) => await ViewModel!.PickExitAsync();
        btnRun.Click += async (_, _) => await ViewModel!.RunAsync();
        btnCancel.Click += (_, _) => ViewModel?.Stop();
        Closed += (_, _) => ViewModel?.Stop();
    }
}
