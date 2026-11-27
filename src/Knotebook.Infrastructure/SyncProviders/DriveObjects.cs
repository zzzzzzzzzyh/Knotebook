using System.Text.Json;

namespace Knotebook.Infrastructure.SyncProviders;

internal sealed class OneDriveObjects(HttpClient http, string token) : RestObjects(http, token)
{
    private const string Drive = "https://graph.microsoft.com/v1.0/me/drive";
    private string? _root;

    public override async Task<IReadOnlyList<StoredObject>> ListAsync(CancellationToken ct)
    {
        var result = new List<StoredObject>();
        string? url = $"{Drive}/items/{Esc(await RootAsync(ct))}/children?$select=id,name,file";
        while (url is not null)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var next) || next.Scheme != "https" ||
                next.Host != "graph.microsoft.com")
                throw new InvalidDataException("OneDrive 的分页地址无效。");
            using var doc = JsonDocument.Parse(await SendAsync(HttpMethod.Get, url, null, ct));
            foreach (var item in doc.RootElement.GetProperty("value").EnumerateArray())
                if (item.TryGetProperty("file", out _))
                    result.Add(new StoredObject(item.GetProperty("name").GetString()!, item.GetProperty("id").GetString()!));
            url = doc.RootElement.TryGetProperty("@odata.nextLink", out var link) ? link.GetString() : null;
        }
        return result;
    }

    public override Task<byte[]> ReadAsync(StoredObject item, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, $"{Drive}/items/{Esc(item.Id)}/content", null, ct);

    public override async Task WriteAsync(string name, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        await SendAsync(HttpMethod.Put, $"{Drive}/items/{Esc(await RootAsync(ct))}:/{Esc(name)}:/content",
            Binary(bytes), ct);
    }

    private async Task<string> RootAsync(CancellationToken ct)
    {
        if (_root is not null)
            return _root;
        using var json = JsonDocument.Parse(await SendAsync(HttpMethod.Get, $"{Drive}/special/approot", null, ct));
        return _root = json.RootElement.GetProperty("id").GetString()
            ?? throw new InvalidDataException("OneDrive 应用目录不存在。");
    }
}

internal sealed class GoogleDriveObjects(HttpClient http, string token) : RestObjects(http, token)
{
    private const string Drive = "https://www.googleapis.com/drive/v3/files";

    public override async Task<IReadOnlyList<StoredObject>> ListAsync(CancellationToken ct)
    {
        var result = new List<StoredObject>();
        string? page = null;
        do
        {
            var url = $"{Drive}?spaces=appDataFolder&q=trashed%3Dfalse&fields=nextPageToken,files(id,name)&pageSize=1000";
            if (page is not null)
                url += $"&pageToken={Esc(page)}";
            using var doc = JsonDocument.Parse(await SendAsync(HttpMethod.Get, url, null, ct));
            foreach (var item in doc.RootElement.GetProperty("files").EnumerateArray())
                result.Add(new StoredObject(item.GetProperty("name").GetString()!, item.GetProperty("id").GetString()!));
            page = doc.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
        } while (page is not null);
        return result;
    }

    public override Task<byte[]> ReadAsync(StoredObject item, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, $"{Drive}/{Esc(item.Id)}?alt=media", null, ct);

    public override async Task WriteAsync(string name, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        using var request = new MultipartContent("related");
        request.Add(Json(new { name, parents = new[] { "appDataFolder" } }));
        request.Add(Binary(bytes));
        await SendAsync(HttpMethod.Post, "https://www.googleapis.com/upload/drive/v3/files?uploadType=multipart",
            request, ct);
    }
}
