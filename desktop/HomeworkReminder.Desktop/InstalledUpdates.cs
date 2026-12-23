using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace HomeworkReminder.Desktop;

internal sealed class InstalledUpdates : INotifyPropertyChanged
{
    private const string Worker = "HomeworkReminder.UpdateWorker.exe";
    private static readonly HttpClient ReleaseHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    });

    private readonly string cache;
    private readonly string program;
    private readonly string userData;
    private readonly AppUpdateFeed? feed;
    private int checking;

    private sealed record Marker(string Version, string? UpdateFeed, string? UpdatePublicKey);
    private sealed record CachedIndex(byte[] Index, byte[] Signature);
    private sealed record Handoff(bool Ready, string? Error);
    private sealed record FailedVersion(string Version, string Sha256);

    public InstalledUpdates(string program, string userData, HttpClient? http = null)
    {
        this.program = program;
        this.userData = userData;
        cache = Path.Combine(userData, "updates");
        try
        {
            using var input = File.OpenRead(Path.Combine(program, "installed-runtime.json"));
            if (input.Length > 16 * 1024) throw new IOException("安装版本配置过大。");
            var marker = JsonSerializer.Deserialize<Marker>(input, AppUpdateFeed.Json);
            CurrentVersion = marker?.Version ?? "未知";
            if (marker?.UpdateFeed is null && marker?.UpdatePublicKey is null) return;
            if (!TryEndpoint(marker?.UpdateFeed, out var endpoint) ||
                marker?.UpdatePublicKey is not { Length: > 0 and <= 8192 } key ||
                !key.TrimStart().StartsWith("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal))
                throw new IOException("发布地址或公钥配置无效。");
            using var verifier = RSA.Create();
            verifier.ImportFromPem(key);
            if (verifier.KeySize < 2048) throw new IOException("发布者公钥长度不足。");
            var client = http ?? ReleaseHttp;
            feed = new AppUpdateFeed(key, "win",
                (name, token) => client.GetStreamAsync(new Uri(endpoint!, name), token));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                                      CryptographicException or ArgumentException)
        {
            LastError = "更新发布配置无效。";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string CurrentVersion { get; } = "未知";
    public bool Configured => feed is not null;
    public string? PendingVersion { get; private set; }
    public bool CanApply => PendingVersion is not null && checking == 0 &&
        string.Equals(Path.GetFileName(program), "current", StringComparison.OrdinalIgnoreCase) &&
        File.Exists(Path.Combine(program, "..", "Update.exe")) && File.Exists(Path.Combine(program, Worker));
    public string? LastError { get; private set; }
    public string Summary
    {
        get
        {
            var summary = $"当前安装版本 {CurrentVersion}";
            if (!Configured) return summary + "\n" + (LastError ?? "本安装包未配置应用更新。");
            if (PendingVersion is { } version) summary += $"\n已下载并校验 {version}";
            if (checking != 0) return summary + "\n正在检查应用更新…";
            if (LastError is { } error) return summary + "\n最近检查失败 · " + error;
            return PendingVersion is null ? summary + "\n暂无已下载的更新。" : summary;
        }
    }

    public async Task CheckAsync(CancellationToken token)
    {
        if (feed is null || token.IsCancellationRequested || Interlocked.Exchange(ref checking, 1) != 0) return;
        Changed();
        try
        {
            var previous = await ReadCacheAsync(feed, token);
            PendingVersion = previous is not null && !FailedPreviously(previous) ? previous.Version : null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            var update = await feed.CheckAsync(deadline.Token);
            if (previous is not null && previous.Version == update.Manifest.Version &&
                (previous.Size != update.Manifest.Size ||
                 !previous.Sha256.Equals(update.Manifest.Sha256, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("同一发布版本的更新包内容发生变化，请等待发布方提供新版本。");
            if (IsNewer(update.Manifest.Version) && FailedPreviously(update.Manifest))
            {
                PendingVersion = null;
                LastError = $"版本 {update.Manifest.Version} 已回退，等待后续版本。";
                return;
            }
            if (IsNewer(update.Manifest.Version))
            {
                deadline.CancelAfter(TimeSpan.FromMinutes(5));
                await feed.DownloadAsync(update.Manifest, cache, deadline.Token);
                await SaveCacheAsync(update, deadline.Token);
                PendingVersion = update.Manifest.Version;
                if (previous is not null && previous.File != update.Manifest.File)
                    RemoveOldPackage(previous.File);
            }
            else
            {
                PendingVersion = null;
            }
            LastError = null;
        }
        catch (OperationCanceledException)
        {
            if (!token.IsCancellationRequested) LastError = "获取更新超时，请稍后重试。";
        }
        catch (HttpRequestException) { LastError = "无法访问更新发布服务，请检查网络后重试。"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LastError = error.Message;
        }
        finally
        {
            Interlocked.Exchange(ref checking, 0);
            Changed();
        }
    }

    public async Task PrepareApplyAsync(int port, string instance, CancellationToken token)
    {
        if (!CanApply || feed is null || Interlocked.Exchange(ref checking, 1) != 0)
            throw new IOException("暂无可切换的更新，请先检查。");
        Changed();
        try
        {
            var candidate = await ReadCacheAsync(feed, token);
            if (candidate is null || FailedPreviously(candidate))
                throw new IOException("缓存更新未通过重新校验，请重新检查。");
            var work = Path.Combine(cache, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            using var desktop = Process.GetCurrentProcess();
            await File.WriteAllBytesAsync(Path.Combine(work, "request.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                program, userData, port, instance,
                desktopPid = desktop.Id,
                desktopStarted = desktop.StartTime.ToUniversalTime().Ticks,
                version = candidate.Version,
                size = candidate.Size,
                sha256 = candidate.Sha256,
                package = Path.Combine(cache, candidate.File),
            }), token);
            var executable = Path.Combine(work, Worker);
            File.Copy(Path.Combine(program, Worker), executable);
            await File.WriteAllTextAsync(Path.Combine(work, "Recover.cmd"),
                "@echo off\r\nset \"DOTNET_BUNDLE_EXTRACT_BASE_DIR=%~dp0runtime\"\r\n" +
                $"\"%~dp0{Worker}\" recover \"%~dp0.\"\r\nif errorlevel 1 pause\r\n", token);
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = work,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("apply");
            start.ArgumentList.Add(work);
            start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(work, "runtime");
            using var launcher = Process.Start(start) ?? throw new IOException("无法启动应用更新器。");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(4));
            try
            {
                var handoff = Path.Combine(work, "handoff.json");
                while (!File.Exists(handoff))
                {
                    if (launcher.HasExited && !File.Exists(handoff)) throw new IOException("应用更新器启动失败。");
                    await Task.Delay(200, deadline.Token);
                }
                var result = JsonSerializer.Deserialize<Handoff>(await File.ReadAllTextAsync(handoff, deadline.Token), AppUpdateFeed.Json);
                if (result?.Ready != true) throw new IOException(result?.Error ?? "应用更新尚未准备好。");
                deadline.Token.ThrowIfCancellationRequested();
                using var accepted = File.Open(Path.Combine(work, "accepted"), FileMode.CreateNew);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new IOException("等待应用更新器准备超时。");
            }
        }
        catch (Win32Exception error) { throw new IOException("无法启动应用更新器。", error); }
        finally
        {
            Interlocked.Exchange(ref checking, 0);
            Changed();
        }
    }

    private bool FailedPreviously(UpdateManifest update)
    {
        var path = Path.Combine(cache, "failed-version.json");
        if (!File.Exists(path)) return false;
        try
        {
            var previous = JsonSerializer.Deserialize<FailedVersion>(File.ReadAllText(path), AppUpdateFeed.Json);
            return previous?.Version == update.Version && string.Equals(previous.Sha256, update.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException) { throw new IOException("无法读取上次应用更新的状态。"); }
    }

    private bool IsNewer(string version)
    {
#if INSTALLER_BUILD
        if (!Velopack.SemanticVersion.TryParse(version, out var offered) ||
            !Velopack.SemanticVersion.TryParse(CurrentVersion, out var current))
            throw new IOException("无法比较安装版本与更新版本。");
        return offered.CompareTo(current) > 0;
#else
        return false;
#endif
    }

    private async Task<UpdateManifest?> ReadCacheAsync(AppUpdateFeed source, CancellationToken token)
    {
        try
        {
            await using var input = File.OpenRead(Path.Combine(cache, "pending.json"));
            if (input.Length > 96 * 1024) return null;
            var saved = await JsonSerializer.DeserializeAsync<CachedIndex>(input, cancellationToken: token);
            if (saved is not { Index: not null, Signature: not null }) return null;
            var manifest = source.VerifyIndex(saved.Index, saved.Signature).Manifest;
            return IsNewer(manifest.Version) &&
                await AppUpdateFeed.VerifyPackageAsync(manifest, Path.Combine(cache, manifest.File), token)
                ? manifest : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private async Task SaveCacheAsync(SignedUpdate update, CancellationToken token)
    {
        var target = Path.Combine(cache, "pending.json");
        var partial = target + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            await File.WriteAllBytesAsync(partial,
                JsonSerializer.SerializeToUtf8Bytes(new CachedIndex(update.Index, update.Signature)), token);
            File.Move(partial, target, overwrite: true);
        }
        finally { File.Delete(partial); }
    }

    private void RemoveOldPackage(string file)
    {
        try { File.Delete(Path.Combine(cache, file)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static bool TryEndpoint(string? value, out Uri? endpoint) =>
        Uri.TryCreate(value, UriKind.Absolute, out endpoint) && endpoint.IsWellFormedOriginalString() &&
        endpoint.Scheme == Uri.UriSchemeHttps && endpoint.AbsolutePath.EndsWith('/') &&
        endpoint.UserInfo.Length == 0 && endpoint.Query.Length == 0 && endpoint.Fragment.Length == 0;

    private void Changed()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanApply)));
    }
}
