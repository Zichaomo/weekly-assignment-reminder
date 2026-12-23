using System.Diagnostics;
using System.Text.Json;

namespace HomeworkReminder.UpdateWorker;

internal sealed class Transaction
{
    public const string Executable = "HomeworkReminder.UpdateWorker.exe";
    private const string Desktop = "HomeworkReminder.Desktop.exe";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Request(string Program, string UserData, int DesktopPid, long DesktopStarted, string Version, string Sha256);
    private sealed record Journal(string Worker, string Version, string OldVersion, string Phase, List<string> Steps,
        bool MigratePython = false);
    private sealed record StepError(string Error);
    private sealed record Active(string Worker);
    private sealed record Handoff(bool Ready, string? Error = null);

    private readonly Request request;
    private readonly string work;
    private readonly string root;
    private readonly string name;
    private readonly string updates;
    private string Current => Path.Combine(root, "current");
    private string StageRoot => Path.Combine(root, $"stage-{name}");
    private string Staged => Path.Combine(StageRoot, "current");
    private string Previous => Path.Combine(root, $"rollback-{name}");
    private string Failed => Path.Combine(root, $"failed-{name}");
    private string Marker => Path.Combine(updates, "active.json");
    private string Record => Path.Combine(work, "transaction.json");

    private Transaction(string work)
    {
        this.work = work;
        request = Read<Request>(Path.Combine(work, "request.json"));
        root = Directory.GetParent(request.Program)?.FullName ?? throw new IOException("安装目录无效。");
        name = Path.GetFileName(work);
        updates = Path.Combine(request.UserData, "updates");
        if (!Guid.TryParseExact(name, "N", out _) ||
            !string.Equals(Path.GetDirectoryName(work), updates, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Current, request.Program, StringComparison.OrdinalIgnoreCase))
            throw new IOException("更新事务目录无效。");
    }

    public static async Task<int> RunAsync(string operation, string work)
    {
        try
        {
            var transaction = new Transaction(work);
            if (operation == "apply") await transaction.ApplyAsync();
            else transaction.Recover();
            return 0;
        }
        catch (Exception error)
        {
            var message = error is IOException ? error.Message : $"应用更新失败（{error.GetType().Name}）。";
            Write(Path.Combine(work, "diagnostics.json"), new { operation, exception = error.GetType().Name, error.HResult });
            Write(Path.Combine(work, "handoff.json"), new Handoff(false, message));
            if (operation == "recover") Console.Error.WriteLine(message);
            return 1;
        }
    }

