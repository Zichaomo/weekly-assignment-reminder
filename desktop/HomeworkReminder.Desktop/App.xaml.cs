using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Windows;

namespace HomeworkReminder.Desktop;

public partial class App : Application
{
    private readonly CancellationTokenSource lifetime = new();
    private Mutex? instance;
    private bool ownsInstance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var options = StartupOptions.Parse(e.Args);
            if (options.Installed && e.Args.Contains("--update-probe"))
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                options = await InstalledBackend.ResolvePortAsync(options, lifetime.Token);
                using var probe = new BackendClient(options with { AttachOnly = true });
                await probe.ConnectAsync(lifetime.Token);
                var list = await probe.ListAsync(7, true, lifetime.Token);
                if (list.Rows is null) throw new IOException("新版后台未返回有效的作业列表。");
                new MainWindow(options, updateProbe: true).Close();
                Shutdown(0);
                return;
            }
            if (options.UserData is { } state && File.Exists(Path.Combine(state, "updates", "active.json")))
                throw new IOException("应用正在更新。若窗口长时间未恢复，请运行用户数据 updates 中本次更新的 Recover.cmd。");
            using var identity = WindowsIdentity.GetCurrent();
            var key = StartupOptions.Hash($"{identity.User?.Value}/{options.InstanceId}/{(options.Installed ? 0 : options.Port)}");
            var pipeName = $"HomeworkReminder-{key}";
            instance = new Mutex(true, $@"Local\{pipeName}", out ownsInstance);
            if (!ownsInstance)
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(3500, lifetime.Token);
                Shutdown();
                return;
            }

            if (options.Installed) options = await InstalledBackend.ResolvePortAsync(options, lifetime.Token);
            MainWindow = new MainWindow(options);
            MainWindow.Show();
            _ = ListenForActivationAsync(pipeName);
        }
        catch (Exception error) when (error is ArgumentException or IOException or TimeoutException or UnauthorizedAccessException)
        {
            if (e.Args.Contains("--update-probe"))
            {
                Shutdown(1);
                return;
            }
            MessageBox.Show(error is TimeoutException ? "桌面程序已打开，等待窗口响应超时。" : error.Message,
                "作业提醒控制台", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
        }
    }

    private async Task ListenForActivationAsync(string name)
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(lifetime.Token);
                if (MainWindow.WindowState == WindowState.Minimized)
                    MainWindow.WindowState = WindowState.Normal;
                MainWindow.Activate();
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        lifetime.Cancel();
        if (ownsInstance) instance?.ReleaseMutex();
        instance?.Dispose();
        lifetime.Dispose();
        base.OnExit(e);
    }
}

internal sealed record StartupOptions(string ProjectRoot, int Port, bool AttachOnly,
    string? UserData = null, string? PrivatePython = null)
{
    public const int ProtocolVersion = 1;
    public string DataDirectory => Path.Combine(ProjectRoot, "data");
    public bool Installed => UserData is not null;
    public string InstanceId => Hash(Path.TrimEndingDirectorySeparator(UserData ?? DataDirectory).Replace('\\', '/').ToLowerInvariant());

    public static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static StartupOptions Parse(string[] args)
    {
        var appRoot = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var packaged = File.Exists(Path.Combine(appRoot, "installed-runtime.json"));
        string? root = null;
        int port = 8277;
        bool attachOnly = false;
        for (int index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--project" when index + 1 < args.Length:
                    root = Path.GetFullPath(args[++index]);
                    break;
                case "--backend-port" when index + 1 < args.Length:
                    if (!int.TryParse(args[++index], out port) || port is < 1 or > 65535)
                        throw new ArgumentException("后台端口必须在 1 到 65535 之间。");
                    break;
                case "--attach-only":
                    attachOnly = true;
                    break;
                case "--veloapp-firstrun" when packaged:
                    break;
                case "--update-probe" when packaged && Environment.GetEnvironmentVariable("HOMEWORK_UPDATE_PROBE") == "1":
                    break;
                default:
                    throw new ArgumentException("用法：HomeworkReminder.Desktop.exe [--project 目录] [--backend-port 端口] [--attach-only]");
            }
        }

        if (packaged)
        {
            var local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (!Path.IsPathFullyQualified(local ?? ""))
                local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (local is null || !Path.IsPathFullyQualified(local))
                throw new IOException("无法定位当前 Windows 用户的本地数据目录。");
            var privatePython = InstalledRuntime.Read(appRoot).PythonExecutable(appRoot);
            if (!File.Exists(privatePython) || !File.Exists(Path.Combine(appRoot, "data", "server.py")))
                throw new IOException("安装文件不完整，请重新运行安装包。");
            var userData = Path.GetFullPath(Path.Combine(local, "BUCTHomeworkReminder", "UserData"));
            var installRoot = Path.GetFileName(appRoot).Equals("current", StringComparison.OrdinalIgnoreCase)
                ? Directory.GetParent(appRoot)?.FullName ?? appRoot
                : appRoot;
            if (userData.Equals(installRoot, StringComparison.OrdinalIgnoreCase) ||
                userData.StartsWith(Path.TrimEndingDirectorySeparator(installRoot) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new IOException("安装目录包含用户数据目录，请选择单独的程序安装位置。");
            return new StartupOptions(appRoot, 0, false, userData, privatePython);
        }
        root ??= FindProject(AppContext.BaseDirectory) ?? FindProject(Environment.CurrentDirectory);
        if (root is null || !File.Exists(Path.Combine(root, "data", "server.py")))
            throw new ArgumentException("未找到项目后台。请从项目目录启动，或用 --project 指定项目目录。");
        return new StartupOptions(root, port, attachOnly);
    }

    private static string? FindProject(string start)
    {
        for (DirectoryInfo? folder = new(start); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "data", "server.py"))) return folder.FullName;
        }
        return null;
    }
}
