using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using HomeworkReminder.Desktop;

if (args is [var operation, var installedProgram, var installedState, var backendPort, var backendIdentity, var certificatePath]
    && operation is "download-https" or "prepare-https")
{
    using var certificate = X509CertificateLoader.LoadCertificateFromFile(certificatePath);
    var pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
    using var client = new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ServerCertificateCustomValidationCallback = (request, server, _, errors) =>
            request.RequestUri is { IsLoopback: true, Scheme: "https" } &&
            (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0 &&
            server?.GetCertHashString(HashAlgorithmName.SHA256) == pin,
    });
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    var consumer = new InstalledUpdates(installedProgram, installedState, client);
    await consumer.CheckAsync(deadline.Token);
    Console.WriteLine(consumer.Summary);
    if (!consumer.CanApply || consumer.LastError is not null)
    {
        Environment.ExitCode = 3;
        return;
    }
    if (operation == "prepare-https")
    {
        await consumer.PrepareApplyAsync(int.Parse(backendPort), backendIdentity, deadline.Token);
        Console.WriteLine("Downloaded, authenticated, and handed off the update over HTTPS.");
    }
    return;
}

if (args is ["prepare", var program, var state, var port, var identity])
{
    var consumer = new InstalledUpdates(program, state);
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    await consumer.CheckAsync(deadline.Token);
    if (!consumer.CanApply) throw new IOException(consumer.Summary);
    await consumer.PrepareApplyAsync(int.Parse(port), identity, deadline.Token);
    Console.WriteLine("Signed package authenticated and update handed off.");
    return;
}

