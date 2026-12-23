using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace HomeworkReminder.Desktop;

internal sealed class BackendClient(StartupOptions options) : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly HttpClient client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        BaseAddress = new Uri($"http://127.0.0.1:{options.Port}/"),
        Timeout = Timeout.InfiniteTimeSpan,
    };
    public bool SupportsDailyActions { get; private set; }
    public bool SupportsFirstUse { get; private set; }

    public async Task ConnectAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            if (await TryHandshakeAsync(deadline.Token)) return;
            if (options.AttachOnly) throw new IOException("指定端口上的后台尚未启动。");

            using var process = await StartBackendAsync(deadline.Token);
            do
            {
                if (process.HasExited && process.ExitCode != 0)
                {
                    var startupError = (await process.StandardError.ReadToEndAsync(deadline.Token))
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
                    var hint = startupError is { Length: <= 320 } ? startupError : "请查看 data/server_console.log。";
                    throw new IOException($"后台启动失败（退出码 {process.ExitCode}）。{hint}");
                }
                await Task.Delay(300, deadline.Token);
            }
            while (!await TryHandshakeAsync(deadline.Token));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("等待后台就绪超时。请检查 data/server_console.log 后重试。");
        }
    }

    private async Task<bool> TryHandshakeAsync(CancellationToken token)
    {
        RuntimeReply runtime;
        try { runtime = await GetAsync<RuntimeReply>("api/runtime", token); }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.ConnectionError) { return false; }
        catch (Exception error) when (error is IOException or JsonException)
        {
            throw new IOException($"端口 {options.Port} 上的服务无法验证。请关闭该服务或改用本项目的后台。", error);
        }

        ValidateRuntime(runtime);
        return true;
    }

    private void ValidateRuntime(RuntimeReply runtime)
    {
        if (runtime.ApiVersion != StartupOptions.ProtocolVersion || string.IsNullOrWhiteSpace(runtime.InstanceId))
            throw new IOException("本机后台的接口版本不兼容。请停止旧后台，再打开桌面程序。");
        if (runtime.InstanceId != options.InstanceId || runtime.Pid <= 0)
            throw new IOException($"端口 {options.Port} 上的后台属于其他项目。请关闭它后重试。");
        SupportsDailyActions = runtime.DesktopDailyActions;
        SupportsFirstUse = runtime.Installed;
    }

    private async Task<Process> StartBackendAsync(CancellationToken token)
    {
        var python = options.Installed ? options.PrivatePython! : await FindSourcePythonAsync(token);
        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = options.DataDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8,
        };
        if (options.Installed)
        {
            foreach (var key in start.Environment.Keys.ToArray())
                if (key.StartsWith("HOMEWORK_", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("BUCT_", StringComparison.OrdinalIgnoreCase))
                    start.Environment.Remove(key);
            start.Environment["HOMEWORK_USER_DATA"] = options.UserData!;
        }
        start.Environment["HOMEWORK_CONSOLE_PORT"] = options.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.ArgumentList.Add("-X");
        start.ArgumentList.Add("utf8");
        start.ArgumentList.Add("-B");
        start.ArgumentList.Add(Path.Combine(options.DataDirectory, "server.py"));
        start.ArgumentList.Add("--background");
        return Process.Start(start) ?? throw new IOException("无法启动项目后台。");
    }

    private async Task<string> FindSourcePythonAsync(CancellationToken token)
    {
        var select = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = options.DataDirectory,
            RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                     Path.Combine(options.DataDirectory, "launch_with_python.ps1"), "-Launcher", "console", "-ResolveOnly" })
            select.ArgumentList.Add(argument);
        using var selector = Process.Start(select) ?? throw new IOException("无法检查 Python 解释器。");
        var output = selector.StandardOutput.ReadToEndAsync(token);
        try { await selector.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!selector.HasExited) selector.Kill();
            throw;
        }
        var python = (await output).Trim();
        if (selector.ExitCode != 0 || !Path.IsPathFullyQualified(python) || !File.Exists(python))
            throw new IOException("未找到 Python。请先运行项目的 setup.bat 安装依赖并选择解释器。");

        return python;
    }

    public Task<AssignmentListReply> ListAsync(int days, bool expired, CancellationToken token) =>
        GetAsync<AssignmentListReply>($"api/list?days={days}&include_expired={(expired ? 1 : 0)}", token);

    public Task<ContentReply> ContentAsync(string key, CancellationToken token) =>
        GetAsync<ContentReply>($"api/assignments/{Uri.EscapeDataString(key)}/content", token);

    public Task<RunList> RunsAsync(CancellationToken token, string? before = null, int limit = 12) =>
        GetAsync<RunList>($"api/runs?limit={limit}" + (before is null ? "" : $"&before={Uri.EscapeDataString(before)}"), token);

    public Task SetReminderAsync(string key, object request, CancellationToken token) =>
        PostAsync<ApiReply>($"api/assignments/{Uri.EscapeDataString(key)}/reminder", request, token);

    public Task ChangeManualAsync(object request, CancellationToken token) =>
        PostAsync<MutationReply>("api/manual", request, token);

    public async Task<string> SubmitAsync(object request, CancellationToken token)
    {
        var submitted = await PostAsync<SubmitReply>("api/tasks", request, token);
        return submitted.TaskId is { Length: > 0 } id ? id : throw new IOException("后台未返回任务编号。");
    }

    public async Task<PreviewReply> PreviewAsync(int days, CancellationToken token)
    {
        var id = await SubmitAsync(new { op = "preview", days }, token);
        var task = await WaitForTaskAsync<PreviewReply>(id, TimeSpan.FromSeconds(45), token);
        if (task.Status is ("done" or "partial") && task.Result is { Ok: true, Sent: false, Message: not null, MessagePersonal: not null } result)
            return result;
        throw new IOException(task.Result?.Error ?? task.Error ?? "本地预览未能生成。");
    }

    public async Task<TaskReply<TResult>> WaitForTaskAsync<TResult>(string id, TimeSpan timeout, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var route = $"api/tasks/{Uri.EscapeDataString(id)}";
        try
        {
            while (true)
            {
                try
                {
                    var task = await GetAsync<TaskReply<TResult>>(route, deadline.Token);
                    if (task.Status is not ("queued" or "running" or "already-active")) return task;
                }
                catch (Exception error) when (!deadline.IsCancellationRequested && error is HttpRequestException or OperationCanceledException) { }
                await Task.Delay(500, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("等待任务超时。后台可能仍在运行，请查看运行记录。");
        }
    }

    public async Task<byte[]> ReadImageAsync(string id, CancellationToken token)
    {
        if (id.Length != 64 || !id.All(Uri.IsHexDigit)) throw new IOException("图片编号无效。");
        using var deadline = WithDeadline(token);
        return await client.GetByteArrayAsync($"api/assets/{id}", deadline.Token);
    }

    public async Task<T> GetAsync<T>(string route, CancellationToken token, int seconds = 5) where T : ApiReply
    {
        using var deadline = WithDeadline(token, seconds);
        using var response = await client.GetAsync(route, deadline.Token);
        return await ReadAsync<T>(response, deadline.Token);
    }

    public async Task<T> PostAsync<T>(string route, object request, CancellationToken token, int seconds = 5) where T : ApiReply
    {
        // The Python backend reads a Content-Length-delimited JSON body.
        using var deadline = WithDeadline(token, seconds);
        using var body = new StringContent(JsonSerializer.Serialize(request, Json), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(route, body, deadline.Token);
        return await ReadAsync<T>(response, deadline.Token);
    }

    public async Task<RuntimeReply> ReadRuntimeAsync(CancellationToken token)
    {
        var state = await GetAsync<RuntimeReply>("api/runtime", token);
        ValidateRuntime(state);
        return state;
    }

    public async Task<RuntimeReply> UpdateRuntimeAsync(RuntimeReply previous, CancellationToken token)
    {
        await PostAsync<ApiReply>("api/runtime/update",
            new { expected_pid = previous.Pid, expected_version = previous.DiskVersion }, token);
        using var deadline = WithDeadline(token, 30);
        try
        {
            while (true)
            {
                try
                {
                    var state = await ReadRuntimeAsync(deadline.Token);
                    if (state.Pid != previous.Pid && state.RunningVersion == previous.DiskVersion && !state.NeedsUpdate)
                        return state;
                }
                catch (HttpRequestException) when (!deadline.IsCancellationRequested) { }
                await Task.Delay(350, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("后台未在 30 秒内返回目标版本，请刷新后台状态。");
        }
    }

    public async Task StopRuntimeAsync(RuntimeReply previous, CancellationToken token)
    {
        if (!previous.DesktopGuardedShutdown) throw new IOException("请先更新后台以启用安全停止。");
        await PostAsync<ApiReply>("api/shutdown", new { expected_pid = previous.Pid }, token);
        using var deadline = WithDeadline(token, 7);
        try
        {
            while (true)
            {
                await Task.Delay(250, deadline.Token);
                if (!await TryHandshakeAsync(deadline.Token)) return;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("未能确认后台已停止，请刷新后台状态。");
        }
    }

    private static CancellationTokenSource WithDeadline(CancellationToken token, int seconds = 5)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        return deadline;
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken token) where T : ApiReply
    {
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new IOException($"后台返回了无法读取的响应（HTTP {(int)response.StatusCode}）。");
        var result = await response.Content.ReadFromJsonAsync<T>(Json, token);
        if (!response.IsSuccessStatusCode || result?.Ok != true)
            throw new BackendReplyException(result?.Error ?? (result as MutationReply)?.Output ?? $"后台请求失败（HTTP {(int)response.StatusCode}）。",
                (int)response.StatusCode);
        return result;
    }

    public void Dispose() => client.Dispose();
}

internal sealed class BackendReplyException(string message, int statusCode) : IOException(message)
{
    public int StatusCode { get; } = statusCode;
}
