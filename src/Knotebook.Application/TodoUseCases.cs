using System.Collections.Immutable;
using System.Text.Json;
using Knotebook.Core;

namespace Knotebook.Application;

public sealed record TodoRow(TodoItem Item, Guid RevisionId);

public interface ITodoUseCases
{
    TodoRow Create(TodoKind kind, string title, DateOnly? dueDate = null);
    IReadOnlyList<TodoRow> Read();
    void Edit(Guid id, Guid expectedRevision, string title, DateOnly? dueDate);
    void SetCompleted(Guid id, Guid expectedRevision, bool completed);
}

public sealed class TodoUseCases(ILocalWorkspace workspace, TimeProvider clock) : ITodoUseCases
{
    public TodoRow Create(TodoKind kind, string title, DateOnly? dueDate = null)
    {
        var epoch = workspace.ReadActiveEpoch();
        var item = TodoItem.Create(Guid.NewGuid(), kind, title, dueDate);
        var revision = NewRevision(epoch, item, []);
        workspace.AppendLocal(revision);
        return new TodoRow(item, revision.Id);
    }

    public IReadOnlyList<TodoRow> Read()
    {
        var epoch = workspace.ReadActiveEpoch();
        return RevisionGraph.ProjectAll(epoch, workspace.ReadRevisions(epoch, RecordKind.Todo)).Values
            .Where(view => !view.HasConflict && view.Heads is [var only] && !only.IsDeletion)
            .Select(view => new TodoRow(Decode(view.Heads[0]), view.Heads[0].Id))
            .OrderBy(row => row.Item.IsArchived)
            .ThenBy(row => row.Item.Title, StringComparer.CurrentCulture)
            .ToArray();
    }

    public void SetCompleted(Guid id, Guid expectedRevision, bool completed)
    {
        var head = Editable(id, expectedRevision);
        var current = Decode(head);
        if (current.IsArchived == completed)
            return;
        workspace.AppendLocal(NewRevision(head.Epoch,
            current with { CompletedAt = completed ? clock.GetUtcNow() : null }, [head.Id]));
    }

    public void Edit(Guid id, Guid expectedRevision, string title, DateOnly? dueDate)
    {
        var head = Editable(id, expectedRevision);
        var item = Decode(head);
        var update = TodoItem.Create(id, item.Kind, title, dueDate) with { CompletedAt = item.CompletedAt };
        workspace.AppendLocal(NewRevision(head.Epoch, update, [head.Id]));
    }

    private Revision Editable(Guid id, Guid expectedRevision)
    {
        var epoch = workspace.ReadActiveEpoch();
        var key = new RecordKey(RecordKind.Todo, id);
        var view = RevisionGraph.Project(epoch, key, workspace.ReadRevisions(epoch, RecordKind.Todo));
        if (view.Heads is not [var head] || head.Id != expectedRevision || head.IsDeletion || !view.Pending.IsEmpty)
            throw new LocalStateChangedException();
        return head;
    }

    private Revision NewRevision(Guid epoch, TodoItem item, ImmutableArray<Guid> parents) =>
        new(Guid.NewGuid(), epoch, new RecordKey(RecordKind.Todo, item.Id), parents,
            JsonSerializer.Serialize(item, KnotebookJson.Default.TodoItem), clock.GetUtcNow());

    private static TodoItem Decode(Revision revision)
    {
        var item = JsonSerializer.Deserialize(revision.ContentJson!, KnotebookJson.Default.TodoItem);
        if (item is null || item.Id != revision.Key.Id)
            throw new InvalidDataException("Task payload does not match its revision.");
        return item;
    }
}
