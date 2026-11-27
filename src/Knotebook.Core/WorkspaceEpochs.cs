using System.Collections.Immutable;

namespace Knotebook.Core;

public sealed record WorkspaceEpoch(Guid Id, ImmutableArray<Guid> Parents, string SnapshotSha256);
public sealed record EpochView(Guid Active, ImmutableArray<Guid> Candidates, ImmutableArray<Guid> Pending)
{
    public bool HasConflict => Candidates.Length > 1;
}

public enum EpochDisposition { Active, LocalRecovery, Defer }

public static class WorkspaceEpochs
{
    public static readonly Guid Initial = new("ae5b9794-c7c4-47ad-ac57-4d003258a3d8");

    public static EpochView Project(Guid applied, IEnumerable<WorkspaceEpoch> fullyValidatedMarkers)
    {
        var markers = new Dictionary<Guid, WorkspaceEpoch>();
        foreach (var marker in fullyValidatedMarkers)
        {
            if (marker.Id == Initial || marker.Id == Guid.Empty ||
                marker.SnapshotSha256 is not { Length: 64 } || !marker.SnapshotSha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid restore marker.");
            ParentGraph.ValidateParents(marker.Id, marker.Parents);
            if (marker.Parents.IsEmpty)
                throw new InvalidDataException("A restore requires its previous epoch.");
            if (!markers.TryAdd(marker.Id, marker))
            {
                var prior = markers[marker.Id];
                if (!string.Equals(prior.SnapshotSha256, marker.SnapshotSha256, StringComparison.OrdinalIgnoreCase) ||
                    !prior.Parents.Order().SequenceEqual(marker.Parents.Order()))
                    throw new InvalidDataException("An epoch ID was reused with a different restore.");
            }
        }
        var graph = markers.ToDictionary(p => p.Key, p => p.Value.Parents);
        graph.Add(Initial, []);
        var view = ParentGraph.Analyze(graph);
        if (!graph.ContainsKey(applied) || view.Pending.Contains(applied))
            throw new InvalidOperationException("The applied epoch is missing its verified lineage.");
        return new EpochView(view.Heads is [var sole] ? sole : applied, view.Heads, view.Pending);
    }

    public static EpochDisposition Classify(Guid incoming, Guid active, IEnumerable<WorkspaceEpoch> validatedMarkers)
    {
        if (incoming == active)
            return EpochDisposition.Active;
        var parents = validatedMarkers.GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First().Parents);
        var visited = new HashSet<Guid>();
        var pending = new Stack<Guid>();
        pending.Push(active);
        while (pending.TryPop(out var id))
        {
            if (!visited.Add(id))
                continue;
            if (id == incoming)
                return EpochDisposition.LocalRecovery;
            foreach (var parent in parents.GetValueOrDefault(id, []))
                pending.Push(parent);
        }
        return EpochDisposition.Defer;
    }
}
