using Knotebook.Application;
using Knotebook.Core;

namespace Knotebook.App.Features;

public sealed class KnowledgePage : ContentPage
{
    private readonly KnowledgeUseCases _knowledge;
    private readonly AiReviewPage _ai;
    private readonly AppSync _sync;
    private readonly SearchBar _search = new() { Placeholder = "搜索标题或正文" };
    private readonly VerticalStackLayout _items = new() { Spacing = 8 };
    private readonly Label _status = new();
    private KnowledgeCatalog _catalog = new([], [], []);
    private bool _map;
    private float _zoom = 1;

    public KnowledgePage(KnowledgeUseCases knowledge, AiReviewPage ai, AppSync sync)
    {
        _knowledge = knowledge;
        _ai = ai;
        _sync = sync;
        Title = "知识库";
        var topic = new Button { Text = "新主题" };
        topic.Clicked += async (_, _) => await TopicAsync(null);
        var point = new Button { Text = "新知识点" };
        point.Clicked += async (_, _) => await PointAsync(null);
        var aiButton = new Button { Text = "整理长文" };
        aiButton.Clicked += async (_, _) => await Navigation.PushModalAsync(_ai);
        var view = new Button { Text = "切到导图" };
        view.Clicked += (_, _) => { _map = !_map; view.Text = _map ? "切到列表" : "切到导图"; Render(); };
        _search.TextChanged += (_, _) => Render();
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = 20, Spacing = 10,
                Children =
                {
                    new Label { Text = "知识库", FontSize = 26 }, _search,
                    new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap,
                        Children = { topic, point, aiButton, view } },
                    _status, _items
                }
            }
        };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _sync.DataChanged -= OnDataChanged;
        _sync.DataChanged += OnDataChanged;
        await ReloadAsync();
    }

    protected override void OnDisappearing()
    {
        _sync.DataChanged -= OnDataChanged;
        base.OnDisappearing();
    }

    private async void OnDataChanged(object? sender, EventArgs args) => await ReloadAsync();

    private async Task ReloadAsync()
    {
        try { _catalog = await Task.Run(_knowledge.ReadCatalog); Render(); }
        catch (Exception error) { _status.Text = UiErrors.Describe(error); }
    }

    private void Render()
    {
        var term = _search.Text?.Trim() ?? "";
        _items.Clear();
        var topics = _catalog.Topics.ToDictionary(x => x.Item.Id);
        if (term.Length > 0)
        {
            var matches = _catalog.Points.Where(x => x.Item.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                x.Item.Content.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
            _status.Text = matches.Length == 0 ? "没有匹配的知识点" : $"找到 {matches.Length} 条";
            foreach (var row in matches)
                Add($"{PathFor(row.Item.TopicId, topics)}  /  {row.Item.Title}", 0, () => PointAsync(row));
            return;
        }
        _status.Text = _catalog.Points.Count == 0 ? "先创建知识点，或粘贴长文交给 AI 整理。" : $"共 {_catalog.Points.Count} 个知识点";
        if (_map)
        {
            var minus = new Button { Text = "缩小", IsEnabled = _zoom > 0.65f };
            minus.Clicked += (_, _) => { _zoom = Math.Max(0.65f, _zoom - .15f); Render(); };
            var plus = new Button { Text = "放大", IsEnabled = _zoom < 1.6f };
            plus.Clicked += (_, _) => { _zoom = Math.Min(1.6f, _zoom + .15f); Render(); };
            _items.Add(new HorizontalStackLayout { Spacing = 5, Children = { minus, plus } });
            var map = new KnowledgeMapView(_catalog, _zoom);
            map.TopicTapped += async (_, row) => await TopicAsync(row);
            map.PointTapped += async (_, row) => await PointAsync(row);
            _items.Add(new ScrollView { Orientation = ScrollOrientation.Both, HeightRequest = 400, Content = map });
            return;
        }
        var seen = new HashSet<Guid>();
        void RenderTopic(KnowledgeRow<Topic> row, int depth)
        {
            if (!seen.Add(row.Item.Id))
                return;
            Add(row.Item.Title, depth, () => TopicAsync(row));
            foreach (var child in _catalog.Topics.Where(x => x.Item.ParentId == row.Item.Id).OrderBy(x => x.Item.Title))
                RenderTopic(child, depth + 1);
            foreach (var point in _catalog.Points.Where(x => x.Item.TopicId == row.Item.Id).OrderBy(x => x.Item.Title))
                Add(point.Item.Title, depth + 1, () => PointAsync(point));
        }
        foreach (var row in _catalog.Topics.Where(x => x.Item.ParentId is null ||
            !topics.ContainsKey(x.Item.ParentId.Value)).OrderBy(x => x.Item.Title))
            RenderTopic(row, 0);
        foreach (var row in _catalog.Topics)
            RenderTopic(row, 0);
        var loose = _catalog.Points.Where(x => x.Item.TopicId is null || !topics.ContainsKey(x.Item.TopicId.Value)).ToArray();
        if (loose.Length > 0)
            _items.Add(new Label { Text = "未分类", FontAttributes = FontAttributes.Bold });
        foreach (var row in loose)
            Add(row.Item.Title, 1, () => PointAsync(row));
    }

    private void Add(string label, int depth, Func<Task> open)
    {
        var item = new Button { Text = label, HorizontalOptions = LayoutOptions.Start,
            Margin = new Thickness(Math.Min(depth, 5) * 14, 0, 0, 0) };
        item.Clicked += async (_, _) => await open();
        _items.Add(item);
    }

    private async Task TopicAsync(KnowledgeRow<Topic>? row)
    {
        var selected = row?.Item;
        var parents = new TopicPicker(_catalog.Topics.Where(t => t.Item.Id != selected?.Id).ToArray(),
            selected?.ParentId, "顶层");
        var title = new Entry { Text = selected?.Title, Placeholder = "主题名称" };
        await OpenFormAsync(selected is null ? "新主题" : "编辑主题", [title, parents.Control], () =>
            _knowledge.SaveTopic(new Topic(selected?.Id ?? Guid.NewGuid(), parents.Value, title.Text ?? ""), row?.RevisionId),
            row is null ? null : () => _knowledge.DeleteTopic(row.Item.Id, row.RevisionId));
    }

    private async Task PointAsync(KnowledgeRow<KnowledgePoint>? row)
    {
        var item = row?.Item;
        var sources = _catalog.Sources.FirstOrDefault(x => x.Item.Id == item?.SourceId);
        var title = new Entry { Text = item?.Title, Placeholder = "标题" };
        var body = new Editor { Text = item?.Content, Placeholder = "正文", AutoSize = EditorAutoSizeOption.TextChanges,
            MinimumHeightRequest = 120 };
        var topic = new TopicPicker(_catalog.Topics, item?.TopicId);
        var link = new Entry { Text = sources?.Item.Url, Placeholder = "来源链接（可选）", Keyboard = Keyboard.Url };
        var controls = new List<View> { title, topic.Control, body, link };
        if (sources is not null)
        {
            var original = new Button { Text = "查看原文" };
            original.Clicked += async (_, _) => await Navigation.PushModalAsync(ReadablePage.Create("原文",
                sources.Item.Url is { } url ? $"{url}\n\n{sources.Item.Text}" : sources.Item.Text));
            controls.Add(original);
        }
        await OpenFormAsync(item is null ? "新知识点" : "编辑知识点", controls, () =>
            _knowledge.SavePointWithLink(new KnowledgePoint(item?.Id ?? Guid.NewGuid(), topic.Value, item?.SourceId,
                title.Text ?? "", body.Text ?? ""), row?.RevisionId, link.Text),
            row is null ? null : () => _knowledge.DeletePoint(row.Item.Id, row.RevisionId));
    }

    private async Task OpenFormAsync(string name, IReadOnlyList<View> views, Action save, Action? delete)
    {
        var page = new ContentPage();
        var fields = new VerticalStackLayout { Padding = 20, Spacing = 10 };
        fields.Add(new Label { Text = name, FontSize = 24 });
        foreach (var field in views)
            fields.Add(field);
        var status = new Label();
        var saveButton = new Button { Text = "保存" };
        saveButton.Clicked += async (_, _) => await WriteAsync(save);
        fields.Add(saveButton);
        if (delete is not null)
        {
            var remove = new Button { Text = "删除" };
            remove.Clicked += async (_, _) =>
            {
                if (await page.DisplayAlertAsync("删除", "确定删除这条记录？", "删除", "取消"))
                    await WriteAsync(delete);
            };
            fields.Add(remove);
        }
        var close = new Button { Text = "取消" };
        close.Clicked += async (_, _) => await page.Navigation.PopModalAsync();
        fields.Add(close);
        fields.Add(status);
        page.Content = new ScrollView { Content = fields };
        await Navigation.PushModalAsync(page);

        async Task WriteAsync(Action action)
        {
            if (!saveButton.IsEnabled)
                return;
            saveButton.IsEnabled = false;
            try { action(); _sync.QueueLocalChanges(); await page.Navigation.PopModalAsync(); await ReloadAsync(); }
            catch (Exception e) { status.Text = UiErrors.Describe(e); }
            finally { saveButton.IsEnabled = true; }
        }
    }

    internal static string PathFor(Guid? id, IReadOnlyDictionary<Guid, KnowledgeRow<Topic>> topics)
    {
        var chain = new Stack<string>();
        var seen = new HashSet<Guid>();
        while (id is Guid value && topics.TryGetValue(value, out var row) && seen.Add(value))
        {
            chain.Push(row.Item.Title);
            id = row.Item.ParentId;
        }
        return chain.Count == 0 ? "未分类" : string.Join(" / ", chain);
    }
}

