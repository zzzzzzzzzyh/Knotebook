using Knotebook.Application;
using Knotebook.Core;

namespace Knotebook.App.Features;

public sealed class TodoReferencePage : ContentPage
{
    private readonly ITodoUseCases _todos;
    private readonly Entry _entry = new() { Placeholder = "输入一条待办" };
    private readonly VerticalStackLayout _rows = new() { Spacing = 8 };
    private readonly Label _status = new();
    private readonly Button _add = new() { Text = "新增" };
    private bool _busy;

    public TodoReferencePage(ITodoUseCases todos)
    {
        _todos = todos;
        Title = "备忘录";
        _add.Clicked += async (_, _) =>
        {
            var title = _entry.Text;
            if (string.IsNullOrWhiteSpace(title))
                return;
            await RunAsync(() => _todos.Create(TodoKind.Action, title), () => _entry.Text = "");
        };
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = 24,
                Spacing = 12,
                Children = { new Label { Text = "本地待办参考", FontSize = 24 }, _entry, _add, _status, _rows }
            }
        };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await RunAsync(null);
    }

    private async Task RunAsync(Action? action, Action? onSaved = null)
    {
        if (_busy)
            return;
        _busy = true;
        _add.IsEnabled = false;
        try
        {
            if (action is not null)
            {
                await Task.Run(action);
                onSaved?.Invoke();
            }
            Refresh(await Task.Run(_todos.Read));
        }
        catch (LocalStateChangedException)
        {
            _status.Text = "数据已变化，请重新操作。";
            try
            {
                Refresh(await Task.Run(_todos.Read));
                _status.Text = "数据已变化，已刷新列表。";
            }
            catch (Exception) { /* Preserve the original status when retrying the read also fails. */ }
        }
        catch (Exception)
        {
            _status.Text = "无法保存或读取本地数据，请重试。";
        }
        finally
        {
            _busy = false;
            _add.IsEnabled = true;
        }
    }

    private void Refresh(IReadOnlyList<TodoRow> rows)
    {
        _rows.Clear();
        _status.Text = rows.Count == 0 ? "暂无待办" : $"共 {rows.Count} 条";
        foreach (var row in rows)
        {
            var item = row.Item;
            var button = new Button { Text = item.IsArchived ? "恢复" : "完成" };
            button.Clicked += async (_, _) =>
                await RunAsync(() => _todos.SetCompleted(item.Id, row.RevisionId, !item.IsArchived));
            _rows.Add(new HorizontalStackLayout
            {
                Spacing = 12,
                Children = { new Label { Text = item.IsArchived ? $"已归档 · {item.Title}" : item.Title }, button }
            });
        }
    }
}
