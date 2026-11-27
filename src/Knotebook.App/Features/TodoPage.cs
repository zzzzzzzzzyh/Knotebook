using System.Globalization;
using Knotebook.Application;
using Knotebook.Core;

namespace Knotebook.App.Features;

public sealed class TodoPage : ContentPage
{
    private readonly ITodoUseCases _todos;
    private readonly AppSync _sync;
    private readonly Picker _filter = new() { ItemsSource = new[] { "待办事项", "长期任务", "归档" } };
    private readonly VerticalStackLayout _rows = new() { Spacing = 8 };
    private readonly Label _status = new();
    private readonly Button _add = new() { Text = "新增" };
    private IReadOnlyList<TodoRow> _data = [];
    private bool _busy;

    public TodoPage(ITodoUseCases todos, AppSync sync)
    {
        _todos = todos;
        _sync = sync;
        Title = "备忘录";
        _filter.SelectedIndex = 0;
        _filter.SelectedIndexChanged += (_, _) => Render();
        _add.Clicked += async (_, _) => await EditAsync(null);
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = 20, Spacing = 12,
                Children = { new Label { Text = "备忘录", FontSize = 26 }, _filter, _add, _status, _rows }
            }
        };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _sync.DataChanged -= OnDataChanged;
        _sync.DataChanged += OnDataChanged;
        await RunAsync(null);
    }

    protected override void OnDisappearing()
    {
        _sync.DataChanged -= OnDataChanged;
        base.OnDisappearing();
    }

    private async void OnDataChanged(object? sender, EventArgs args) => await RunAsync(null);

    private async Task EditAsync(TodoRow? row)
    {
        if (_busy)
            return;
        _busy = true;
        try
        {
            var kind = row?.Item.Kind ?? (_filter.SelectedIndex == 1 ? TodoKind.LongTerm : TodoKind.Action);
            var title = await DisplayPromptAsync(row is null ? "新增任务" : "编辑任务", "任务名称",
                initialValue: row?.Item.Title ?? "");
            if (string.IsNullOrWhiteSpace(title))
                return;
            DateOnly? date = null;
            if (kind == TodoKind.LongTerm)
            {
                var rawDate = await DisplayPromptAsync("截止日期", "输入 yyyy-MM-dd，留空表示不限。",
                    initialValue: row?.Item.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "");
                if (rawDate is null)
                    return;
                if (!string.IsNullOrWhiteSpace(rawDate))
                {
                    if (!DateOnly.TryParseExact(rawDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var parsed))
                    {
                        _status.Text = "日期格式有误，任务未保存。";
                        return;
                    }
                    date = parsed;
                }
            }
            await Task.Run(() =>
            {
                if (row is null)
                    _todos.Create(kind, title, date);
                else
                    _todos.Edit(row.Item.Id, row.RevisionId, title, date);
            });
            _sync.QueueLocalChanges();
            await ReloadAsync();
        }
        catch (Exception ex) { _status.Text = UiErrors.Describe(ex); }
        finally { _busy = false; }
    }

    private async Task RunAsync(Action? action)
    {
        if (_busy)
            return;
        _busy = true;
        try
        {
            if (action is not null)
            {
                await Task.Run(action);
                _sync.QueueLocalChanges();
            }
            await ReloadAsync();
        }
        catch (Exception ex) { _status.Text = UiErrors.Describe(ex); }
        finally { _busy = false; }
    }

    private async Task ReloadAsync()
    {
        _data = await Task.Run(_todos.Read);
        Render();
#if ANDROID
        TodoWidget.RefreshAll(global::Android.App.Application.Context);
#elif WINDOWS
        (IPlatformApplication.Current?.Services.GetService(typeof(DesktopSidebar)) as DesktopSidebar)?.Refresh();
#endif
    }

    private void Render()
    {
        var index = _filter.SelectedIndex;
        _add.IsVisible = index != 2;
        var matches = _data.Where(row => index == 2 ? row.Item.IsArchived :
            !row.Item.IsArchived && row.Item.Kind == (index == 1 ? TodoKind.LongTerm : TodoKind.Action))
            .OrderBy(row => row.Item.DueDate is null).ThenBy(row => row.Item.DueDate).ToArray();
        _rows.Clear();
        _status.Text = matches.Length == 0 ? "这个列表暂时是空的" : $"共 {matches.Length} 条";
        foreach (var row in matches)
        {
            var item = row.Item;
            var toggle = new Button { Text = item.IsArchived ? "恢复" : "完成" };
            toggle.Clicked += async (_, _) => await RunAsync(() =>
                _todos.SetCompleted(item.Id, row.RevisionId, !item.IsArchived));
            var edit = new Button { Text = "编辑", IsVisible = !item.IsArchived };
            edit.Clicked += async (_, _) => await EditAsync(row);
            var text = new Label
            {
                VerticalOptions = LayoutOptions.Center,
                Text = item.DueDate is DateOnly date ? $"{item.Title} · 截止 {date:yyyy-MM-dd}" : item.Title
            };
            var line = new Grid
            {
                ColumnSpacing = 8,
                ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto), new(GridLength.Auto) }
            };
            line.Add(text, 0);
            line.Add(edit, 1);
            line.Add(toggle, 2);
            _rows.Add(line);
        }
    }
}
