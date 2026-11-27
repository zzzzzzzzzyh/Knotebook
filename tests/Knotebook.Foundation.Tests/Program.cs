using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Knotebook.Application;
using Knotebook.Core;
using Knotebook.Infrastructure.Development;
using Knotebook.Infrastructure.Backup;
using Knotebook.Infrastructure.AiProviders;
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
    ("local imports are idempotent and multi-record writes are atomic", LocalBatches),
    ("knowledge edits preserve source and reject topic cycles", KnowledgeFlow),
    ("ZIP backups round trip, merge by default, and preserve data before replacement", ZipBackup),
    ("two clients synchronize and converge after resolving", SyncFlow),
    ("both AI adapters parse structured output and discard unrecognized topic IDs", AiFlow)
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

Task KnowledgeFlow()
{
    var db = NewDb();
    var store = new KnowledgeUseCases(db, TimeProvider.System);
    var rootTopic = new Topic(Guid.NewGuid(), null, "开发");
    var child = new Topic(Guid.NewGuid(), rootTopic.Id, "安卓");
    store.SaveTopic(rootTopic, null);
    store.SaveTopic(child, null);
    var before = store.ReadCatalog();
    Reject<ArgumentException>(() => store.SaveTopic(rootTopic with { ParentId = child.Id },
        before.Topics.Single(t => t.Item.Id == rootTopic.Id).RevisionId));
    store.ImportSuggestions("完整原文", [new KnowledgeSuggestion("离线同步", "断网也能保存", child.Id, null)], false);
    var point = store.Search("断网").Single();
    Check(point.TopicId == child.Id && store.ReadSource(point.SourceId!.Value)?.Text == "完整原文");
    var row = store.ReadCatalog().Points.Single();
    store.SavePoint(row.Item with { TopicId = null }, row.RevisionId);
    Check(store.Find(point.Id)?.TopicId is null);
    store.DeletePoint(point.Id, store.ReadCatalog().Points.Single().RevisionId);
    Check(store.Find(point.Id) is null);
    return Task.CompletedTask;
}

async Task ZipBackup()
{
    var db = NewDb();
    var todos = new TodoUseCases(db, TimeProvider.System);
    var backup = new BackupUseCases(db, new ZipBackupCodec(TimeProvider.System));
    todos.Create(TodoKind.Action, "旧备份");
    using var file = new MemoryStream();
    await backup.ExportAsync(file, default);
    file.Position = 0;
    var imported = await backup.OpenAsync(file, default);
    todos.Create(TodoKind.Action, "新增项");
    var expected = backup.Capture();
    Check(backup.Preview(expected, imported, RestoreMode.Merge).Removed == 0);
    Check(backup.Preview(expected, imported, RestoreMode.LocalReplacement).Removed == 1);
    backup.Merge(imported);
    backup.Merge(imported);
    Check(todos.Read().Count == 2);
    var recovery = Path.Combine(root.FullName, "recovery");
    var retained = await backup.ReplaceAsync(expected, imported, RestoreMode.LocalReplacement, recovery, default);
    Check(File.Exists(retained) && db.IsSyncPaused() && todos.Read().Single().Item.Title == "旧备份");
    await using var preserved = File.OpenRead(retained);
    Check((await backup.OpenAsync(preserved, default)).Revisions.Length == 2);
    try
    {
        await backup.OpenAsync(new MemoryStream("not a backup"u8.ToArray()), default);
        throw new InvalidOperationException("Invalid archive was accepted.");
    }
    catch (InvalidDataException) { }
    Check(todos.Read().Single().Item.Title == "旧备份");
}

async Task SyncFlow()
{
    var computer = NewDb();
    var phone = NewDb();
    var first = new SyncUseCases(computer, TimeProvider.System);
    var second = new SyncUseCases(phone, TimeProvider.System);
    var cloud = new InMemoryChangeStorage();
    var computerTasks = new TodoUseCases(computer, TimeProvider.System);
    var phoneTasks = new TodoUseCases(phone, TimeProvider.System);
    var item = computerTasks.Create(TodoKind.Action, "初稿");
    var initialSync = await first.SynchronizeAsync(cloud, default);
    Check(initialSync.Uploaded == 1);
    await second.SynchronizeAsync(cloud, default);
    computerTasks.Edit(item.Item.Id, computerTasks.Read().Single().RevisionId, "电脑", null);
    phoneTasks.Edit(item.Item.Id, phoneTasks.Read().Single().RevisionId, "手机", null);
    await first.SynchronizeAsync(cloud, default);
    await second.SynchronizeAsync(cloud, default);
    await first.SynchronizeAsync(cloud, default);
    var conflict = first.Conflicts().Single();
    Check(conflict.Versions.Heads.Length == 2);
    var selected = conflict.Versions.Heads.Single(h =>
        JsonSerializer.Deserialize(h.ContentJson!, KnotebookJson.Default.TodoItem)?.Title == "手机");
    first.Resolve(conflict, selected.Id);
    await first.SynchronizeAsync(cloud, default);
    await second.SynchronizeAsync(cloud, default);
    Check(first.Conflicts().Count == 0 && second.Conflicts().Count == 0);
    Check(computerTasks.Read().Single().Item.Title == "手机" && phoneTasks.Read().Single().Item.Title == "手机");
}

async Task AiFlow()
{
    var existing = Guid.NewGuid();
    using var handler = new AiProbeHandler(existing);
    using var http = new HttpClient(handler);
    var organizer = new ProviderAiOrganizer(http, new TestSecrets());
    foreach (var end in new[] { (AiProvider.DeepSeek, "api.deepseek.com"), (AiProvider.OpenAI, "api.openai.com") })
    {
        var result = await organizer.OrganizeAsync(new AiConnection(end.Item1, "test-model"),
            new OrganizeRequest("测试原文", [new TopicHint(existing, "已知主题")]), default);
        Check(handler.Host == end.Item2 && result.Count == 2);
        Check(result[0].ExistingTopicId == existing && result[1].ExistingTopicId is null);
    }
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

sealed class TestSecrets : ISecretStore
{
    public Task<string?> GetAsync(string key) => Task.FromResult<string?>("local-test-only");
    public Task SetAsync(string key, string value) => Task.CompletedTask;
    public bool Remove(string key) => true;
}

sealed class AiProbeHandler(Guid existing) : HttpMessageHandler
{
    public string? Host { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Host = request.RequestUri?.Host;
        var payload = JsonSerializer.Serialize(new
        {
            points = new[]
            {
                new { title = "正常项", content = "正文", existingTopicId = existing },
                new { title = "未知主题项", content = "正文", existingTopicId = Guid.NewGuid() }
            }
        });
        var body = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = payload } } } });
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}