    private async Task ApplyAsync()
    {
        using var desktop = Process.GetProcessById(request.DesktopPid);
        if (desktop.StartTime.ToUniversalTime().Ticks != request.DesktopStarted || desktop.HasExited)
            throw new UpdateFailure("原桌面进程已退出，请重新打开后更新。");
        var installed = InstalledRuntime.Read(Current);
        var oldVersion = installed.Version;
        var sharedPython = installed.SharedPythonDirectory(root);
        var journal = new Journal(name, request.Version, oldVersion, "", [],
            MigratePython: !installed.Shared && !Directory.Exists(sharedPython));
        void Phase(string phase)
        {
            journal.Steps.Add(phase);
            journal = journal with { Phase = phase };
            Write(Record, journal);
        }

        FileStream? lease = null;
        try
        {
            Phase("staging");
            var python = Path.GetDirectoryName(installed.PythonExecutable(Current))!;
            if (IsReparseDirectory(python)) throw new UpdateFailure("安装版运行库目录无效。");
            installed.CheckPythonDirectory(python);
            if (!journal.MigratePython && !installed.Shared)
            {
                if (IsReparseDirectory(sharedPython)) throw new UpdateFailure("独立运行库目录无效。");
                installed.CheckPythonDirectory(sharedPython);
            }
            await RunPythonAsync(Current, "stage", TimeSpan.FromMinutes(3));
            if (VersionAt(Staged) != request.Version)
                throw new UpdateFailure("暂存目录中的版本与签名索引不一致。");
            Phase("staged");

            lease = AcquireMaintenance();
            if (File.Exists(Marker)) throw new UpdateFailure("另一个更新正在运行或等待恢复。");
            if (desktop.HasExited || VersionAt(Current) != oldVersion)
                throw new UpdateFailure("原安装实例在准备期间已变化，请重试。");
            if (Directory.Exists(Previous) || Directory.Exists(Failed) || IsReparseDirectory(Current) ||
                IsReparseDirectory(Staged) || IsReparseDirectory(StageRoot))
                throw new UpdateFailure("无法在同一磁盘内安全切换程序目录。");
            Phase("quiescing");
            Write(Marker, new Active(name));
        }
        catch
        {
            using (lease)
            {
                Phase("rejected");
                CleanupTemporaryFiles(removeFailed: false);
                throw;
            }
        }
        using var maintenance = lease;
        var desktopExited = false;
        var finish = false;
        try
        {
            await RunPythonAsync(Current, "quiesce", TimeSpan.FromSeconds(55));
            Write(Path.Combine(work, "handoff.json"), new Handoff(true));
            await WaitForHandoffAsync(desktop);
            desktopExited = true;
            Phase("switching");
            Rename(Current, Previous);
            Phase("old-preserved");
            if (journal.MigratePython)
            {
                Rename(Path.Combine(Previous, "python"), sharedPython);
                Phase("runtime-shared");
            }
            Rename(Staged, Current);
            Phase("checking");
            await RunPythonAsync(Current, "probe", TimeSpan.FromSeconds(72));
            Phase("committed");
            finish = true;
        }
        catch
        {
            if (Directory.Exists(Previous))
            {
                Phase("restoring");
                Restore(journal);
                Phase("rolled-back");
            }
            else if (VersionAt(Current) == oldVersion)
            {
                Phase("aborted");
            }
            else
            {
                throw new UpdateFailure("无法确认旧版程序目录，请用 Recover.cmd 完成恢复。");
            }
            finish = true;
            throw;
        }
        finally
        {
            if (finish)
            {
                CleanupTemporaryFiles(removeFailed: journal.Phase == "rolled-back");
                File.Delete(Marker);
                if (desktopExited) StartDesktop();
                else if (File.Exists(Path.Combine(work, "backend-stopped")))
                    await RunPythonAsync(Current, "restart-backend", TimeSpan.FromSeconds(10));
            }
        }
    }

    private void Recover()
    {
        using var lease = AcquireMaintenance();
        if (!File.Exists(Marker)) return;
        if (Read<Active>(Marker).Worker != name)
            throw new UpdateFailure("该恢复入口不属于当前更新。");
        var journal = Read<Journal>(Record);
        if (journal.Worker != name) throw new UpdateFailure("更新事务记录与恢复入口不匹配。");
        if (journal.Phase is "switching" or "old-preserved" or "runtime-shared" or "checking" or "restoring")
        {
            Write(Record, journal with { Phase = "restoring", Steps = [.. journal.Steps, "restoring"] });
            Restore(journal);
            Write(Record, journal with { Phase = "rolled-back", Steps = [.. journal.Steps, "restoring", "rolled-back"] });
        }
        else if (journal.Phase == "quiescing")
        {
            if (VersionAt(Current) != journal.OldVersion)
                throw new UpdateFailure("无法确认旧版程序目录，恢复已暂停。");
            Write(Record, journal with { Phase = "aborted", Steps = [.. journal.Steps, "aborted"] });
        }
        else if (journal.Phase is not ("committed" or "rolled-back" or "aborted") ||
            VersionAt(Current) != (journal.Phase == "committed" ? journal.Version : journal.OldVersion))
        {
            throw new UpdateFailure("无法确认更新事务的最终状态，恢复已暂停。");
        }
        CleanupTemporaryFiles(removeFailed: journal.Phase is "switching" or "old-preserved" or
            "runtime-shared" or "checking" or "restoring" or "rolled-back");
        File.Delete(Marker);
        StartDesktop();
    }

