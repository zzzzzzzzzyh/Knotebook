using System.Security.Cryptography;
using System.Text.Json;

namespace Knotebook.Infrastructure.SyncProviders;

internal sealed class NotionObjects : RestObjects
{
    private const string Root = "https://api.notion.com/v1";
    private const string Version = "2025-09-03";
    private const int PartBytes = 96 * 1024;
    private const int MaxBytes = 64 * 1024 * 1024;
    private readonly Guid _dataSource;
    private string? _titleProperty;

    public NotionObjects(HttpClient http, string token, string dataSource) : base(http, token)
    {
        if (!Guid.TryParse(dataSource, out _dataSource))
            throw new InvalidOperationException("请填写 Notion 数据源 ID。");
    }

    public override async Task<IReadOnlyList<StoredObject>> ListAsync(CancellationToken ct) =>
        (await QueryAsync(ct)).Where(o => !o.Name.StartsWith("part-", StringComparison.Ordinal)).ToArray();

    public override async Task<byte[]> ReadAsync(StoredObject item, CancellationToken ct)
    {
        var bytes = await ReadPageAsync(item.Id, ct);
        using var manifest = JsonDocument.Parse(bytes);
        var size = manifest.RootElement.GetProperty("size").GetInt32();
        var hash = manifest.RootElement.GetProperty("sha256").GetString();
        if (size < 0 || size > MaxBytes || hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("Notion 对象清单无效。");
        var pages = await QueryAsync(ct);
        using var data = new MemoryStream(size);
        for (var index = 0; index < (size + PartBytes - 1) / PartBytes; index++)
        {
            var name = PartName(item.Name, hash, index);
            var matches = pages.Where(row => row.Name == name).ToArray();
            if (matches.Length == 0)
                throw new InvalidDataException("Notion 对象的分块尚未传完。");
            byte[]? first = null;
            foreach (var match in matches)
            {
                var part = await ReadPageAsync(match.Id, ct);
                if (first is not null && !first.AsSpan().SequenceEqual(part))
                    throw new InvalidDataException("Notion 的同名分块内容不同。");
                first = part;
            }
            if (first!.Length != Math.Min(PartBytes, size - (int)data.Length))
                throw new InvalidDataException("Notion 分块长度不一致。");
            data.Write(first);
        }
        var result = data.ToArray();
        if (result.Length != size || !string.Equals(hash, Convert.ToHexString(SHA256.HashData(result)),
            StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Notion 的对象内容校验失败。");
        return result;
    }

    public override async Task WriteAsync(string name, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (bytes.Length > MaxBytes)
            throw new InvalidOperationException("Notion 同步对象超过 64 MB。");
        var hash = Convert.ToHexString(SHA256.HashData(bytes.Span));
        var existing = (await QueryAsync(ct)).Select(page => page.Name).ToHashSet();
        var index = 0;
        for (var offset = 0; offset < bytes.Length; offset += PartBytes)
        {
            var partName = PartName(name, hash, index++);
            if (!existing.Contains(partName))
                await WritePageAsync(partName, bytes.Slice(offset, Math.Min(PartBytes, bytes.Length - offset)), ct);
        }
        await WritePageAsync(name, JsonSerializer.SerializeToUtf8Bytes(new { size = bytes.Length, sha256 = hash }), ct);
    }

    private async Task<IReadOnlyList<StoredObject>> QueryAsync(CancellationToken ct)
    {
        var pages = new List<StoredObject>();
        string? cursor = null;
        do
        {
            using var body = cursor is null ? Json(new { page_size = 100 }) :
                Json(new { page_size = 100, start_cursor = cursor });
            using var doc = JsonDocument.Parse(await SendAsync(HttpMethod.Post,
                $"{Root}/data_sources/{_dataSource:D}/query", body, ct, Version));
            foreach (var item in doc.RootElement.GetProperty("results").EnumerateArray())
            {
                if (!item.TryGetProperty("properties", out var properties))
                    continue;
                foreach (var prop in properties.EnumerateObject().Where(p =>
                    p.Value.TryGetProperty("type", out var kind) && kind.GetString() == "title"))
                {
                    var name = string.Concat(prop.Value.GetProperty("title").EnumerateArray()
                        .Select(x => x.GetProperty("plain_text").GetString()));
                    pages.Add(new StoredObject(name, item.GetProperty("id").GetString()!));
                    break;
                }
            }
            cursor = Next(doc);
        } while (cursor is not null);
        return pages;
    }

    private async Task<byte[]> ReadPageAsync(string id, CancellationToken ct)
    {
        var parts = new System.Text.StringBuilder();
        string? cursor = null;
        do
        {
            var url = $"{Root}/blocks/{Esc(id)}/children?page_size=100";
            if (cursor is not null)
                url += $"&start_cursor={Esc(cursor)}";
            using var page = JsonDocument.Parse(await SendAsync(HttpMethod.Get, url, null, ct, Version));
            foreach (var item in page.RootElement.GetProperty("results").EnumerateArray())
                if (item.TryGetProperty("paragraph", out var paragraph))
                    foreach (var text in paragraph.GetProperty("rich_text").EnumerateArray())
                    {
                        parts.Append(text.GetProperty("plain_text").GetString());
                        if (parts.Length > 2 * PartBytes)
                            throw new InvalidDataException("Notion 分块超过最大长度。");
                    }
            cursor = Next(page);
        } while (cursor is not null);
        return Convert.FromBase64String(parts.ToString());
    }

    private async Task WritePageAsync(string name, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        var encoded = Convert.ToBase64String(bytes.Span);
        var children = Enumerable.Range(0, (encoded.Length + 1799) / 1800).Select(index => new
        {
            @object = "block",
            type = "paragraph",
            paragraph = new { rich_text = new[] { Text(encoded.Substring(index * 1800,
                Math.Min(1800, encoded.Length - index * 1800))) } }
        }).ToArray();
        await SendAsync(HttpMethod.Post, $"{Root}/pages", Json(new
        {
            parent = new { type = "data_source_id", data_source_id = _dataSource },
            properties = new Dictionary<string, object>
            {
                [await GetTitlePropertyAsync(ct)] = new { title = new[] { Text(name) } }
            },
            children
        }), ct, Version);
    }

    private async Task<string> GetTitlePropertyAsync(CancellationToken ct)
    {
        if (_titleProperty is not null)
            return _titleProperty;
        using var schema = JsonDocument.Parse(await SendAsync(HttpMethod.Get,
            $"{Root}/data_sources/{_dataSource:D}", null, ct, Version));
        foreach (var property in schema.RootElement.GetProperty("properties").EnumerateObject())
            if (property.Value.TryGetProperty("type", out var type) && type.GetString() == "title")
                return _titleProperty = property.Name;
        throw new InvalidDataException("Notion 数据源缺少标题列。");
    }

    private static object Text(string content) => new { type = "text", text = new { content } };
    private static string PartName(string name, string hash, int index) => $"part-{name}-{hash}-{index}";
    private static string? Next(JsonDocument doc) => doc.RootElement.GetProperty("has_more").GetBoolean()
        ? doc.RootElement.GetProperty("next_cursor").GetString() : null;
}
