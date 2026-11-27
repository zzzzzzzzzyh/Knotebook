using System.Collections.Immutable;
using System.Text.Json;

namespace Knotebook.Core;

public sealed record RevisionView(ImmutableArray<Revision> Heads, ImmutableArray<Guid> Pending)
{
    public bool HasConflict => Heads.Length > 1;
}

public static class RevisionGraph
{
    public static RevisionView Project(Guid epoch, RecordKey key, IEnumerable<Revision> revisions)
    {
        var all = ValidateSet(revisions);
        return ProjectValidated(all.Values.Where(r => r.Epoch == epoch && r.Key == key));
    }

    public static IReadOnlyDictionary<RecordKey, RevisionView> ProjectAll(Guid epoch, IEnumerable<Revision> revisions) =>
        ValidateSet(revisions).Values.Where(r => r.Epoch == epoch)
            .GroupBy(r => r.Key).ToDictionary(group => group.Key, group => ProjectValidated(group));

    private static RevisionView ProjectValidated(IEnumerable<Revision> revisions)
    {
        var entries = revisions.ToDictionary(r => r.Id);
        var graph = ParentGraph.Analyze(entries.ToDictionary(p => p.Key, p => p.Value.Parents));
        return new RevisionView(graph.Heads.Select(id => entries[id]).ToImmutableArray(), graph.Pending);
    }

    public static Revision Resolve(Guid id, Guid epoch, RecordKey key, RevisionView view,
        Guid selectedId, DateTimeOffset now)
    {
        if (!view.HasConflict || view.Pending.Length != 0 || id == Guid.Empty || view.Heads.Any(h => h.Id == id))
            throw new InvalidOperationException("Resolving requires a new ID and a complete set of conflicting heads.");
        if (view.Heads.Any(h => h.Epoch != epoch || h.Key != key))
            throw new InvalidOperationException("All conflicting heads must refer to the same record and epoch.");
        var selected = view.Heads.SingleOrDefault(h => h.Id == selectedId)
            ?? throw new ArgumentException("Select one of the current heads.", nameof(selectedId));
        return new Revision(id, epoch, key, view.Heads.Select(h => h.Id).Order().ToImmutableArray(),
            selected.ContentJson, now);
    }

    public static bool SameRevision(Revision left, Revision right) =>
        left.Id == right.Id && left.Epoch == right.Epoch && left.Key == right.Key &&
        left.ContentJson == right.ContentJson && left.CreatedAt == right.CreatedAt &&
        left.Parents.Order().SequenceEqual(right.Parents.Order());

    internal static Dictionary<Guid, Revision> ValidateSet(IEnumerable<Revision> revisions)
    {
        var byId = new Dictionary<Guid, Revision>();
        foreach (var revision in revisions)
        {
            if (revision is null || revision.Id == Guid.Empty || revision.Key.Id == Guid.Empty ||
                !Enum.IsDefined(revision.Key.Kind))
                throw new InvalidDataException("Invalid revision or record identifier.");
            ParentGraph.ValidateParents(revision.Id, revision.Parents);
            if (revision.ContentJson is not null)
            {
                try
                {
                    using var json = JsonDocument.Parse(revision.ContentJson);
                    if (json.RootElement.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("Revision contents must be a JSON object.");
                }
                catch (JsonException e)
                {
                    throw new InvalidDataException("Invalid revision JSON.", e);
                }
            }
            if (!byId.TryAdd(revision.Id, revision) && !SameRevision(byId[revision.Id], revision))
                throw new InvalidDataException("A revision ID was reused with different contents.");
        }
        foreach (var revision in byId.Values)
            foreach (var parent in revision.Parents)
                if (byId.TryGetValue(parent, out var found) &&
                    (found.Epoch != revision.Epoch || found.Key != revision.Key))
                    throw new InvalidDataException("A parent revision belongs to a different record or epoch.");
        return byId;
    }
}

internal sealed record ParentGraphResult(ImmutableArray<Guid> Heads, ImmutableArray<Guid> Pending);

internal static class ParentGraph
{
    public static void ValidateParents(Guid id, ImmutableArray<Guid> parents)
    {
        if (parents.IsDefault || parents.Any(p => p == Guid.Empty || p == id) ||
            parents.Distinct().Count() != parents.Length)
            throw new InvalidDataException("Invalid parent revision list.");
    }

    public static ParentGraphResult Analyze(IReadOnlyDictionary<Guid, ImmutableArray<Guid>> entries)
    {
        var waiting = entries.ToDictionary(p => p.Key, p => p.Value.Length);
        var knownWaiting = entries.ToDictionary(p => p.Key, p => p.Value.Count(entries.ContainsKey));
        var children = new Dictionary<Guid, List<Guid>>();
        foreach (var (id, parents) in entries)
        {
            foreach (var parent in parents)
            {
                if (!entries.ContainsKey(parent))
                    continue;
                if (!children.TryGetValue(parent, out var list))
                    children[parent] = list = [];
                list.Add(id);
            }
        }

        // Detect cycles independently of missing remote ancestors.
        var knownReady = new Queue<Guid>(knownWaiting.Where(p => p.Value == 0).Select(p => p.Key));
        var seen = 0;
        while (knownReady.TryDequeue(out var id))
        {
            seen++;
            foreach (var child in children.GetValueOrDefault(id) ?? [])
                if (--knownWaiting[child] == 0)
                    knownReady.Enqueue(child);
        }
        if (seen != entries.Count)
            throw new InvalidDataException("Revision ancestry contains a cycle.");

        var ready = new Queue<Guid>(waiting.Where(p => p.Value == 0).Select(p => p.Key));
        var heads = new HashSet<Guid>();
        while (ready.TryDequeue(out var id))
        {
            heads.Add(id);
            heads.ExceptWith(entries[id]);
            foreach (var child in children.GetValueOrDefault(id) ?? [])
                if (--waiting[child] == 0)
                    ready.Enqueue(child);
        }
        return new ParentGraphResult(heads.Order().ToImmutableArray(),
            waiting.Where(p => p.Value > 0).Select(p => p.Key).Order().ToImmutableArray());
    }
}