using var signer = RSA.Create(2048);
var key = signer.ExportSubjectPublicKeyInfoPem();
var bytes = "完整更新包的测试数据"u8.ToArray();
var manifest = new UpdateManifest("BUCTHomeworkReminder.Desktop", "win", "win-x64", "0.1.0-trial.8",
    "BUCTHomeworkReminder.Desktop-0.1.0-trial.8-full.nupkg", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
var folder = Directory.CreateTempSubdirectory("homework-update-test-").FullName;
try
{
    var received = (await Feed(manifest, bytes).CheckAsync(default)).Manifest;
    Equal(manifest, received);
    var stored = await Feed(manifest, bytes).DownloadAsync(received, folder, default);
    Equal(true, await AppUpdateFeed.VerifyPackageAsync(received, stored, default));
    await Reject(() => Feed(manifest with { Architecture = "win-arm64" }, bytes).CheckAsync(default));
    await Reject(() => Feed(manifest with { Channel = "other" }, bytes).CheckAsync(default));
    await Reject(() => Feed(manifest with { Product = "OtherApp" }, bytes).CheckAsync(default));
    await Reject(() => Feed(manifest with { File = "../other.nupkg" }, bytes).CheckAsync(default));
    await Reject(() => Feed(manifest, bytes, tamper: true).CheckAsync(default));

    // A cached file must be checked again, and a failed download must never become a pending update.
    await File.WriteAllBytesAsync(stored, [1, 2, 3]);
    Equal(false, await AppUpdateFeed.VerifyPackageAsync(received, stored, default));
    var interrupted = Feed(manifest, bytes[..^1]);
    await Reject(() => interrupted.DownloadAsync(received, folder, default));
    Equal(false, File.Exists(stored));
    await Reject(() => Feed(manifest, bytes, freeBytes: 0).DownloadAsync(received, folder, default));
    await Reject(() => Feed(manifest, new byte[bytes.Length]).DownloadAsync(received, folder, default));
    Equal(0, Directory.GetFiles(folder).Length);
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    await Cancelled(() => Feed(manifest, bytes).DownloadAsync(received, folder, cancellation.Token));
    Equal(0, Directory.GetFiles(folder).Length);
    Equal(true, File.Exists(await Feed(manifest, bytes).DownloadAsync(received, folder, default)));
    await CheckInstalledClientAsync();
    Console.WriteLine("Signed update acceptance passed: identity, signature, version ordering, HTTPS requests, cache, paths, hashes, interrupted downloads, cancellation and disk space.");
    if (args.Length == 4)
        await HttpsFixture.RunAsync(args[0], args[1], Path.Combine(folder, "https"), args[2], args[3]);
}
finally { Directory.Delete(folder, recursive: true); }

async Task CheckInstalledClientAsync()
{
    var install = Path.Combine(folder, "current");
    var userData = Path.Combine(folder, "UserData");
    Directory.CreateDirectory(install);
    var marker = Path.Combine(install, "installed-runtime.json");
    var store = new TestFeedHandler();
    using var http = new HttpClient(store);
    await File.WriteAllTextAsync(marker, """{"version":"0.1.0-trial.6"}""");
    {
        var disabled = new InstalledUpdates(install, userData, http);
        Equal(false, disabled.Configured);
        await disabled.CheckAsync(default);
        Equal(0, store.Requests.Count);
    }
    await WriteConfigAsync("http://updates.example.test/releases/");
    Equal(false, new InstalledUpdates(install, userData, http).Configured);

    await WriteConfigAsync("https://updates.example.test/releases/");
    var older = manifest with { Version = "0.1.0-trial.5", File = "BUCTHomeworkReminder.Desktop-0.1.0-trial.5-full.nupkg" };
    SetRelease(older);
    {
        var client = new InstalledUpdates(install, userData, http);
        Equal(true, client.Configured);
        await client.CheckAsync(default);
        Equal("0.1.0-trial.6", client.CurrentVersion);
        Equal<string?>(null, client.PendingVersion);
        Equal(2, store.Requests.Count);
        Equal<string?>(null, client.LastError);
        SetRelease(manifest);
        await client.CheckAsync(default);
        Equal(manifest.Version, client.PendingVersion);
        Equal<string?>(null, client.LastError);
        Equal("/releases/" + manifest.File, store.Requests[^1].AbsolutePath);
        Equal(true, store.Requests.All(uri => uri.Scheme == "https" && uri.Host == "updates.example.test"));
        SetRelease(manifest with { Sha256 = new string('0', 64) });
        var outstanding = store.Requests.Count;
        await client.CheckAsync(default);
        Equal(manifest.Version, client.PendingVersion);
        Equal(true, client.LastError?.Length > 0);
        Equal(2, store.Requests.Count - outstanding);
    }

    store.Replies.Clear();
    {
        var offline = new InstalledUpdates(install, userData, http);
        await offline.CheckAsync(default);
        Equal(manifest.Version, offline.PendingVersion);
        Equal(true, offline.LastError?.Length > 0);
    }
    var staged = Directory.GetFiles(userData, "*.nupkg", SearchOption.AllDirectories).Single();
    await File.WriteAllBytesAsync(staged, [0]);
    {
        var damaged = new InstalledUpdates(install, userData, http);
        await damaged.CheckAsync(default);
        Equal<string?>(null, damaged.PendingVersion);
        Equal(true, damaged.LastError?.Length > 0);
    }

    async Task WriteConfigAsync(string endpoint) =>
        await File.WriteAllTextAsync(marker, JsonSerializer.Serialize(new
        {
            version = "0.1.0-trial.6",
            update_feed = endpoint,
            update_public_key = key,
        }));

    void SetRelease(UpdateManifest value)
    {
        var index = JsonSerializer.SerializeToUtf8Bytes(value, AppUpdateFeed.Json);
        store.Replies["update.json"] = index;
        store.Replies["update.sig"] = signer.SignData(index, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        store.Replies[value.File] = bytes;
    }
}

AppUpdateFeed Feed(UpdateManifest value, byte[] pkg, bool tamper = false, long freeBytes = long.MaxValue)
{
    var index = JsonSerializer.SerializeToUtf8Bytes(value, AppUpdateFeed.Json);
    var signature = signer.SignData(index, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    if (tamper) signature[0] ^= 1;
    return new AppUpdateFeed(key, "win", (name, token) =>
    {
        token.ThrowIfCancellationRequested();
        Stream stream = new MemoryStream(name switch
        {
            "update.json" => index,
            "update.sig" => signature,
            var entry when entry == value.File => pkg,
            _ => throw new FileNotFoundException(name),
        });
        return Task.FromResult(stream);
    }, _ => freeBytes);
}

static async Task Reject(Func<Task> run)
{
    try { await run(); }
    catch (IOException) { return; }
    throw new Exception("Expected an update verification failure.");
}

static async Task Cancelled(Func<Task> run)
{
    try { await run(); }
    catch (OperationCanceledException) { return; }
    throw new Exception("Expected a cancelled download.");
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"Expected {expected}, got {actual}.");
}

sealed class TestFeedHandler : HttpMessageHandler
{
    public List<Uri> Requests { get; } = [];
    public Dictionary<string, byte[]> Replies { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        Requests.Add(uri);
        if (!Replies.TryGetValue(uri.Segments[^1], out var bytes))
            throw new HttpRequestException("Offline test feed.");
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
    }
}
