using System.Runtime.InteropServices;
using Knotebook.Application;
using Knotebook.Core;
using Microsoft.UI.Windowing;
using Microsoft.Win32;
using Windows.Graphics;

namespace Knotebook.App;

public sealed class DesktopSidebar(ITodoUseCases todos, AppSync sync)
{
    private Window? _main;
    private Window? _sidebar;
    private bool _quitting;
    private bool _expanded;
    private readonly SidebarPage _page = new(todos, sync);

    public void Attach(Window main)
    {
        if (_main is not null)
            return;
        _main = main;
        main.Created += (_, _) =>
        {
            var native = Native(main);
            if (native is null)
                return;
            native.Closing += (_, e) =>
            {
                if (_quitting)
                    return;
                e.Cancel = true;
                native.Hide();
            };
            _sidebar = new Window(_page) { Title = "Knotebook 待办" };
            _page.Toggle += (_, _) => { _expanded = !_expanded; Position(); };
            _page.OpenMain += (_, _) =>
            {
                native.Show();
                if (main.Handler?.PlatformView is Microsoft.UI.Xaml.Window window)
                    window.Activate();
            };
            _page.Exit += (_, _) =>
            {
                _quitting = true;
                var app = Microsoft.Maui.Controls.Application.Current;
                if (_sidebar is not null)
                    app?.CloseWindow(_sidebar);
                app?.CloseWindow(main);
            };
            _sidebar.Created += (_, _) =>
            {
                if (Native(_sidebar) is { } edge)
                {
                    edge.IsShownInSwitchers = false;
                    if (edge.Presenter is OverlappedPresenter presenter)
                    {
                        presenter.SetBorderAndTitleBar(false, false);
                        presenter.IsResizable = false;
                        presenter.IsAlwaysOnTop = true;
                    }
                    Position();
                }
            };
            Microsoft.Maui.Controls.Application.Current?.OpenWindow(_sidebar);
            if (Environment.GetCommandLineArgs().Contains("--sidebar", StringComparer.Ordinal))
                main.Dispatcher.Dispatch(() => native.Hide());
        };
    }

    public void Refresh() => _page.Refresh();

    private void Position()
    {
        if (Native(_sidebar) is not { } edge || _sidebar?.Handler?.PlatformView is not Microsoft.UI.Xaml.Window window)
            return;
        var display = DisplayArea.GetFromWindowId(edge.Id, DisplayAreaFallback.Primary);
        var work = display.WorkArea;
        var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
        var scale = Math.Max(1, dpi / 96.0);
        var width = (int)((_expanded ? 330 : 46) * scale);
        var height = (int)((_expanded ? 430 : 48) * scale);
        edge.MoveAndResize(new RectInt32(work.X + Math.Max(0, work.Width - width),
            work.Y + Math.Max(0, (work.Height - height) / 3), Math.Min(width, work.Width), Math.Min(height, work.Height)));
        _page.SetExpanded(_expanded);
    }

    private static AppWindow? Native(Window? window) =>
        (window?.Handler?.PlatformView as Microsoft.UI.Xaml.Window)?.AppWindow;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    public static bool StartsWithWindows() =>
        Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run") is { } key &&
        ReadStart(key);

    private static bool ReadStart(RegistryKey key)
    {
        using (key) return key.GetValue("Knotebook") is string;
    }

    public static void SetStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (!enabled)
        {
            key.DeleteValue("Knotebook", throwOnMissingValue: false);
            return;
        }
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位 Knotebook 应用。");
        key.SetValue("Knotebook", $"\"{exe}\" --sidebar", RegistryValueKind.String);
    }

    private sealed class SidebarPage : ContentPage
    {
        private readonly ITodoUseCases _todos;
        private readonly AppSync _sync;
        private readonly VerticalStackLayout _body = new() { Padding = 8, Spacing = 6, IsVisible = false };
        private readonly VerticalStackLayout _rows = new() { Spacing = 4 };
        private readonly Picker _tab = new() { ItemsSource = new[] { "待办事项", "长期任务" }, SelectedIndex = 0 };
        private readonly Label _status = new();
        private readonly Button _toggle = new() { Text = "待办", FontSize = 12, Padding = 0, HeightRequest = 44 };
        public event EventHandler? Toggle;
        public event EventHandler? OpenMain;
        public event EventHandler? Exit;

        public SidebarPage(ITodoUseCases todos, AppSync sync)
        {
            _todos = todos;
            _sync = sync;
            _toggle.Clicked += (_, _) => Toggle?.Invoke(this, EventArgs.Empty);
            _tab.SelectedIndexChanged += (_, _) => Refresh();
            var open = new Button { Text = "打开应用" };
            open.Clicked += (_, _) => OpenMain?.Invoke(this, EventArgs.Empty);
            var refresh = new Button { Text = "同步" };
            refresh.Clicked += async (_, _) => { _status.Text = await _sync.RunAsync(); Refresh(); };
            var exit = new Button { Text = "退出 Knotebook" };
            exit.Clicked += (_, _) => Exit?.Invoke(this, EventArgs.Empty);
            _body.Add(_tab); _body.Add(open); _body.Add(refresh); _body.Add(_status); _body.Add(_rows); _body.Add(exit);
            Content = new ScrollView { Content = new VerticalStackLayout { Children = { _toggle, _body } } };
        }

        public void SetExpanded(bool expanded)
        {
            _toggle.Text = expanded ? "收起" : "待办";
            _body.IsVisible = expanded;
            if (expanded)
                Refresh();
        }

        public void Refresh()
        {
            if (!_body.IsVisible)
                return;
            _rows.Clear();
            try
            {
                var rows = _todos.Read().Where(x => !x.Item.IsArchived &&
                    x.Item.Kind == (_tab.SelectedIndex == 1 ? TodoKind.LongTerm : TodoKind.Action));
                foreach (var todo in rows)
                {
                    var title = todo.Item.DueDate is { } due ? $"{todo.Item.Title} · {due:MM-dd}" : todo.Item.Title;
                    var button = new Button { Text = $"完成 · {title}" };
                    button.Clicked += (_, _) =>
                    {
                        try { _todos.SetCompleted(todo.Item.Id, todo.RevisionId, true); }
                        catch (Exception e) { _status.Text = Features.UiErrors.Describe(e); }
                        Refresh();
                    };
                    _rows.Add(button);
                }
                if (_rows.Count == 0)
                    _rows.Add(new Label { Text = "没有未完成任务" });
            }
            catch (Exception e) { _status.Text = Features.UiErrors.Describe(e); }
        }
    }
}
