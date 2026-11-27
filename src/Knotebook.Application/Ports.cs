using System.Collections.Immutable;
using Knotebook.Core;

namespace Knotebook.Application;

public interface ILocalWorkspace
{
    Guid ReadActiveEpoch();
    bool IsSyncPaused();
    IReadOnlyList<Revision> ReadRevisions(Guid epoch, RecordKind? kind = null);
    void AppendLocal(Revision revision);
    void AppendLocalBatch(IReadOnlyList<Revision> revisions);
    void AcceptRemote(ChangeBatch batch);
    void MergeLocal(ChangeBatch batch);
    IReadOnlyList<Revision> ReadPending(Guid epoch);
    void Acknowledge(Guid epoch, IReadOnlyCollection<Guid> revisionIds);
    void StageRemoteRestore(WorkspaceEpoch marker, ReadOnlyMemory<byte> snapshot);
    IReadOnlyList<WorkspaceEpoch> ReadRestoreMarkers();
    StoredRestore? ReadRestore(Guid epoch);
    IReadOnlyList<StoredRestore> ReadPendingRestores();
    void AcknowledgeRestore(Guid epoch);
    void ActivateRestore(Guid expectedEpoch, WorkspaceEpoch marker, ReadOnlyMemory<byte> snapshot,
        RestoreActivation activation, IReadOnlySet<Guid>? expectedRevisions = null);
}

public enum RestoreActivation { LocalOnly, PublishShared, ApplyShared }
public sealed record StoredRestore(WorkspaceEpoch Marker, ReadOnlyMemory<byte> Snapshot);

public sealed class LocalStateChangedException() : InvalidOperationException(
    "The record or workspace changed. Read its latest state and retry.");

public sealed record BatchPage(IReadOnlyList<Guid> BatchIds, string? NextCursor);

public interface IChangeStorage
{
    Task PutAsync(ChangeBatch batch, CancellationToken cancellationToken);
    Task<BatchPage> ListAsync(Guid epoch, string? cursor, CancellationToken cancellationToken);
    Task<ChangeBatch?> GetAsync(Guid batchId, CancellationToken cancellationToken);
    Task PutRestoreAsync(WorkspaceEpoch marker, ReadOnlyMemory<byte> snapshot, CancellationToken cancellationToken);
    Task<IReadOnlyList<WorkspaceEpoch>> ListRestoresAsync(CancellationToken cancellationToken);
    Task<ReadOnlyMemory<byte>?> GetRestoreSnapshotAsync(Guid epoch, CancellationToken cancellationToken);
}

public sealed record TopicHint(Guid Id, string Path);
public sealed record OrganizeRequest(string Text, ImmutableArray<TopicHint> ExistingTopics);
public sealed record KnowledgeSuggestion(string Title, string Content, Guid? ExistingTopicId, string? NewTopic);

public interface IAiOrganizer
{
    Task<IReadOnlyList<KnowledgeSuggestion>> OrganizeAsync(
        OrganizeRequest request, CancellationToken cancellationToken);
}

public interface ISecretStore
{
    Task<string?> GetAsync(string key);
    Task SetAsync(string key, string value);
    bool Remove(string key);
}

public interface IKnowledgeUseCases
{
    IReadOnlyList<Topic> ReadTopics();
    IReadOnlyList<KnowledgePoint> Search(string query);
    KnowledgePoint? Find(Guid id);
    SourceText? ReadSource(Guid id);
    void SaveSource(SourceText source, Guid? expectedRevision);
    void SaveTopic(Topic topic, Guid? expectedRevision);
    void SavePoint(KnowledgePoint point, Guid? expectedRevision);
    void DeletePoint(Guid id, Guid expectedRevision);
}

public enum RestoreMode { Merge, LocalReplacement, SharedReplacement }
public sealed record RestorePreview(int Inserted, int Changed, int Removed, bool AffectsOtherDevices);

public interface IBackupCodec
{
    Task WriteAsync(Stream output, BackupPayload data, CancellationToken cancellationToken);
    Task<BackupPayload> ReadValidatedAsync(Stream input, CancellationToken cancellationToken);
}
