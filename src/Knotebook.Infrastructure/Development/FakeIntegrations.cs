using System.Collections.Concurrent;
using System.Text.Json;
using Knotebook.Application;
using Knotebook.Core;

namespace Knotebook.Infrastructure.Development;

public sealed class FakeAiOrganizer : IAiOrganizer
{
    public Task<IReadOnlyList<KnowledgeSuggestion>> OrganizeAsync(
        OrganizeRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.Text))
            return Task.FromResult<IReadOnlyList<KnowledgeSuggestion>>([]);
        return Task.FromResult<IReadOnlyList<KnowledgeSuggestion>>(
            [new KnowledgeSuggestion("本地演示", request.Text, null, null)]);
    }
}

public sealed class InMemoryChangeStorage : IChangeStorage
{
    private readonly ConcurrentDictionary<Guid, ChangeBatch> _batches = new();
    private readonly ConcurrentDictionary<Guid, (WorkspaceEpoch Marker, byte[] Snapshot)> _restores = new();

    public Task PutAsync(ChangeBatch batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        batch.Validate();
        var stored = _batches.GetOrAdd(batch.Id, batch);
        if (!ReferenceEquals(stored, batch) &&
            JsonSerializer.Serialize(stored, KnotebookJson.Default.ChangeBatch) !=
            JsonSerializer.Serialize(batch, KnotebookJson.Default.ChangeBatch))
            throw new InvalidDataException("Change batches are immutable.");
        return Task.CompletedTask;
    }

    public Task<BatchPage> ListAsync(Guid epoch, string? cursor, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var after = cursor is null ? (Guid?)null : Guid.Parse(cursor);
        var ids = _batches.Values.Where(b => b.Epoch == epoch &&
            (after is null || b.Id.CompareTo(after.Value) > 0)).Select(b => b.Id).Order().Take(51).ToArray();
        return Task.FromResult(new BatchPage(ids.Take(50).ToArray(), ids.Length > 50 ? ids[49].ToString() : null));
    }

    public Task<ChangeBatch?> GetAsync(Guid batchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_batches.GetValueOrDefault(batchId));
    }

    public Task PutRestoreAsync(WorkspaceEpoch marker, ReadOnlyMemory<byte> snapshot,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stored = _restores.GetOrAdd(marker.Id, (marker, snapshot.ToArray()));
        if (stored.Marker.SnapshotSha256 != marker.SnapshotSha256 ||
            !stored.Marker.Parents.SequenceEqual(marker.Parents) ||
            !stored.Snapshot.AsSpan().SequenceEqual(snapshot.Span))
            throw new InvalidDataException("Restore markers are immutable.");
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<WorkspaceEpoch>> ListRestoresAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<WorkspaceEpoch>>(
            _restores.Values.Select(item => item.Marker).OrderBy(marker => marker.Id).ToArray());
    }

    public Task<ReadOnlyMemory<byte>?> GetRestoreSnapshotAsync(Guid epoch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<ReadOnlyMemory<byte>?>(_restores.TryGetValue(epoch, out var entry)
            ? new ReadOnlyMemory<byte>(entry.Snapshot.ToArray()) : null);
    }
}
