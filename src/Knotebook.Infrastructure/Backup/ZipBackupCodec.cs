using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Knotebook.Application;
using Knotebook.Core;

namespace Knotebook.Infrastructure.Backup;

public sealed class ZipBackupCodec(TimeProvider clock) : IBackupCodec
{
    private const int MaxDataBytes = 64 * 1024 * 1024;

    public async Task WriteAsync(Stream output, BackupPayload data, CancellationToken cancellationToken)
    {
        Validate(data);
        var json = JsonSerializer.SerializeToUtf8Bytes(data, KnotebookJson.Default.BackupPayload);
        if (json.Length > MaxDataBytes)
            throw new InvalidDataException("备份超过大小上限。");
        var manifest = new BackupManifest(BackupManifest.CurrentFormatVersion, clock.GetUtcNow(),
            Convert.ToHexString(SHA256.HashData(json)));
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        await Write(zip, BackupManifest.ManifestName,
            JsonSerializer.SerializeToUtf8Bytes(manifest, KnotebookJson.Default.BackupManifest), cancellationToken);
        await Write(zip, BackupManifest.DataName, json, cancellationToken);
    }

    public async Task<BackupPayload> ReadValidatedAsync(Stream input, CancellationToken cancellationToken)
    {
        using var staged = new MemoryStream();
        await CopyBounded(input, staged, MaxDataBytes + 1024 * 1024, cancellationToken);
        staged.Position = 0;
        using var zip = new ZipArchive(staged, ZipArchiveMode.Read);
        if (zip.Entries.Count != 2)
            throw new InvalidDataException("备份文件结构不正确。");
        byte[] manifestBytes = await Read(zip, BackupManifest.ManifestName, 4096, cancellationToken);
        byte[] data = await Read(zip, BackupManifest.DataName, MaxDataBytes, cancellationToken);
        try
        {
            var manifest = JsonSerializer.Deserialize(manifestBytes, KnotebookJson.Default.BackupManifest);
            if (manifest is null || !manifest.MatchesData(data))
                throw new InvalidDataException("备份版本不受支持或数据校验失败。");
            var payload = JsonSerializer.Deserialize(data, KnotebookJson.Default.BackupPayload)
                ?? throw new InvalidDataException("备份没有数据。");
            Validate(payload);
            return payload;
        }
        catch (JsonException e) { throw new InvalidDataException("备份内容格式无效。", e); }
    }

    private static void Validate(BackupPayload payload)
    {
        if (payload.SourceEpoch == Guid.Empty || payload.Revisions.IsDefault ||
            payload.Revisions.Any(r => r is null || r.Epoch != payload.SourceEpoch))
            throw new InvalidDataException("备份中的记录世代不一致。");
        if (RevisionGraph.ProjectAll(payload.SourceEpoch, payload.Revisions).Values.Any(v => !v.Pending.IsEmpty))
            throw new InvalidDataException("备份缺少历史版本。");
    }

    private static async Task Write(ZipArchive zip, string name, byte[] bytes, CancellationToken ct)
    {
        await using var target = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        await target.WriteAsync(bytes.AsMemory(), ct);
    }

    private static async Task<byte[]> Read(ZipArchive zip, string name, int limit, CancellationToken ct)
    {
        var entry = zip.Entries.SingleOrDefault(e => e.FullName == name)
            ?? throw new InvalidDataException($"备份缺少 {name}。");
        if (entry.Length > limit)
            throw new InvalidDataException("备份条目超过大小上限。");
        await using var source = entry.Open();
        using var output = new MemoryStream();
        await CopyBounded(source, output, limit, ct);
        return output.ToArray();
    }

    private static async Task CopyBounded(Stream input, Stream output, int max, CancellationToken ct)
    {
        var buffer = new byte[32 * 1024];
        var total = 0;
        int size;
        while ((size = await input.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            total += size;
            if (total > max)
                throw new InvalidDataException("备份超过大小上限。");
            await output.WriteAsync(buffer.AsMemory(0, size), ct);
        }
    }
}
