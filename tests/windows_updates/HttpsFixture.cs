using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using HomeworkReminder.Desktop;

internal static class HttpsFixture
{
    public static async Task RunAsync(string release, string publicKeyPath, string workspace, string python,
        string serverScript)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var serverKey = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        Directory.CreateDirectory(workspace);
        var certificateFile = Path.Combine(workspace, "tls-cert.pem");
        var keyFile = Path.Combine(workspace, "tls-test-key.pem");
        await File.WriteAllTextAsync(certificateFile, certificate.ExportCertificatePem(), deadline.Token);
        await File.WriteAllTextAsync(keyFile, serverKey.ExportPkcs8PrivateKeyPem(), deadline.Token);
        var start = new ProcessStartInfo(python) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var option in new[] { "-I", serverScript, release, certificateFile, keyFile })
            start.ArgumentList.Add(option);
        using var server = Process.Start(start) ?? throw new InvalidOperationException("Cannot start the HTTPS fixture.");
        try
        {
            var line = await server.StandardOutput.ReadLineAsync(deadline.Token);
            if (!int.TryParse(line, out var port)) throw new InvalidOperationException("The HTTPS fixture did not open a port.");
            await DownloadAsync(release, publicKeyPath, workspace, port, certificate, deadline.Token);
        }
        finally
        {
            if (!server.HasExited)
            {
                server.Kill();
                if (!server.WaitForExit(5000)) throw new TimeoutException("The HTTPS fixture did not stop.");
            }
        }
    }

    private static async Task DownloadAsync(string release, string publicKeyPath, string workspace, int port,
        X509Certificate2 certificate, CancellationToken token)
    {
        var archive = Directory.GetFiles(release, "*-full.nupkg").Single();
        var releaseJson = await File.ReadAllTextAsync(Path.Combine(release, "update.json"), token);
        var expectedVersion = JsonSerializer.Deserialize<UpdateManifest>(releaseJson, AppUpdateFeed.Json)?.Version
            ?? throw new InvalidOperationException("The HTTPS fixture release has no version.");
        var origin = $"https://127.0.0.1:{port}/";
        using var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, server, _, _) =>
                server?.Thumbprint == certificate.Thumbprint,
        });

        var program = Path.Combine(workspace, "current");
        var userData = Path.Combine(workspace, "UserData");
        Directory.CreateDirectory(program);
        await File.WriteAllTextAsync(Path.Combine(program, "installed-runtime.json"), JsonSerializer.Serialize(new
        {
            version = "0.1.0-trial.5",
            update_feed = origin,
            update_public_key = await File.ReadAllTextAsync(publicKeyPath, token),
        }), token);
        var consumer = new InstalledUpdates(program, userData, client);
        await consumer.CheckAsync(token);
        if (consumer.PendingVersion != expectedVersion || consumer.LastError is not null)
            throw new InvalidOperationException(consumer.Summary);
        var downloaded = Directory.GetFiles(userData, "*.nupkg", SearchOption.AllDirectories).Single();
        var expected = await DigestAsync(archive, token);
        var actual = await DigestAsync(downloaded, token);
        if (expected != actual) throw new InvalidOperationException("The downloaded package differs from the release.");
        Console.WriteLine($"HTTPS fixture: installed 0.1.0-trial.5 found {expectedVersion}, verified {new FileInfo(downloaded).Length} bytes and SHA-256 {actual}.");
    }

    private static async Task<string> DigestAsync(string path, CancellationToken token)
    {
        await using var input = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token));
    }
}
