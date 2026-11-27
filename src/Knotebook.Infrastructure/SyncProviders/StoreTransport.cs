using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Knotebook.Application;
using Knotebook.Core;

namespace Knotebook.Infrastructure.SyncProviders;

public enum CloudProvider { OneDrive, GoogleDrive, Notion }
public sealed record StoredObject(string Name, string Id);

public interface ICloudObjects
{
    Task<IReadOnlyList<StoredObject>> ListAsync(CancellationToken ct);
    Task<byte[]> ReadAsync(StoredObject item, CancellationToken ct);
    Task WriteAsync(string name, ReadOnlyMemory<byte> bytes, CancellationToken ct);
}

public sealed class CloudChangeStorage(ICloudObjects objects) : IChangeStorage
{
    private const int PageSize = 25;

    public Task PutAsync(ChangeBatch batch, CancellationToken cancellationToken)
    {
        batch.Validate();
        return PutImmutableAsync($"batch-{batch.Epoch:N}-{batch.Id:N}",
            JsonSerializer.SerializeToUtf8Bytes(batch, KnotebookJson.Default.ChangeBatch), cancellationToken);
    }

    public async Task<BatchPage> ListAsync(Guid epoch, string? cursor, CancellationToken cancellationToken)
    {
        var prefix = $"batch-{epoch:N}-";
        var names = (await objects.ListAsync(cancellationToken)).Select(o => o.Name)
            .Where(n => n.StartsWith(prefix, StringComparison.Ordinal) && n.Length == prefix.Length + 32 &&
                Guid.TryParseExact(n[prefix.Length..], "N", out _) &&
                (cursor is null || string.CompareOrdinal(n, cursor) > 0))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(PageSize + 1).ToArray();
        return new BatchPage(names.Take(PageSize).Select(n => Guid.ParseExact(n[prefix.Length..], "N")).ToArray(),
            names.Length > PageSize ? names[PageSize - 1] : null);
    }

    public async Task<ChangeBatch?> GetAsync(Guid batchId, CancellationToken cancellationToken)
    {
        var suffix = $"-{batchId:N}";
        var matches = (await objects.ListAsync(cancellationToken)).Where(x => x.Name.StartsWith("batch-") &&
            x.Name.EndsWith(suffix, StringComparison.Ordinal)).ToArray();
        if (matches.Length == 0)
            return null;
        var bytes = await ReadMatchesAsync(matches, cancellationToken);
        return JsonSerializer.Deserialize(bytes, KnotebookJson.Default.ChangeBatch)
            ?? throw new InvalidDataException("在线变更批次为空。");
    }

    public async Task PutRestoreAsync(WorkspaceEpoch marker, ReadOnlyMemory<byte> snapshot,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(marker.SnapshotSha256, Convert.ToHexString(SHA256.HashData(snapshot.Span)),
            StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("恢复快照校验失败。");
        await PutImmutableAsync($"snapshot-{marker.Id:N}", snapshot, cancellationToken);
        await PutImmutableAsync($"restore-{marker.Id:N}", JsonSerializer.SerializeToUtf8Bytes(marker),
            cancellationToken);
    }

    public async Task<IReadOnlyList<WorkspaceEpoch>> ListRestoresAsync(CancellationToken cancellationToken)
    {
        var rows = (await objects.ListAsync(cancellationToken))
            .Where(o => o.Name.StartsWith("restore-", StringComparison.Ordinal) && o.Name.Length == 40)
            .GroupBy(o => o.Name);
        var result = new List<WorkspaceEpoch>();
        foreach (var group in rows)
        {
            var bytes = await ReadMatchesAsync(group, cancellationToken);
            var marker = JsonSerializer.Deserialize<WorkspaceEpoch>(bytes)
                ?? throw new InvalidDataException("在线恢复标记为空。");
            if (group.Key != $"restore-{marker.Id:N}")
                throw new InvalidDataException("在线恢复标记的名称不一致。");
            result.Add(marker);
        }
        return result;
    }

    public async Task<ReadOnlyMemory<byte>?> GetRestoreSnapshotAsync(Guid epoch, CancellationToken cancellationToken)
    {
        var matches = (await objects.ListAsync(cancellationToken)).Where(o => o.Name == $"snapshot-{epoch:N}").ToArray();
        if (matches.Length == 0)
            return null;
        return await ReadMatchesAsync(matches, cancellationToken);
    }

    private async Task PutImmutableAsync(string name, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        var matches = (await objects.ListAsync(ct)).Where(o => o.Name == name).ToArray();
        if (matches.Length > 0)
        {
            var prior = await ReadMatchesAsync(matches, ct);
            if (!prior.AsSpan().SequenceEqual(bytes.Span))
                throw new InvalidDataException("在线记录 ID 已被不同内容使用。");
            return;
        }
        await objects.WriteAsync(name, bytes, ct);
    }

    private async Task<byte[]> ReadMatchesAsync(IEnumerable<StoredObject> matches, CancellationToken ct)
    {
        byte[]? first = null;
        foreach (var item in matches)
        {
            var next = await objects.ReadAsync(item, ct);
            if (first is not null && !first.AsSpan().SequenceEqual(next))
                throw new InvalidDataException("在线同名记录内容不一致，已暂停同步。");
            first = next;
        }
        return first ?? throw new InvalidDataException("在线记录不存在。");
    }
}

public sealed class CloudConnectionFactory(HttpClient client, ISecretStore secrets)
{
    private readonly SemaphoreSlim _credentials = new(1, 1);
    public static string SecretKey(CloudProvider provider) => $"knotebook.cloud.{provider}";
    public static string RefreshKey(CloudProvider provider) => $"{SecretKey(provider)}.refresh";
    public static string ClientSecretKey(CloudProvider provider) => $"{SecretKey(provider)}.clientSecret";

