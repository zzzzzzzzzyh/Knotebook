using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Knotebook.Application;
using Knotebook.Core;
using Knotebook.Infrastructure.Development;
using Knotebook.Infrastructure.Persistence;

var root = Directory.CreateTempSubdirectory("knotebook-foundation-");
var cases = new (string Name, Func<Task> Run)[]
{
    ("local task lifecycle survives reopening and writes a durable outbox", LocalLifecycle),
    ("out-of-order and duplicate batches preserve both edits until resolved", ConflictFlow),
    ("invalid ancestry and mutated IDs roll back the entire batch", InvalidBatch),
    ("local-only restore pauses sync and saves prior pending edits", LocalRestore),
    ("shared restore round trip does not replay the previous epoch", SharedRestore),
    ("concurrent restores wait for an explicit resolution", ConcurrentRestores),
    ("replacement snapshots use fresh revisions and preserve unresolved branches", RebaseSnapshot),
    ("local imports are idempotent and multi-record writes are atomic", LocalBatches)
};
try
{
    foreach (var (name, run) in cases)
    {
        await run();
        Console.WriteLine($"PASS {name}");
    }
}
finally { root.Delete(recursive: true); }

Task LocalLifecycle()
{
    var path = Path.Combine(root.FullName, "local.sqlite");
    var db = new SqliteWorkspace(path);
    var service = new TodoUseCases(db, TimeProvider.System);
    var due = new DateOnly(2026, 12, 30);
    var task = service.Create(TodoKind.LongTerm, "离线待办", due);
    service.SetCompleted(task.Item.Id, task.RevisionId, true);
    Reject<LocalStateChangedException>(() => service.SetCompleted(task.Item.Id, task.RevisionId, false));
    var reopened = new SqliteWorkspace(path);
    var again = new TodoUseCases(reopened, TimeProvider.System);
    var archived = again.Read().Single();
    Check(archived.Item.IsArchived && archived.Item.DueDate == due);
    again.SetCompleted(task.Item.Id, archived.RevisionId, false);
    Check(!again.Read().Single().Item.IsArchived);
    var pending = reopened.ReadPending(WorkspaceEpochs.Initial);
    Check(pending.Count == 3);
    reopened.Acknowledge(Guid.NewGuid(), [pending[0].Id]);
    Check(reopened.ReadPending(WorkspaceEpochs.Initial).Count == 3);
    reopened.Acknowledge(WorkspaceEpochs.Initial, pending.Select(r => r.Id).ToArray());
    Check(reopened.ReadPending(WorkspaceEpochs.Initial).Count == 0);
    return Task.CompletedTask;
}

async Task ConflictFlow()
{
    var db = NewDb();
    var key = new RecordKey(RecordKind.Knowledge, Guid.NewGuid());
    var original = Rev(key, "root", []);
    var win = Rev(key, "windows", [original.Id]);
    var android = Rev(key, "android", [original.Id]);
    var cloud = new InMemoryChangeStorage();
    await cloud.PutAsync(ChangeBatch.ForRevision(win), default);
    await cloud.PutAsync(ChangeBatch.ForRevision(win), default);
    Check((await cloud.ListAsync(WorkspaceEpochs.Initial, null, default)).BatchIds.Count == 1);
    db.AcceptRemote((await cloud.GetAsync(win.Id, default))!);
    Check(View(db, key).Pending.SequenceEqual([win.Id]));
    db.AcceptRemote(ChangeBatch.ForRevision(android));
    db.AcceptRemote(ChangeBatch.ForRevision(original));
    db.AcceptRemote(ChangeBatch.ForRevision(original));
    var conflict = View(db, key);
    Check(conflict.HasConflict && conflict.Heads.Select(r => r.Id).ToHashSet().SetEquals([win.Id, android.Id]));
    Reject<LocalStateChangedException>(() => db.AppendLocal(Rev(key, "stale", [win.Id])));
    var merged = RevisionGraph.Resolve(Guid.NewGuid(), WorkspaceEpochs.Initial, key, conflict, android.Id,
        DateTimeOffset.UnixEpoch);
    db.AppendLocal(merged);
    Check(View(db, key).Heads.Single().ContentJson == android.ContentJson);
    Check(db.ReadPending(WorkspaceEpochs.Initial).Single().Id == merged.Id);
}

