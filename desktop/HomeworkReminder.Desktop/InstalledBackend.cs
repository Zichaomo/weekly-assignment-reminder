using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;

namespace HomeworkReminder.Desktop;

internal static class InstalledBackend
{
    public static async Task<StartupOptions> ResolvePortAsync(StartupOptions options, CancellationToken token)
    {
        var userData = options.UserData!;
        Directory.CreateDirectory(userData);
        var portFile = Path.Combine(userData, "backend-port.txt");
        if (File.Exists(portFile) &&
            int.TryParse(await File.ReadAllTextAsync(portFile, token), CultureInfo.InvariantCulture, out var previous) &&
            previous is >= 1024 and <= 65535 && previous != 8277 &&
            await IsOwnedBackendAsync(previous, options.InstanceId, token))
            return options with { Port = previous };

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await File.WriteAllTextAsync(portFile, port.ToString(CultureInfo.InvariantCulture), token);
        return options with { Port = port };
    }

    private static async Task<bool> IsOwnedBackendAsync(int port, string identity, CancellationToken token)
    {
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(2),
        };
        try
        {
            using var response = await client.GetAsync($"http://127.0.0.1:{port}/api/runtime", token);
            if (!response.IsSuccessStatusCode) return false;
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var body = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            return body.RootElement.TryGetProperty("instance_id", out var owner) &&
                owner.ValueKind == JsonValueKind.String && owner.GetString() == identity &&
                body.RootElement.TryGetProperty("api_version", out var version) &&
                version.TryGetInt32(out var number) && number == StartupOptions.ProtocolVersion;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
                                      error is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}
