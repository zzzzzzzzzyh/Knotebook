namespace Knotebook.WidgetProbe;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp() => MauiApp.CreateBuilder().UseMauiApp<ProbeApp>().Build();
}

public sealed class ProbeApp : Application
{
    protected override Window CreateWindow(IActivationState? activationState) => new(new ProbePage());
}

internal sealed class ProbePage : ContentPage
{
    private readonly Label _state = new() { FontSize = 18 };

    public ProbePage()
    {
        var refresh = new Button { Text = "重新读取本机数据" };
        refresh.Clicked += (_, _) => Refresh();
        var pin = new Button { Text = "添加桌面组件" };
        pin.Clicked += async (_, _) =>
        {
            if (!Platforms.Android.ProbeWidget.RequestPin(global::Android.App.Application.Context))
                await DisplayAlertAsync("添加桌面组件", "请在桌面长按空白处，手动添加 Knotebook 待办验证。", "确定");
        };
        var reset = new Button { Text = "重置样例" };
        reset.Clicked += (_, _) =>
        {
            ProbeStore.Reset();
            Platforms.Android.ProbeWidget.RefreshAll(global::Android.App.Application.Context);
            Refresh();
        };
        Content = new VerticalStackLayout
        {
            Padding = 24,
            Spacing = 16,
            Children =
            {
                new Label { Text = "Knotebook 组件验证", FontSize = 26 },
                new Label { Text = "请将小组件添加到桌面。离线勾选后，可在这里查看归档状态。" },
                _state,
                pin,
                refresh,
                reset
            }
        };
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        Refresh();
    }

    private void Refresh()
    {
        var state = ProbeStore.Read();
        _state.Text = $"待办样例：{Status(state.TodoDone)}\n长期任务样例：{Status(state.LongTaskDone)}";
    }

    private static string Status(bool completed) => completed ? "已归档" : "未完成";
}
