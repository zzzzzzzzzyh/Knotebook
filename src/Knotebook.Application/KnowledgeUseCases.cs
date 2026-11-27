using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Knotebook.Core;

namespace Knotebook.Application;

public sealed record KnowledgeRow<T>(T Item, Guid RevisionId);
public sealed record KnowledgeCatalog(IReadOnlyList<KnowledgeRow<Topic>> Topics,
    IReadOnlyList<KnowledgeRow<KnowledgePoint>> Points, IReadOnlyList<KnowledgeRow<SourceText>> Sources);

public sealed class KnowledgeUseCases(ILocalWorkspace workspace, TimeProvider clock) : IKnowledgeUseCases
{
    public KnowledgeCatalog ReadCatalog()
    {
        var (_, views) = Snapshot();
        return new KnowledgeCatalog(Rows(views, RecordKind.Topic, KnotebookJson.Default.Topic),
            Rows(views, RecordKind.Knowledge, KnotebookJson.Default.KnowledgePoint),
            Rows(views, RecordKind.Source, KnotebookJson.Default.SourceText));
    }

    public IReadOnlyList<Topic> ReadTopics() => ReadCatalog().Topics.Select(row => row.Item).ToArray();
    public IReadOnlyList<KnowledgePoint> Search(string query) => ReadCatalog().Points.Select(row => row.Item)
        .Where(p => p.Title.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ||
            p.Content.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
    public KnowledgePoint? Find(Guid id) => ReadCatalog().Points.FirstOrDefault(row => row.Item.Id == id)?.Item;
    public SourceText? ReadSource(Guid id) => ReadCatalog().Sources.FirstOrDefault(row => row.Item.Id == id)?.Item;

    public void SaveSource(SourceText source, Guid? expectedRevision)
    {
        if (string.IsNullOrWhiteSpace(source.Text))
            throw new ArgumentException("原文不能为空。");
        var (epoch, views) = Snapshot();
        workspace.AppendLocal(Create(epoch, views, RecordKind.Source, source.Id, expectedRevision,
            JsonSerializer.Serialize(source, KnotebookJson.Default.SourceText)));
    }

    public void SaveTopic(Topic topic, Guid? expectedRevision)
    {
        if (string.IsNullOrWhiteSpace(topic.Title))
            throw new ArgumentException("主题名称不能为空。");
        var (epoch, views) = Snapshot();
        var topics = Rows(views, RecordKind.Topic, KnotebookJson.Default.Topic).ToDictionary(r => r.Item.Id, r => r.Item);
        var ancestors = new HashSet<Guid> { topic.Id };
        var parent = topic.ParentId;
        while (parent is Guid id)
        {
            if (!ancestors.Add(id) || !topics.TryGetValue(id, out var ancestor))
                throw new ArgumentException("请选择有效且不形成循环的父主题。");
            parent = ancestor.ParentId;
        }
        workspace.AppendLocal(Create(epoch, views, RecordKind.Topic, topic.Id, expectedRevision,
            JsonSerializer.Serialize(topic with { Title = topic.Title.Trim() }, KnotebookJson.Default.Topic)));
    }

    public void DeleteTopic(Guid id, Guid expectedRevision)
    {
        var (epoch, views) = Snapshot();
        if (Rows(views, RecordKind.Topic, KnotebookJson.Default.Topic).Any(x => x.Item.ParentId == id) ||
            Rows(views, RecordKind.Knowledge, KnotebookJson.Default.KnowledgePoint).Any(x => x.Item.TopicId == id))
            throw new InvalidOperationException("请先移出子主题和知识点，再删除此主题。");
        workspace.AppendLocal(Create(epoch, views, RecordKind.Topic, id, expectedRevision, null));
    }

    public void SavePoint(KnowledgePoint point, Guid? expectedRevision)
    {
        var (epoch, views) = Snapshot();
        ValidatePoint(point);
        if (point.TopicId is Guid topicId && !Exists(views, RecordKind.Topic, topicId))
            throw new ArgumentException("所选主题不存在。");
        if (point.SourceId is Guid sourceId && !Exists(views, RecordKind.Source, sourceId))
            throw new ArgumentException("所选原文不存在。");
        workspace.AppendLocal(Create(epoch, views, RecordKind.Knowledge, point.Id, expectedRevision,
            JsonSerializer.Serialize(point with { Title = point.Title.Trim() }, KnotebookJson.Default.KnowledgePoint)));
    }

    public void SavePointWithLink(KnowledgePoint point, Guid? expectedRevision, string? rawLink)
    {
        ValidatePoint(point);
        var link = string.IsNullOrWhiteSpace(rawLink) ? null : rawLink.Trim();
        if (link is not null && (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")))
            throw new ArgumentException("来源链接需要以 https:// 或 http:// 开头。");
        var (epoch, views) = Snapshot();
        if (point.TopicId is Guid topic && !Exists(views, RecordKind.Topic, topic))
            throw new ArgumentException("所选主题不存在。");
        var original = Rows(views, RecordKind.Source, KnotebookJson.Default.SourceText)
            .FirstOrDefault(r => r.Item.Id == point.SourceId)?.Item;
        var batch = new List<Revision>();
        if (link != original?.Url || (original is null && link is not null))
        {
            var source = new SourceText(Guid.NewGuid(), original?.Text ?? point.Content, link);
            batch.Add(Create(epoch, views, RecordKind.Source, source.Id, null,
                JsonSerializer.Serialize(source, KnotebookJson.Default.SourceText)));
            point = point with { SourceId = source.Id };
        }
        batch.Add(Create(epoch, views, RecordKind.Knowledge, point.Id, expectedRevision,
            JsonSerializer.Serialize(point with { Title = point.Title.Trim() }, KnotebookJson.Default.KnowledgePoint)));
        workspace.AppendLocalBatch(batch);
    }

    public void DeletePoint(Guid id, Guid expectedRevision)
    {
        var (epoch, views) = Snapshot();
        workspace.AppendLocal(Create(epoch, views, RecordKind.Knowledge, id, expectedRevision, null));
    }

    public void ImportSuggestions(string original, IReadOnlyList<KnowledgeSuggestion> suggestions, bool allowNewTopics)
    {
        if (string.IsNullOrWhiteSpace(original) || suggestions.Count == 0)
            throw new ArgumentException("需要原文和至少一个知识点。");
        var (epoch, views) = Snapshot();
        var batch = new List<Revision>();
        var source = new SourceText(Guid.NewGuid(), original, null);
        batch.Add(Create(epoch, views, RecordKind.Source, source.Id, null,
            JsonSerializer.Serialize(source, KnotebookJson.Default.SourceText)));
        var topics = Rows(views, RecordKind.Topic, KnotebookJson.Default.Topic).Where(x => x.Item.ParentId is null)
            .GroupBy(x => x.Item.Title, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.First().Item.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var suggestion in suggestions)
        {
            var topicId = suggestion.ExistingTopicId is Guid id && Exists(views, RecordKind.Topic, id) ? id : (Guid?)null;
            var name = suggestion.NewTopic?.Trim();
            if (topicId is null && allowNewTopics && !string.IsNullOrWhiteSpace(name))
            {
                if (!topics.TryGetValue(name, out var newId))
                {
                    newId = Guid.NewGuid();
                    topics[name] = newId;
                    batch.Add(Create(epoch, views, RecordKind.Topic, newId, null,
                        JsonSerializer.Serialize(new Topic(newId, null, name), KnotebookJson.Default.Topic)));
                }
                topicId = newId;
            }
            var point = new KnowledgePoint(Guid.NewGuid(), topicId, source.Id, suggestion.Title, suggestion.Content);
            ValidatePoint(point);
            batch.Add(Create(epoch, views, RecordKind.Knowledge, point.Id, null,
                JsonSerializer.Serialize(point with { Title = point.Title.Trim() }, KnotebookJson.Default.KnowledgePoint)));
        }
        workspace.AppendLocalBatch(batch);
    }

    private (Guid, IReadOnlyDictionary<RecordKey, RevisionView>) Snapshot()
    {
        var epoch = workspace.ReadActiveEpoch();
        return (epoch, RevisionGraph.ProjectAll(epoch, workspace.ReadRevisions(epoch)));
    }

    private Revision Create(Guid epoch, IReadOnlyDictionary<RecordKey, RevisionView> views, RecordKind kind, Guid id,
        Guid? expected, string? json)
    {
        var key = new RecordKey(kind, id);
        var view = views.GetValueOrDefault(key);
        if (id == Guid.Empty || (expected is null ? view is not null :
            view is not { Heads: [var head], Pending.IsEmpty: true } || head.Id != expected || head.IsDeletion))
            throw new LocalStateChangedException();
        return new Revision(Guid.NewGuid(), epoch, key, expected is Guid parent ? [parent] : [], json, clock.GetUtcNow());
    }

    private static IReadOnlyList<KnowledgeRow<T>> Rows<T>(IReadOnlyDictionary<RecordKey, RevisionView> views,
        RecordKind kind, JsonTypeInfo<T> type) where T : class =>
        views.Where(p => p.Key.Kind == kind && p.Value.Heads is [var h] && !h.IsDeletion)
            .Select(p => p.Value.Heads[0])
            .Select(h => new KnowledgeRow<T>(JsonSerializer.Deserialize(h.ContentJson!, type)
                ?? throw new InvalidDataException("Invalid knowledge payload."), h.Id)).ToArray();

    private static bool Exists(IReadOnlyDictionary<RecordKey, RevisionView> views, RecordKind kind, Guid id) =>
        views.GetValueOrDefault(new RecordKey(kind, id)) is { Heads: [var h] } && !h.IsDeletion;

    private static void ValidatePoint(KnowledgePoint point)
    {
        if (string.IsNullOrWhiteSpace(point.Title) || string.IsNullOrWhiteSpace(point.Content))
            throw new ArgumentException("知识点需要标题和正文。");
    }
}