Task InvalidBatch()
{
    var db = NewDb();
    var key = new RecordKey(RecordKind.Knowledge, Guid.NewGuid());
    var original = Rev(key, "original", []);
    db.AcceptRemote(ChangeBatch.ForRevision(original));
    var normal = Rev(key, "new", [original.Id]);
    var conflicting = original with { ContentJson = """{"value":"different"}""" };
    Reject<InvalidDataException>(() => db.AcceptRemote(
        new ChangeBatch(1, Guid.NewGuid(), WorkspaceEpochs.Initial, [normal, conflicting])));
    Check(View(db, key).Heads.Single().Id == original.Id);
    var firstId = Guid.NewGuid();
    var secondId = Guid.NewGuid();
    var cycleA = Rev(key, "cycle a", [secondId]) with { Id = firstId };
    var cycleB = Rev(key, "cycle b", [firstId]) with { Id = secondId };
    Reject<InvalidDataException>(() => db.AcceptRemote(
        new ChangeBatch(1, Guid.NewGuid(), WorkspaceEpochs.Initial, [cycleA, cycleB])));
    Check(db.ReadRevisions(WorkspaceEpochs.Initial).Count == 1);
    return Task.CompletedTask;
}

Task LocalRestore()
{
    var db = NewDb();
    var previous = new TodoUseCases(db, TimeProvider.System).Create(TodoKind.Action, "旧待办");
    var incoming = MakeRestore([WorkspaceEpochs.Initial]);
    Reject<InvalidDataException>(() => db.ActivateRestore(WorkspaceEpochs.Initial,
        incoming.Marker with { SnapshotSha256 = new string('0', 64) }, incoming.Snapshot, RestoreActivation.LocalOnly));
    Check(db.ReadActiveEpoch() == WorkspaceEpochs.Initial && !db.IsSyncPaused());
    db.ActivateRestore(WorkspaceEpochs.Initial, incoming.Marker, incoming.Snapshot, RestoreActivation.LocalOnly);
    Check(db.IsSyncPaused() && db.ReadActiveEpoch() == incoming.Marker.Id && db.ReadPendingRestores().Count == 0);
    Check(db.ReadPending(WorkspaceEpochs.Initial).Single().Id == previous.RevisionId);
    var other = MakeRestore([WorkspaceEpochs.Initial]);
    Reject<LocalStateChangedException>(() => db.StageRemoteRestore(other.Marker, other.Snapshot));
    return Task.CompletedTask;
}

async Task SharedRestore()
{
    var computer = NewDb();
    var phone = NewDb();
    var pending = new TodoUseCases(phone, TimeProvider.System).Create(TodoKind.Action, "未同步待办");
    var replacement = MakeRestore([WorkspaceEpochs.Initial]);
    computer.ActivateRestore(WorkspaceEpochs.Initial, replacement.Marker, replacement.Snapshot,
        RestoreActivation.PublishShared);
    var queued = computer.ReadPendingRestores().Single();
    var cloud = new InMemoryChangeStorage();
    await cloud.PutRestoreAsync(queued.Marker, queued.Snapshot, default);
    computer.AcknowledgeRestore(queued.Marker.Id);
    Check(computer.ReadPendingRestores().Count == 0);
    var marker = (await cloud.ListRestoresAsync(default)).Single();
    var bytes = (await cloud.GetRestoreSnapshotAsync(marker.Id, default))!.Value;
    phone.StageRemoteRestore(marker, bytes);
    phone.ActivateRestore(WorkspaceEpochs.Initial, marker, bytes, RestoreActivation.ApplyShared);
    Check(phone.ReadPendingRestores().Count == 0 && phone.ReadPending(marker.Id).Count == 0);
    Check(phone.ReadPending(WorkspaceEpochs.Initial).Single().Id == pending.RevisionId);
    Check(WorkspaceEpochs.Classify(WorkspaceEpochs.Initial, marker.Id, phone.ReadRestoreMarkers()) ==
        EpochDisposition.LocalRecovery);
}

