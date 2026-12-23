using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HomeworkReminder.Desktop;

internal sealed record UpdateManifest(string Product, string Channel, string Architecture, string Version,
    string File, long Size, string Sha256);
internal sealed record SignedUpdate(UpdateManifest Manifest, byte[] Index, byte[] Signature);

internal sealed class AppUpdateFeed(string publicKey, string channel,
    Func<string, CancellationToken, Task<Stream>> open, Func<string, long>? availableBytes = null)
{
    internal const string Product = "BUCTHomeworkReminder.Desktop";
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private const long MaxPackageBytes = 2L * 1024 * 1024 * 1024;

    private const int MaxIndexBytes = 64 * 1024;
    private const int MaxSignatureBytes = 1024;

    public async Task<SignedUpdate> CheckAsync(CancellationToken token)
    {
        var index = await ReadSmallAsync("update.json", MaxIndexBytes, token).ConfigureAwait(false);
        var signature = await ReadSmallAsync("update.sig", MaxSignatureBytes, token).ConfigureAwait(false);
        return VerifyIndex(index, signature);
    }

    public SignedUpdate VerifyIndex(byte[] index, byte[] signature)
    {
        if (index.Length is 0 or > MaxIndexBytes || signature.Length is 0 or > MaxSignatureBytes)
            throw new IOException("更新索引或签名大小无效。");
        using var verifier = RSA.Create();
        try
        {
            verifier.ImportFromPem(publicKey);
            if (verifier.KeySize < 2048 || !verifier.VerifyData(index, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                throw new IOException("更新索引签名无效。");
        }
        catch (Exception error) when (error is CryptographicException or ArgumentException)
        {
            throw new IOException("更新签名或发布公钥无效。", error);
        }

        UpdateManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<UpdateManifest>(index, Json); }
        catch (JsonException error) { throw new IOException("更新索引格式无效。", error); }
        if (manifest is null) throw new IOException("更新索引为空。");
        Validate(manifest);
        return new SignedUpdate(manifest, index, signature);
    }

    public async Task<string> DownloadAsync(UpdateManifest update, string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Validate(update);
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, update.File);
        if (await VerifyPackageAsync(update, target, token).ConfigureAwait(false)) return target;
        File.Delete(target);
        var free = availableBytes?.Invoke(directory) ?? new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace;
        if (free < update.Size * 4 + 64 * 1024 * 1024) throw new IOException("更新包所在磁盘空间不足。");

        var partial = target + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            await using var source = await open(update.File, token).ConfigureAwait(false);
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    total += count;
                    if (total > update.Size) throw new IOException("下载内容超过签名索引中的大小。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
                if (total != update.Size || !HashMatches(update, hash.GetHashAndReset()))
                    throw new IOException("更新包的大小或 SHA-256 与签名索引不一致。");
            }
            token.ThrowIfCancellationRequested();
            File.Move(partial, target);
            return target;
        }
        finally { File.Delete(partial); }
    }

    public static async Task<bool> VerifyPackageAsync(UpdateManifest update, string path, CancellationToken token)
    {
        if (!File.Exists(path)) return false;
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        return input.Length == update.Size && HashMatches(update, await SHA256.HashDataAsync(input, token).ConfigureAwait(false));
    }

    private static bool HashMatches(UpdateManifest update, byte[] hash) =>
        Convert.ToHexStringLower(hash).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase);

    private void Validate(UpdateManifest update)
    {
        if (update.Product != Product || update.Channel != channel || update.Architecture != "win-x64")
            throw new IOException("更新包与本机产品、发布频道或架构不匹配。");
        if (update.Version is not { Length: > 0 and <= 64 } version ||
            !Regex.IsMatch(version, @"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z") ||
            update.File != $"{Product}-{version}-full.nupkg" || update.Size is <= 0 or > MaxPackageBytes ||
            update.Sha256 is not { Length: 64 } sha || !sha.All(Uri.IsHexDigit))
            throw new IOException("更新版本、文件名、大小或摘要无效。");
    }

    private async Task<byte[]> ReadSmallAsync(string name, int limit, CancellationToken token)
    {
        await using var source = await open(name, token).ConfigureAwait(false);
        var buffer = new byte[limit + 1];
        var count = await source.ReadAtLeastAsync(buffer, buffer.Length, false, token).ConfigureAwait(false);
        if (count > limit) throw new IOException("更新索引或签名超过允许大小。");
        return buffer[..count];
    }
}
