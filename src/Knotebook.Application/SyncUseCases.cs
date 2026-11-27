using System.Collections.Immutable;
using System.Text.Json;
using Knotebook.Core;

namespace Knotebook.Application;

public sealed record RevisionConflict(Guid Epoch, RecordKey Key, RevisionView Versions);
public sealed record RestoreCandidate(Guid Epoch, int RecordCount);
public sealed record SyncSummary(int Downloaded, int Uploaded, DateTimeOffset? FinishedAt, bool Paused,
    bool RestoreConflict, bool WaitingForRestore = false);

public sealed class SyncUseCases(ILocalWorkspace workspace, TimeProvider clock)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<SyncSummary> SynchronizeAsync(IChangeStorage cloud, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (workspace.IsSyncPaused())
                return new SyncSummary(0, 0, null, true, false);
            var active = workspace.ReadActiveEpoch();
            var known = workspace.ReadRestoreMarkers().Select(m => m.Id).ToHashSet();
            var remote = await cloud.ListRestoresAsync(ct);
            foreach (var marker in remote.Where(m => !known.Contains(m.Id)))
            {
                var blob = await cloud.GetRestoreSnapshotAsync(marker.Id, ct);
                if (blob is null)
                    return new SyncSummary(0, 0, null, false, false, true);
                workspace.StageRemoteRestore(marker, blob.Value);
            }
            var restoreView = WorkspaceEpochs.Project(active, workspace.ReadRestoreMarkers());
            if (restoreView.HasConflict || !restoreView.Pending.IsEmpty)
                return new SyncSummary(0, 0, null, false, restoreView.HasConflict, !restoreView.Pending.IsEmpty);
            if (restoreView.Active != active)
            {
                var marker = remote.Single(x => x.Id == restoreView.Active);
                var blob = await cloud.GetRestoreSnapshotAsync(marker.Id, ct)
                    ?? throw new InvalidDataException("共享恢复快照尚未传完。");
                workspace.ActivateRestore(active, marker, blob, RestoreActivation.ApplyShared);
                active = marker.Id;
            }
            // Publish parents before descendants so another device can reconstruct the lineage.
            var publishing = workspace.ReadPendingRestores().ToList();
            while (publishing.Count > 0)
            {
                var current = publishing.First(x => x.Marker.Parents.All(p => publishing.All(y => y.Marker.Id != p)));
                GuardActive(active);
                await cloud.PutRestoreAsync(current.Marker, current.Snapshot, ct);
                workspace.AcknowledgeRestore(current.Marker.Id);
                publishing.Remove(current);
            }
            var downloaded = 0;
            var seenIds = new HashSet<Guid>();
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                var page = await cloud.ListAsync(active, cursor, ct);
                foreach (var id in page.BatchIds.Where(seenIds.Add))
                {
                    var batch = await cloud.GetAsync(id, ct)
                        ?? throw new InvalidDataException("同步批次暂不可读，稍后可以重试。");
                    if (batch.Id != id || batch.Epoch != active)
                        throw new InvalidDataException("同步批次与远端目录不一致。");
                    workspace.AcceptRemote(batch);
                    downloaded++;
                }
                cursor = page.NextCursor;
                if (cursor is not null && !cursors.Add(cursor))
                    throw new InvalidDataException("远端同步分页没有前进。");
            } while (cursor is not null);
            var uploaded = 0;
            foreach (var revision in workspace.ReadPending(active))
            {
                GuardActive(active);
                await cloud.PutAsync(ChangeBatch.ForRevision(revision), ct);
                workspace.Acknowledge(active, [revision.Id]);
                uploaded++;
            }
            return new SyncSummary(downloaded, uploaded, clock.GetUtcNow(), false, false);
        }
        finally { _gate.Release(); }
    }

    public IReadOnlyList<RevisionConflict> Conflicts()
    {
        var epoch = workspace.ReadActiveEpoch();
        return RevisionGraph.ProjectAll(epoch, workspace.ReadRevisions(epoch))
            .Where(x => x.Value.HasConflict).Select(x => new RevisionConflict(epoch, x.Key, x.Value)).ToArray();
    }

    public void Resolve(RevisionConflict conflict, Guid selected)
    {
        workspace.AppendLocal(RevisionGraph.Resolve(Guid.NewGuid(), conflict.Epoch, conflict.Key,
            conflict.Versions, selected, clock.GetUtcNow()));
    }

    public IReadOnlyList<RestoreCandidate> RestoreConflicts()
    {
        var view = WorkspaceEpochs.Project(workspace.ReadActiveEpoch(), workspace.ReadRestoreMarkers());
        if (!view.HasConflict)
            return [];
        return view.Candidates.Select(id => new RestoreCandidate(id,
            RestoreChoice(id).Revisions.Select(r => r.Key).Distinct().Count())).ToArray();
    }

    public BackupPayload RestoreChoice(Guid epoch) => epoch == workspace.ReadActiveEpoch()
        ? new BackupPayload(epoch, workspace.ReadRevisions(epoch).ToImmutableArray()) : DecodeRestore(epoch);

    public void ResolveRestore(Guid selected, BackupPayload expected)
    {
        var view = WorkspaceEpochs.Project(expected.SourceEpoch, workspace.ReadRestoreMarkers());
        if (!view.HasConflict || !view.Candidates.Contains(selected))
            throw new LocalStateChangedException();
        var result = RestoreSnapshots.Create(Guid.NewGuid(), view.Candidates,
            selected == expected.SourceEpoch ? expected : DecodeRestore(selected));
        workspace.ActivateRestore(expected.SourceEpoch, result.Marker, result.Snapshot, RestoreActivation.PublishShared,
            expected.Revisions.Select(r => r.Id).ToHashSet());
    }

    private BackupPayload DecodeRestore(Guid epoch)
    {
        var stored = workspace.ReadRestore(epoch) ?? throw new InvalidOperationException("共享恢复快照还未收到。");
        var batch = JsonSerializer.Deserialize(stored.Snapshot.Span, KnotebookJson.Default.ChangeBatch)
            ?? throw new InvalidDataException("共享恢复快照无效。");
        return new BackupPayload(epoch, batch.Revisions);
    }

    private void GuardActive(Guid active)
    {
        if (workspace.IsSyncPaused() || workspace.ReadActiveEpoch() != active)
            throw new LocalStateChangedException();
    }
}