    public async Task<IChangeStorage> ConnectAsync(CloudProvider provider, string notionDataSource,
        string clientId, CancellationToken ct)
    {
        var token = await AccessTokenAsync(provider, clientId, ct);
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("请先配置同步服务的访问凭据。");
        ICloudObjects transport = provider switch
        {
            CloudProvider.OneDrive => new OneDriveObjects(client, token),
            CloudProvider.GoogleDrive => new GoogleDriveObjects(client, token),
            CloudProvider.Notion => new NotionObjects(client, token, notionDataSource),
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        return new CloudChangeStorage(transport);
    }

    private async Task<string?> AccessTokenAsync(CloudProvider provider, string clientId, CancellationToken ct)
    {
        await _credentials.WaitAsync(ct);
        try
        {
            var refresh = provider == CloudProvider.Notion || string.IsNullOrWhiteSpace(clientId) ? null :
                await secrets.GetAsync(RefreshKey(provider));
            if (string.IsNullOrWhiteSpace(refresh))
                return await secrets.GetAsync(SecretKey(provider));
            var fields = new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["refresh_token"] = refresh,
                ["grant_type"] = "refresh_token"
            };
            if (provider == CloudProvider.GoogleDrive &&
                await secrets.GetAsync(ClientSecretKey(provider)) is { Length: > 0 } secret)
                fields["client_secret"] = secret;
            var endpoint = provider == CloudProvider.OneDrive
                ? "https://login.microsoftonline.com/consumers/oauth2/v2.0/token"
                : "https://oauth2.googleapis.com/token";
            using var form = new FormUrlEncodedContent(fields);
            using var response = await client.PostAsync(endpoint, form, ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"同步授权续期失败（HTTP {(int)response.StatusCode}），请重新配置凭据。");
            using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            if (result.RootElement.TryGetProperty("refresh_token", out var next) &&
                next.GetString() is { Length: > 0 } rotated)
                await secrets.SetAsync(RefreshKey(provider), rotated);
            return result.RootElement.GetProperty("access_token").GetString();
        }
        finally { _credentials.Release(); }
    }
}

internal abstract class RestObjects(HttpClient http, string token) : ICloudObjects
{
    protected async Task<byte[]> SendAsync(HttpMethod method, string url, HttpContent? content, CancellationToken ct,
        string? notionVersion = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (notionVersion is not null)
            request.Headers.TryAddWithoutValidation("Notion-Version", notionVersion);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"存储请求返回 HTTP {(int)response.StatusCode}。", null, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    protected static ByteArrayContent Binary(ReadOnlyMemory<byte> bytes)
    {
        var content = new ByteArrayContent(bytes.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    protected static StringContent Json(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");
    protected static string Esc(string value) => Uri.EscapeDataString(value);
    public abstract Task<IReadOnlyList<StoredObject>> ListAsync(CancellationToken ct);
    public abstract Task<byte[]> ReadAsync(StoredObject item, CancellationToken ct);
    public abstract Task WriteAsync(string name, ReadOnlyMemory<byte> bytes, CancellationToken ct);
}
