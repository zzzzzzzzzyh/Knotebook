using System.Collections.Immutable;
using Knotebook.Core;

namespace Knotebook.Application;

public sealed class BackupUseCases(ILocalWorkspace workspace, IBackupCodec codec)
{
    public BackupPayload Capture()
    {
        var epoch = workspace.ReadActiveEpoch();
        return new BackupPayload(epoch, workspace.ReadRevisions(epoch).ToImmutableArray());
    }

    public Task ExportAsync(Stream output, CancellationToken ct) => codec.WriteAsync(output, Capture(), ct);
    public Task ExportEpochAsync(Guid epoch, Stream output, CancellationToken ct) =>
        codec.WriteAsync(output, new BackupPayload(epoch, workspace.ReadRevisions(epoch).ToImmutableArray()), ct);

    public IReadOnlyList<Guid> RecoverableEpochs()
    {
        var active = workspace.ReadActiveEpoch();
        return workspace.ReadRestoreMarkers().Select(x => x.Id).Append(WorkspaceEpochs.Initial)
            .Distinct().Where(x => x != active && workspace.ReadPending(x).Count > 0).ToArray();
    }
    public Task<BackupPayload> OpenAsync(Stream file, CancellationToken ct) => codec.ReadValidatedAsync(file, ct);

    public RestorePreview Preview(BackupPayload current, BackupPayload backup, RestoreMode mode)
    {
        var previous = CurrentValues(current);
        var incoming = CurrentValues(backup);
        return new RestorePreview(incoming.Keys.Count(k => !previous.ContainsKey(k)),
            incoming.Count(pair => previous.TryGetValue(pair.Key, out var values) && !values.SetEquals(pair.Value)),
            mode == RestoreMode.Merge ? 0 : previous.Keys.Count(k => !incoming.ContainsKey(k)),
            mode == RestoreMode.SharedReplacement);
    }

    public void Merge(BackupPayload backup)
    {
        var epoch = workspace.ReadActiveEpoch();
        var revisions = backup.SourceEpoch == epoch ? backup.Revisions :
            backup.Revisions.Select(r => r with
            {
                Id = RestoreSnapshots.RebaseId(epoch, r.Id), Epoch = epoch,
                Parents = r.Parents.Select(id => RestoreSnapshots.RebaseId(epoch, id)).ToImmutableArray()
            }).ToImmutableArray();
        if (!revisions.IsEmpty)
            workspace.MergeLocal(new ChangeBatch(ChangeBatch.CurrentFormatVersion, Guid.NewGuid(), epoch, revisions));
    }

    public async Task<string> ReplaceAsync(BackupPayload expected, BackupPayload backup, RestoreMode mode,
        string recoveryDirectory, CancellationToken ct)
    {
        if (mode is not (RestoreMode.LocalReplacement or RestoreMode.SharedReplacement))
            throw new ArgumentException("请选择覆盖范围。");
        var path = await PreserveAsync(expected, recoveryDirectory, ct);
        ct.ThrowIfCancellationRequested();
        var replacement = RestoreSnapshots.Create(Guid.NewGuid(), [expected.SourceEpoch], backup);
        workspace.ActivateRestore(expected.SourceEpoch, replacement.Marker, replacement.Snapshot,
            mode == RestoreMode.LocalReplacement ? RestoreActivation.LocalOnly : RestoreActivation.PublishShared,
            expected.Revisions.Select(r => r.Id).ToHashSet());
        return path;
    }

    public async Task<string> PreserveAsync(BackupPayload data, string directory, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"before-restore-{Guid.NewGuid():N}.knotebook");
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await codec.WriteAsync(file, data, ct);
        return path;
    }

    private static Dictionary<RecordKey, HashSet<string?>> CurrentValues(BackupPayload data) =>
        RevisionGraph.ProjectAll(data.SourceEpoch, data.Revisions)
            .Where(x => x.Value.Heads.Any(h => !h.IsDeletion))
            .ToDictionary(x => x.Key, x => x.Value.Heads.Select(h => h.ContentJson).ToHashSet());
}