    private void CleanupTemporaryFiles(bool removeFailed)
    {
        var failures = new List<string>();
        void Remove(string path, bool directory)
        {
            try
            {
                if (!Path.Exists(path)) return;
                if (IsReparseDirectory(Path.GetDirectoryName(path)!) || IsReparseDirectory(path))
                    throw new IOException("更新临时路径无效。");
                if (directory) Directory.Delete(path, recursive: true);
                else File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failures.Add(Path.GetFileName(path));
            }
        }

        Remove(Path.Combine(work, "candidate.nupkg"), directory: false);
        Remove(Path.Combine(work, "probe-profile"), directory: true);
        Remove(StageRoot, directory: true);
        if (removeFailed) Remove(Failed, directory: true);
        if (failures.Count == 0) return;
        try { Write(Path.Combine(work, "cleanup-error.json"), new { files = failures }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void Restore(Journal journal)
    {
        var candidateEntered = Directory.Exists(Failed) || (Directory.Exists(Previous) && Directory.Exists(Current));
        var checkpoint = Directory.Exists(Previous) ? Previous : Current;
        var old = InstalledRuntime.Read(checkpoint);
        if (old.Version != journal.OldVersion || IsReparseDirectory(checkpoint))
            throw new UpdateFailure("无法确认旧版程序目录，恢复已暂停。");
        if (checkpoint == Previous)
        {
            var oldPython = Path.Combine(Previous, "python");
            if (journal.MigratePython && !Directory.Exists(oldPython))
            {
                var sharedPython = old.SharedPythonDirectory(root);
                if (IsReparseDirectory(sharedPython)) throw new UpdateFailure("独立运行库目录无效。");
                old.CheckPythonDirectory(sharedPython);
                Rename(sharedPython, oldPython);
            }
            if (Directory.Exists(Current)) Rename(Current, Failed);
            Rename(Previous, Current);
        }
        if (candidateEntered)
            Write(Path.Combine(updates, "failed-version.json"), new { request.Version, request.Sha256 });
    }

    private FileStream AcquireMaintenance()
    {
        var file = new FileStream(Path.Combine(updates, "maintenance.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.ReadWrite);
        try
        {
            if (file.Length == 0) file.SetLength(1);
            file.Lock(0, 1);
            return file;
        }
        catch (IOException)
        {
            file.Dispose();
            throw new UpdateFailure("后台定时任务或另一个更新正在运行，请稍后重试。");
        }
    }

    private async Task WaitForHandoffAsync(Process desktop)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            while (!File.Exists(Path.Combine(work, "accepted")))
                await Task.Delay(100, deadline.Token);
        }
        catch (OperationCanceledException) { throw new UpdateFailure("桌面未确认退出，切换已取消。"); }
        using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        try { await desktop.WaitForExitAsync(closing.Token); }
        catch (OperationCanceledException) { throw new UpdateFailure("等待桌面正常退出超时。"); }
    }

    private async Task RunPythonAsync(string program, string operation, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(InstalledRuntime.Read(program).PythonExecutable(program))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work,
        };
        foreach (var argument in new[] { "-B", Path.Combine(program, "data", "update_worker.py"), operation, work })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new UpdateFailure("无法启动随包 Python 检查。");
        using var deadline = new CancellationTokenSource(timeout);
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(8000);
            throw new UpdateFailure("等待更新检查子进程超时。");
        }
        if (process.ExitCode != 0)
        {
            var details = Path.Combine(work, $"{operation}-error.json");
            throw new UpdateFailure(File.Exists(details) ? Read<StepError>(details).Error : "随包更新检查未通过。");
        }
    }

    private void StartDesktop() => Process.Start(new ProcessStartInfo(Path.Combine(Current, Desktop))
    {
        UseShellExecute = false, WorkingDirectory = Current,
    })?.Dispose();

    private static string VersionAt(string current) => InstalledRuntime.Read(current).Version;
    private static bool IsReparseDirectory(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    internal static void Rename(string source, string target)
    {
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException("目标程序目录已经存在。");
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Directory.Move(source, target);
                return;
            }
            catch (IOException) when (elapsed.Elapsed < TimeSpan.FromSeconds(7))
            {
                Thread.Sleep(250);
            }
        }
    }

    private static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Json)
        ?? throw new IOException("更新事务记录不完整。");

    private static void Write<T>(string path, T data)
    {
        var partial = path + ".writing";
        using (var file = File.Create(partial))
        {
            JsonSerializer.Serialize(file, data, Json);
            file.Flush(flushToDisk: true);
        }
        File.Move(partial, path, overwrite: true);
    }

    private sealed class UpdateFailure(string message) : IOException(message);
}
