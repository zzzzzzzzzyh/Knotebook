using System.Collections.Immutable;
using Knotebook.Application;
using Knotebook.Infrastructure.AiProviders;

namespace Knotebook.App.Features;

public sealed class AiReviewPage : ContentPage
{
    private readonly KnowledgeUseCases _knowledge;
    private readonly ProviderAiOrganizer _ai;
    private readonly AppSync _sync;
    private readonly Editor _source = new() { Placeholder = "粘贴原文", MinimumHeightRequest = 160,
        AutoSize = EditorAutoSizeOption.TextChanges };
    private readonly Label _status = new();
    private readonly VerticalStackLayout _results = new() { Spacing = 10 };
    private readonly Button _organize = new() { Text = "AI 整理" };
    private readonly string _draft = Path.Combine(FileSystem.AppDataDirectory, "knowledge-draft.txt");
    private string? _reviewedText;
    private bool _busy;

    public AiReviewPage(KnowledgeUseCases knowledge, ProviderAiOrganizer ai, AppSync sync)
    {
        _knowledge = knowledge;
        _ai = ai;
        _sync = sync;
        _organize.Clicked += async (_, _) => await OrganizeAsync();
        var saveDraft = new Button { Text = "保存草稿" };
        saveDraft.Clicked += (_, _) => { if (SaveDraft()) _status.Text = "原文草稿已保存。"; };
        var close = new Button { Text = "返回" };
        close.Clicked += async (_, _) => { if (!_busy && SaveDraft()) await Navigation.PopModalAsync(); };
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = 20, Spacing = 10,
                Children = { close, new Label { Text = "整理长文", FontSize = 24 },
                    _source, saveDraft, _organize, _status, _results }
            }
        };
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        try { if (_source.Text is null && File.Exists(_draft)) _source.Text = File.ReadAllText(_draft); }
        catch (IOException) { _status.Text = "无法读取草稿。"; }
    }

    protected override void OnDisappearing()
    {
        SaveDraft();
        base.OnDisappearing();
    }

    private async Task OrganizeAsync()
    {
        if (_busy || !SaveDraft())
            return;
        _busy = true;
        _organize.IsEnabled = false;
        _results.Clear();
        _status.Text = "整理中…";
        var text = _source.Text ?? "";
        try
        {
            var provider = AppSettings.AiProvider;
            var catalog = await Task.Run(_knowledge.ReadCatalog);
            var topics = catalog.Topics.ToDictionary(t => t.Item.Id);
            var hints = topics.Keys.Select(id => new TopicHint(id, KnowledgePage.PathFor(id, topics)))
                .ToImmutableArray();
            var suggestions = await _ai.OrganizeAsync(new AiConnection(provider, AppSettings.Model(provider)),
                new OrganizeRequest(text, hints), CancellationToken.None);
            _reviewedText = text;
            if (AppSettings.AutoOrganize && string.Equals(_source.Text, text, StringComparison.Ordinal))
            {
                await SaveAsync(suggestions);
                return;
            }
            _status.Text = "可调整标题、正文、主题并取消不需要的知识点。";
            var readRows = new List<Func<KnowledgeSuggestion?>>();
            foreach (var suggestion in suggestions)
            {
                var use = new Switch { IsToggled = true };
                var title = new Entry { Text = suggestion.Title };
                var content = new Editor { Text = suggestion.Content, MinimumHeightRequest = 80 };
                var topic = new TopicPicker(catalog.Topics, suggestion.ExistingTopicId);
                var proposed = new Entry { Text = suggestion.NewTopic, Placeholder = "新主题（可选）",
                    IsVisible = AppSettings.AllowNewTopics };
                readRows.Add(() => use.IsToggled ? new KnowledgeSuggestion(title.Text ?? "", content.Text ?? "",
                    topic.Value, proposed.IsVisible ? proposed.Text : null) : null);
                _results.Add(new VerticalStackLayout
                {
                    Padding = new Thickness(0, 10), Spacing = 4,
                    Children = { new Label { Text = "保存此知识点" }, use, title, content, topic.Control, proposed }
                });
            }
            var confirm = new Button { Text = "确认入库" };
            confirm.Clicked += async (_, _) =>
            {
                if (_busy)
                    return;
                _busy = true;
                try { await SaveAsync(readRows.Select(row => row()).OfType<KnowledgeSuggestion>().ToArray()); }
                catch (Exception ex) { _status.Text = UiErrors.Describe(ex); }
                finally { _busy = false; }
            };
            _results.Add(confirm);
        }
        catch (Exception ex) { _status.Text = UiErrors.Describe(ex); }
        finally { _busy = false; _organize.IsEnabled = true; }
    }

    private async Task SaveAsync(IReadOnlyList<KnowledgeSuggestion> suggestions)
    {
        if (_reviewedText is null || !string.Equals(_reviewedText, _source.Text, StringComparison.Ordinal))
            throw new InvalidOperationException("原文已修改，请重新整理。");
        var original = _reviewedText;
        var newTopics = AppSettings.AllowNewTopics;
        await Task.Run(() => _knowledge.ImportSuggestions(original, suggestions, newTopics));
        _sync.QueueLocalChanges();
        _source.Text = "";
        _results.Clear();
        _status.Text = $"已保存 {suggestions.Count} 个知识点。";
        SaveDraft();
    }

    private bool SaveDraft()
    {
        try
        {
            if (_source.Text is not null)
            {
                File.WriteAllText(_draft + ".tmp", _source.Text);
                File.Move(_draft + ".tmp", _draft, overwrite: true);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.Text = "无法保存原文草稿。";
            return false;
        }
    }
}