internal sealed class TopicPicker
{
    private readonly IReadOnlyList<Guid?> _ids;
    public Picker Control { get; }
    public Guid? Value => _ids[Math.Max(0, Control.SelectedIndex)];

    public TopicPicker(IReadOnlyList<KnowledgeRow<Topic>> topics, Guid? current, string none = "未分类")
    {
        var byId = topics.ToDictionary(x => x.Item.Id);
        var ordered = topics.Select(x => (x.Item.Id, Path: KnowledgePage.PathFor(x.Item.Id, byId)))
            .OrderBy(x => x.Path, StringComparer.CurrentCulture).ToArray();
        _ids = new Guid?[] { null }.Concat(ordered.Select(x => (Guid?)x.Id)).ToArray();
        Control = new Picker { Title = "选择主题", ItemsSource = new[] { none }.Concat(ordered.Select(x => x.Path)).ToArray(),
            SelectedIndex = Math.Max(0, Array.IndexOf(_ids.ToArray(), current)) };
    }
}

internal static class ReadablePage
{
    public static ContentPage Create(string title, string text)
    {
        var page = new ContentPage();
        var close = new Button { Text = "返回" };
        close.Clicked += async (_, _) => await page.Navigation.PopModalAsync();
        page.Content = new ScrollView
        {
            Content = new VerticalStackLayout { Padding = 20, Spacing = 12,
                Children = { close, new Label { Text = title, FontSize = 24 }, new Label { Text = text } } }
        };
        return page;
    }
}
