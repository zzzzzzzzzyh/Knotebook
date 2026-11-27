using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Knotebook.Core;

namespace Knotebook.Application;

public static class RestoreSnapshots
{
    public static StoredRestore Create(Guid newEpoch, ImmutableArray<Guid> replacedEpochs, BackupPayload backup)
    {
        if (newEpoch == Guid.Empty || newEpoch == WorkspaceEpochs.Initial || newEpoch == backup.SourceEpoch ||
            replacedEpochs.IsDefaultOrEmpty || replacedEpochs.Any(p => p == Guid.Empty || p == newEpoch) ||
            replacedEpochs.Distinct().Count() != replacedEpochs.Length)
            throw new ArgumentException("A replacement needs a fresh epoch and valid parent epochs.");
        if (backup.SourceEpoch == Guid.Empty || backup.Revisions.IsDefault ||
            backup.Revisions.Any(r => r is null || r.Epoch != backup.SourceEpoch))
            throw new InvalidDataException("Backup revisions do not match its source epoch.");

        var views = RevisionGraph.ProjectAll(backup.SourceEpoch, backup.Revisions)
            .OrderBy(pair => pair.Key.Kind).ThenBy(pair => pair.Key.Id);
        var revisions = ImmutableArray.CreateBuilder<Revision>();
        foreach (var (_, view) in views)
        {
            if (!view.Pending.IsEmpty)
                throw new InvalidDataException("Backup is missing revision ancestry.");
            foreach (var head in view.Heads)
                revisions.Add(head with { Id = RebaseId(newEpoch, head.Id), Epoch = newEpoch, Parents = [] });
        }
        var batch = new ChangeBatch(ChangeBatch.CurrentFormatVersion, newEpoch, newEpoch, revisions.ToImmutable());
        var bytes = JsonSerializer.SerializeToUtf8Bytes(batch, KnotebookJson.Default.ChangeBatch);
        var marker = new WorkspaceEpoch(newEpoch, replacedEpochs.Order().ToImmutableArray(),
            Convert.ToHexString(SHA256.HashData(bytes)));
        return new StoredRestore(marker, bytes);
    }

    internal static Guid RebaseId(Guid epoch, Guid previous)
    {
        Span<byte> input = stackalloc byte[32];
        epoch.TryWriteBytes(input);
        previous.TryWriteBytes(input[16..]);
        return new Guid(SHA256.HashData(input).AsSpan(0, 16));
    }
}
