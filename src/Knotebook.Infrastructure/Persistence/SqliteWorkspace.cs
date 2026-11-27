using System.Security.Cryptography;
using System.Text.Json;
using Knotebook.Application;
using Knotebook.Core;
using Microsoft.Data.Sqlite;

namespace Knotebook.Infrastructure.Persistence;

public sealed class SqliteWorkspace : ILocalWorkspace
{
    private readonly string _connectionString;

    public SqliteWorkspace(string path)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path, ForeignKeys = true, DefaultTimeout = 10, Pooling = false
        }.ToString();
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var version = Command(db, transaction, "PRAGMA user_version");
        switch ((long)version.ExecuteScalar()!)
        {
            case 0:
                using (var migration = Command(db, transaction, """
                    CREATE TABLE workspace (
                        id INTEGER PRIMARY KEY CHECK (id = 1), epoch TEXT NOT NULL,
                        sync_paused INTEGER NOT NULL CHECK (sync_paused IN (0, 1)));
                    INSERT INTO workspace VALUES (1, $initial, 0);
                    CREATE TABLE revisions (
                        id TEXT PRIMARY KEY, epoch TEXT NOT NULL, kind INTEGER NOT NULL,
                        record_id TEXT NOT NULL, envelope TEXT NOT NULL);
                    CREATE INDEX revisions_by_epoch_kind ON revisions (epoch, kind, record_id);
                    CREATE TABLE outbox (revision_id TEXT PRIMARY KEY REFERENCES revisions(id));
                    CREATE TABLE restores (
                        epoch TEXT PRIMARY KEY, parents TEXT NOT NULL, sha256 TEXT NOT NULL,
                        snapshot BLOB NOT NULL, pending INTEGER NOT NULL CHECK (pending IN (0, 1)));
                    PRAGMA user_version = 1;
                    """, ("$initial", Format(WorkspaceEpochs.Initial))))
                    migration.ExecuteNonQuery();
                break;
            case 1:
                break;
            default:
                throw new InvalidDataException("Unsupported Knotebook database version.");
        }
        transaction.Commit();
    }

    public Guid ReadActiveEpoch()
    {
        using var db = Open();
        return ReadEpoch(db, null);
    }

    public bool IsSyncPaused()
    {
        using var db = Open();
        return ReadPaused(db, null);
    }

    public IReadOnlyList<Revision> ReadRevisions(Guid epoch, RecordKind? kind = null)
    {
        using var db = Open();
        return Read(db, null, """
            SELECT envelope FROM revisions WHERE epoch = $epoch AND ($kind IS NULL OR kind = $kind)
            ORDER BY id
            """, ("$epoch", Format(epoch)), ("$kind", kind is null ? null : (int)kind));
    }

    public void AppendLocal(Revision revision) => AppendLocalBatch([revision]);

    public void AppendLocalBatch(IReadOnlyList<Revision> revisions)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        var epoch = ReadEpoch(db, transaction);
        foreach (var revision in revisions)
        {
            if (revision.Epoch != epoch)
                throw new LocalStateChangedException();
            var history = Read(db, transaction, """
                SELECT envelope FROM revisions
                WHERE epoch = $epoch AND kind = $kind AND record_id = $record
                """, ("$epoch", Format(epoch)), ("$kind", (int)revision.Key.Kind),
                ("$record", Format(revision.Key.Id)));
            RevisionGraph.Project(epoch, revision.Key, [revision]);
            var view = RevisionGraph.Project(epoch, revision.Key, history);
            if (view.Pending.Length > 0 || !view.Heads.Select(r => r.Id).Order().SequenceEqual(revision.Parents.Order()))
                throw new LocalStateChangedException();
            RevisionGraph.Project(epoch, revision.Key, history.Append(revision));
            Insert(db, transaction, revision);
            Enqueue(db, transaction, revision.Id);
        }
        transaction.Commit();
    }

    public void AcceptRemote(ChangeBatch batch)
    {
        batch.Validate();
        using var db = Open();
        using var transaction = db.BeginTransaction();
        if (batch.Epoch != ReadEpoch(db, transaction) || ReadPaused(db, transaction))
            throw new LocalStateChangedException();
        InsertBatch(db, transaction, batch);
        transaction.Commit();
    }

    public void MergeLocal(ChangeBatch batch)
    {
        batch.Validate();
        using var db = Open();
        using var transaction = db.BeginTransaction();
        if (batch.Epoch != ReadEpoch(db, transaction))
            throw new LocalStateChangedException();
        InsertBatch(db, transaction, batch, enqueueNew: true);
        transaction.Commit();
    }

    public IReadOnlyList<Revision> ReadPending(Guid epoch)
    {
        using var db = Open();
        return Read(db, null, """
            SELECT r.envelope FROM outbox o JOIN revisions r ON r.id = o.revision_id
            WHERE r.epoch = $epoch ORDER BY r.id
            """, ("$epoch", Format(epoch)));
    }

    public void Acknowledge(Guid epoch, IReadOnlyCollection<Guid> revisionIds)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        foreach (var id in revisionIds)
        {
            using var ack = Command(db, transaction, """
                DELETE FROM outbox WHERE revision_id IN (
                    SELECT id FROM revisions WHERE id = $id AND epoch = $epoch)
                """, ("$id", Format(id)), ("$epoch", Format(epoch)));
            ack.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void StageRemoteRestore(WorkspaceEpoch marker, ReadOnlyMemory<byte> snapshot)
    {
        var bytes = snapshot.ToArray();
        VerifySnapshot(marker, bytes);
        using var db = Open();
        using var transaction = db.BeginTransaction();
        if (ReadPaused(db, transaction))
            throw new LocalStateChangedException();
        WorkspaceEpochs.Project(ReadEpoch(db, transaction), ReadRestores(db, transaction).Append(marker));
        UpsertRestore(db, transaction, marker, bytes, pending: false);
        transaction.Commit();
    }

    public IReadOnlyList<WorkspaceEpoch> ReadRestoreMarkers()
    {
        using var db = Open();
        return ReadRestores(db, null);
    }

    public StoredRestore? ReadRestore(Guid epoch)
    {
        using var db = Open();
        using var query = Command(db, null, "SELECT epoch, parents, sha256, snapshot FROM restores WHERE epoch = $epoch",
            ("$epoch", Format(epoch)));
        using var reader = query.ExecuteReader();
        return reader.Read() ? new StoredRestore(ReadMarker(reader), (byte[])reader.GetValue(3)) : null;
    }

    public IReadOnlyList<StoredRestore> ReadPendingRestores()
    {
        using var db = Open();
        using var query = Command(db, null, """
            SELECT epoch, parents, sha256, snapshot FROM restores
            WHERE pending = 1 AND (SELECT sync_paused FROM workspace WHERE id = 1) = 0 ORDER BY epoch
            """);
        using var reader = query.ExecuteReader();
        var result = new List<StoredRestore>();
        while (reader.Read())
            result.Add(new StoredRestore(ReadMarker(reader), (byte[])reader.GetValue(3)));
        return result;
    }

    public void AcknowledgeRestore(Guid epoch)
    {
        using var db = Open();
        using var ack = Command(db, null, "UPDATE restores SET pending = 0 WHERE epoch = $epoch",
            ("$epoch", Format(epoch)));
        ack.ExecuteNonQuery();
    }

    public void ActivateRestore(Guid expectedEpoch, WorkspaceEpoch marker, ReadOnlyMemory<byte> snapshot,
        RestoreActivation activation, IReadOnlySet<Guid>? expectedRevisions = null)
    {
        if (!Enum.IsDefined(activation))
            throw new ArgumentOutOfRangeException(nameof(activation));
        var bytes = snapshot.ToArray();
        var verified = VerifySnapshot(marker, bytes);
        using var db = Open();
        using var transaction = db.BeginTransaction();
        if (marker.Id == expectedEpoch || ReadEpoch(db, transaction) != expectedEpoch ||
            (ReadPaused(db, transaction) && activation != RestoreActivation.LocalOnly))
            throw new LocalStateChangedException();
        if (expectedRevisions is not null && !expectedRevisions.SetEquals(Read(db, transaction,
            "SELECT envelope FROM revisions WHERE epoch = $epoch", ("$epoch", Format(expectedEpoch))).Select(r => r.Id)))
            throw new LocalStateChangedException();
        var existing = ReadRestores(db, transaction);
        var view = WorkspaceEpochs.Project(expectedEpoch, existing.Append(marker));
        if (view.Active != marker.Id || view.HasConflict || !view.Pending.IsEmpty)
            throw new LocalStateChangedException();
        InsertBatch(db, transaction, verified);
        UpsertRestore(db, transaction, marker, bytes, activation == RestoreActivation.PublishShared);
        using var save = Command(db, transaction, """
            UPDATE workspace SET epoch = $epoch, sync_paused = $paused WHERE id = 1;
            """, ("$epoch", Format(marker.Id)), ("$paused", activation == RestoreActivation.LocalOnly ? 1 : 0));
        save.ExecuteNonQuery();
        transaction.Commit();
    }

    private static ChangeBatch VerifySnapshot(WorkspaceEpoch marker, byte[] bytes)
    {
        var batch = JsonSerializer.Deserialize(bytes, KnotebookJson.Default.ChangeBatch);
        if (batch is null || batch.Epoch != marker.Id ||
            !string.Equals(marker.SnapshotSha256, Convert.ToHexString(SHA256.HashData(bytes)),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Restore snapshot verification failed.");
        batch.Validate(allowEmpty: true);
        if (RevisionGraph.ProjectAll(marker.Id, batch.Revisions).Values.Any(view => !view.Pending.IsEmpty))
            throw new InvalidDataException("A restore snapshot is missing prior revisions.");
        return batch;
    }

    private static void UpsertRestore(SqliteConnection db, SqliteTransaction transaction, WorkspaceEpoch marker,
        byte[] bytes, bool pending)
    {
        using var save = Command(db, transaction, """
            INSERT INTO restores VALUES ($epoch, $parents, $hash, $snapshot, $pending)
            ON CONFLICT(epoch) DO UPDATE SET pending = MAX(pending, excluded.pending)
            """, ("$epoch", Format(marker.Id)), ("$parents", string.Join(",", marker.Parents.Select(Format))),
            ("$hash", marker.SnapshotSha256), ("$snapshot", bytes), ("$pending", pending ? 1 : 0));
        save.ExecuteNonQuery();
    }

    private static void InsertBatch(SqliteConnection db, SqliteTransaction transaction, ChangeBatch batch,
        bool enqueueNew = false)
    {
        foreach (var revision in batch.Revisions)
        {
            var prior = Read(db, transaction, "SELECT envelope FROM revisions WHERE id = $id",
                ("$id", Format(revision.Id)));
            if (prior.Count == 0)
            {
                Insert(db, transaction, revision);
                if (enqueueNew)
                    Enqueue(db, transaction, revision.Id);
            }
            else if (!RevisionGraph.SameRevision(prior[0], revision))
                throw new InvalidDataException("A durable revision ID was reused.");
        }
        var all = Read(db, transaction, "SELECT envelope FROM revisions");
        RevisionGraph.ProjectAll(batch.Epoch, all);
    }

    private static List<WorkspaceEpoch> ReadRestores(SqliteConnection db, SqliteTransaction? transaction)
    {
        using var query = Command(db, transaction, "SELECT epoch, parents, sha256 FROM restores");
        using var reader = query.ExecuteReader();
        var result = new List<WorkspaceEpoch>();
        while (reader.Read())
            result.Add(ReadMarker(reader));
        return result;
    }

    private static WorkspaceEpoch ReadMarker(SqliteDataReader reader) =>
        new(Guid.Parse(reader.GetString(0)), [.. reader.GetString(1).Split(',').Select(Guid.Parse)],
            reader.GetString(2));

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private static Guid ReadEpoch(SqliteConnection db, SqliteTransaction? transaction)
    {
        using var query = Command(db, transaction, "SELECT epoch FROM workspace WHERE id = 1");
        return Guid.Parse((string)query.ExecuteScalar()!);
    }

    private static bool ReadPaused(SqliteConnection db, SqliteTransaction? transaction)
    {
        using var query = Command(db, transaction, "SELECT sync_paused FROM workspace WHERE id = 1");
        return (long)query.ExecuteScalar()! == 1;
    }

    private static List<Revision> Read(SqliteConnection db, SqliteTransaction? transaction,
        string sql, params (string Key, object? Value)[] parameters)
    {
        using var query = Command(db, transaction, sql, parameters);
        using var reader = query.ExecuteReader();
        var result = new List<Revision>();
        while (reader.Read())
            result.Add(JsonSerializer.Deserialize(reader.GetString(0), KnotebookJson.Default.Revision)
                ?? throw new InvalidDataException("Invalid stored revision."));
        return result;
    }

    private static void Insert(SqliteConnection db, SqliteTransaction transaction, Revision revision)
    {
        using var insert = Command(db, transaction, """
            INSERT INTO revisions VALUES ($id, $epoch, $kind, $record, $json)
            """, ("$id", Format(revision.Id)), ("$epoch", Format(revision.Epoch)),
            ("$kind", (int)revision.Key.Kind), ("$record", Format(revision.Key.Id)),
            ("$json", JsonSerializer.Serialize(revision, KnotebookJson.Default.Revision)));
        insert.ExecuteNonQuery();
    }

    private static void Enqueue(SqliteConnection db, SqliteTransaction transaction, Guid revisionId)
    {
        using var pending = Command(db, transaction, "INSERT INTO outbox VALUES ($id)", ("$id", Format(revisionId)));
        pending.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? transaction,
        string sql, params (string Key, object? Value)[] parameters)
    {
        var query = db.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = sql;
        foreach (var (key, value) in parameters)
            query.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return query;
    }

    private static string Format(Guid id) => id.ToString("D");
}