Task ConcurrentRestores()
{
    var db = NewDb();
    var first = MakeRestore([WorkspaceEpochs.Initial]);
    var second = MakeRestore([WorkspaceEpochs.Initial]);
    db.StageRemoteRestore(first.Marker, first.Snapshot);
    db.StageRemoteRestore(second.Marker, second.Snapshot);
    var view = WorkspaceEpochs.Project(WorkspaceEpochs.Initial, db.ReadRestoreMarkers());
    Check(view.HasConflict && view.Active == WorkspaceEpochs.Initial);
    Reject<LocalStateChangedException>(() => db.ActivateRestore(WorkspaceEpochs.Initial,
        first.Marker, first.Snapshot, RestoreActivation.ApplyShared));
    var resolved = MakeRestore([first.Marker.Id, second.Marker.Id]);
    db.ActivateRestore(WorkspaceEpochs.Initial, resolved.Marker, resolved.Snapshot, RestoreActivation.PublishShared);
    Check(db.ReadActiveEpoch() == resolved.Marker.Id && db.ReadPendingRestores().Count == 1);
    return Task.CompletedTask;
}

Task RebaseSnapshot()
{
    var db = NewDb();
    var key = new RecordKey(RecordKind.Knowledge, Guid.NewGuid());
    var original = Rev(key, "before", []);
    var left = Rev(key, "first", [original.Id]);
    var right = Rev(key, "second", [original.Id]);
    var backup = new BackupPayload(WorkspaceEpochs.Initial, [original, left, right]);
    db.AcceptRemote(new ChangeBatch(1, Guid.NewGuid(), WorkspaceEpochs.Initial, backup.Revisions));
    var epoch = Guid.NewGuid();
    var replacement = RestoreSnapshots.Create(epoch, [WorkspaceEpochs.Initial], backup);
    var retry = RestoreSnapshots.Create(epoch, [WorkspaceEpochs.Initial], backup with
        { Revisions = [right, original, left] });
    Check(replacement.Snapshot.Span.SequenceEqual(retry.Snapshot.Span));
    db.ActivateRestore(WorkspaceEpochs.Initial, replacement.Marker, replacement.Snapshot, RestoreActivation.LocalOnly);
    var view = RevisionGraph.Project(epoch, key, db.ReadRevisions(epoch));
    Check(view.HasConflict && view.Heads.All(r => r.Id != left.Id && r.Id != right.Id));
    Check(view.Heads.Select(r => r.ContentJson).ToHashSet().SetEquals([left.ContentJson, right.ContentJson]));
    return Task.CompletedTask;
}

Task LocalBatches()
{
    var db = NewDb();
    var key = new RecordKey(RecordKind.Knowledge, Guid.NewGuid());
    var original = Rev(key, "base", []);
    db.AppendLocal(original);
    var newSource = Rev(new RecordKey(RecordKind.Source, Guid.NewGuid()), "source", []);
    var stale = Rev(key, "stale", []);
    Reject<LocalStateChangedException>(() => db.AppendLocalBatch([newSource, stale]));
    Check(db.ReadRevisions(WorkspaceEpochs.Initial).Count == 1);
    Check(db.ReadPending(WorkspaceEpochs.Initial).Count == 1);
    var imported = Rev(key, "imported", [original.Id]);
    db.MergeLocal(ChangeBatch.ForRevision(imported));
    db.MergeLocal(ChangeBatch.ForRevision(imported));
    Check(db.ReadPending(WorkspaceEpochs.Initial).Count == 2);
    Check(View(db, key).Heads.Single().Id == imported.Id);
    return Task.CompletedTask;
}

SqliteWorkspace NewDb() => new(Path.Combine(root.FullName, $"{Guid.NewGuid():N}.sqlite"));
static RevisionView View(SqliteWorkspace db, RecordKey key) =>
    RevisionGraph.Project(WorkspaceEpochs.Initial, key, db.ReadRevisions(WorkspaceEpochs.Initial));
static Revision Rev(RecordKey key, string text, ImmutableArray<Guid> parents) =>
    new(Guid.NewGuid(), WorkspaceEpochs.Initial, key, parents,
        $$"""{"value":"{{text}}"}""", DateTimeOffset.UnixEpoch);
static StoredRestore MakeRestore(ImmutableArray<Guid> parents)
{
    var id = Guid.NewGuid();
    var snapshot = JsonSerializer.SerializeToUtf8Bytes(
        new ChangeBatch(ChangeBatch.CurrentFormatVersion, Guid.NewGuid(), id, []),
        KnotebookJson.Default.ChangeBatch);
    return new StoredRestore(new WorkspaceEpoch(id, parents, Convert.ToHexString(SHA256.HashData(snapshot))), snapshot);
}
static void Check(bool ok)
{
    if (!ok)
        throw new InvalidOperationException("Acceptance assertion failed.");
}
static void Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
