using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Knotebook.Core;

public enum RecordKind { Topic = 1, Knowledge = 2, Source = 3, Todo = 4 }
public enum TodoKind { Action = 1, LongTerm = 2 }

public readonly record struct RecordKey(RecordKind Kind, Guid Id);
public sealed record Topic(Guid Id, Guid? ParentId, string Title);
public sealed record SourceText(Guid Id, string Text, string? Url);
public sealed record KnowledgePoint(Guid Id, Guid? TopicId, Guid? SourceId, string Title, string Content);

public sealed record TodoItem(Guid Id, TodoKind Kind, string Title, DateOnly? DueDate, DateTimeOffset? CompletedAt)
{
    public bool IsArchived => CompletedAt is not null;

    public static TodoItem Create(Guid id, TodoKind kind, string title, DateOnly? dueDate)
    {
        if (id == Guid.Empty || !Enum.IsDefined(kind) || string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("A task requires an ID, kind and title.");
        if (kind == TodoKind.Action && dueDate is not null)
            throw new ArgumentException("Due dates are available on long-term tasks.");
        return new TodoItem(id, kind, title.Trim(), dueDate, null);
    }
}

public sealed record Revision(
    Guid Id, Guid Epoch, RecordKey Key, ImmutableArray<Guid> Parents,
    string? ContentJson, DateTimeOffset CreatedAt)
{
    [JsonIgnore]
    public bool IsDeletion => ContentJson is null;
}

public sealed record ChangeBatch(int FormatVersion, Guid Id, Guid Epoch, ImmutableArray<Revision> Revisions)
{
    public const int CurrentFormatVersion = 1;

    public static ChangeBatch ForRevision(Revision revision) =>
        new(CurrentFormatVersion, revision.Id, revision.Epoch, [revision]);

    public void Validate(bool allowEmpty = false)
    {
        if (FormatVersion != CurrentFormatVersion || Id == Guid.Empty || Epoch == Guid.Empty ||
            Revisions.IsDefault || (!allowEmpty && Revisions.IsEmpty))
            throw new InvalidDataException("Unsupported or empty change batch.");
        foreach (var revision in Revisions)
        {
            if (revision is null || revision.Epoch != Epoch)
                throw new InvalidDataException("A change batch must contain revisions of a single epoch.");
        }
        RevisionGraph.ValidateSet(Revisions);
    }
}

public sealed record BackupManifest(int FormatVersion, DateTimeOffset ExportedAt, string DataSha256)
{
    public const int CurrentFormatVersion = 1;
    public const string ManifestName = "manifest.json";
    public const string DataName = "data.json";

    public bool MatchesData(ReadOnlySpan<byte> bytes)
    {
        if (FormatVersion != CurrentFormatVersion || DataSha256 is not { Length: 64 })
            return false;
        return string.Equals(DataSha256, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record BackupPayload(Guid SourceEpoch, ImmutableArray<Revision> Revisions);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TodoItem))]
[JsonSerializable(typeof(Topic))]
[JsonSerializable(typeof(SourceText))]
[JsonSerializable(typeof(KnowledgePoint))]
[JsonSerializable(typeof(Revision))]
[JsonSerializable(typeof(ChangeBatch))]
[JsonSerializable(typeof(BackupManifest))]
[JsonSerializable(typeof(BackupPayload))]
public sealed partial class KnotebookJson : JsonSerializerContext;
