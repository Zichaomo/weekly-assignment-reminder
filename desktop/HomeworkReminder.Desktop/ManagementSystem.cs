using System.Globalization;
using System.IO;
using System.Windows.Controls;
using System.Windows.Data;

namespace HomeworkReminder.Desktop;

internal sealed partial class ManagementWindow
{
    private readonly TextBlock scheduleSummary = Text("", "ScheduleSummary");
    private readonly TextBox scheduleTime = Input("ScheduleTime", 5);
    private readonly TextBox scheduleDays = Input("ScheduleDays", 2);
    private readonly TextBlock runtimeSummary = Text("", "RuntimeSummary");
    private readonly ListBox historyList = Named(new ListBox { Height = 155, DisplayMemberPath = "Description" }, "HistoryList");
    private readonly TextBlock historyCount = Text("", "HistoryCount");
    private readonly TextBlock historyDetail = Text("", "HistoryDetail");
    private readonly List<RunEntry> pagedHistory = [];
    private ScheduleState? schedule;
    private RuntimeReply? runtime;
    private string? nextCursor;
    private Button? updateButton, stopButton, startButton, setSchedule, cancelSchedule, moreHistory;
    private bool backendStopped;
    public bool PreviewRequested { get; private set; }
    private ScheduleTask? Weekly => schedule?.Tasks?.FirstOrDefault(task => task.Name == "BUCT-Homework-Weekly");

    private void BuildSystem()
    {
        var scheduled = Page("定时任务", "ScheduleTab");
        scheduled.Children.Add(scheduleSummary);
        Field(scheduled, "周日首次发布（24 小时制 HH:mm）", scheduleTime);
        Field(scheduled, "未来提醒天数（1–30）", scheduleDays);
        setSchedule = AsyncButton("保存定时发布", "SaveSchedule", () => ChangeScheduleAsync("set"));
        cancelSchedule = AsyncButton("停用定时发布和补推", "CancelSchedule", () => ChangeScheduleAsync("cancel"));
        Actions(scheduled, setSchedule, cancelSchedule);

        var history = Page("运行记录", "HistoryTab");
        history.Children.Add(historyCount);
        Field(history, "进行中与历史任务", historyList);
        moreHistory = AsyncButton("加载更早记录", "MoreHistory", () => WorkAsync(() => ReadHistoryAsync(true)));
        moreHistory.IsEnabled = false;
        var preview = Button("按当前数据重新预览", "PreviewFromHistory", () =>
        {
            PreviewRequested = true;
            Close();
        });
        preview.IsEnabled = false;
        Actions(history, moreHistory, preview);
        history.Children.Add(historyDetail);
        historyList.SelectionChanged += (_, _) =>
        {
            var entry = historyList.SelectedItem as RunEntry;
            historyDetail.Text = entry is null ? "" : FormatRun(entry);
            preview.IsEnabled = entry?.Op is "preview" or "publish";
        };

        var maintenance = Page("后台维护", "RuntimeTab");
        maintenance.Children.Add(runtimeSummary);
        stopButton = AsyncButton("停止后台", "StopBackend", StopBackendAsync);
        startButton = AsyncButton("启动并重新连接", "StartBackend", ResumeBackendAsync);
        if (updates is { } application)
        {
            Actions(maintenance, stopButton, startButton);
            var summary = Text("", "ApplicationUpdateSummary");
            summary.SetBinding(TextBlock.TextProperty, new Binding(nameof(InstalledUpdates.Summary))
            {
                Source = application,
            });
            maintenance.Children.Add(summary);
            if (application.Configured)
            {
                var apply = AsyncButton("重启安装更新", "ApplyApplicationUpdate", ApplyApplicationUpdateAsync);
                apply.SetBinding(IsEnabledProperty, new Binding(nameof(InstalledUpdates.CanApply)) { Source = application });
                Actions(maintenance, AsyncButton("检查应用更新", "CheckApplicationUpdate",
                    () => application.CheckAsync(Token)), apply);
            }
        }
        else
        {
            updateButton = AsyncButton("更新后台", "UpdateBackend", UpdateBackendAsync);
            Actions(maintenance, updateButton, stopButton, startButton);
        }
        SetRuntimeButtons();
    }

    private Task ApplyApplicationUpdateAsync() => WorkAsync(async () =>
    {
        if (!Confirm("安装应用更新", "现在关闭并重启应用以安装已校验的更新？")) return;
        await applyUpdate(Token);
    }, "正在展开并校验新版，随后将检查任务状态…");

    public void SelectPage(string id)
    {
        Tabs.SelectedItem = Tabs.Items.OfType<TabItem>().First(tab =>
            System.Windows.Automation.AutomationProperties.GetAutomationId(tab) == id);
    }

    private async Task ReadScheduleAsync(bool preserveDraft)
    {
        var previous = schedule;
        var taskState = backend.GetAsync<ScheduleState>("api/schedule?refresh=1", Token, 22);
        var configState = backend.GetAsync<ConsoleConfig>("api/config", Token);
        await Task.WhenAll(taskState, configState);
        schedule = await taskState;
        PresentSchedule(preserveDraft && previous is not null, (await configState).ScheduledFailure);
    }

    private void PresentSchedule(bool preserveDraft, ScheduledFailure? failure)
    {
        var tasks = schedule?.Tasks ?? [];
        var weekly = Weekly;
        bool available = schedule?.Available == true;
        if (!preserveDraft)
        {
            scheduleTime.Text = weekly?.ScheduleTime ?? "09:00";
            scheduleDays.Text = (weekly?.Days ?? 7).ToString(CultureInfo.InvariantCulture);
        }
        var lines = new List<string>();
        if (available)
        {
            lines.Add(weekly?.Enabled == true ? "定时发布已开启" : "每周定时发布未开启");
            lines.Add($"每周日首次发布 {weekly?.ScheduleTime ?? "按设定时间"}。之后的触发检查未成功的提醒并按需补推。");
            foreach (var task in tasks.Where(task => task.Registered))
            {
                var next = NextScheduleLabel(task);
                var state = !task.MatchesProject ? " · 任务指向其他项目" : "";
                var previous = task.LastRun is null ? "尚未运行" : $"{task.LastRun}（结果 {task.LastResult}）";
                lines.Add($"{(task.Enabled ? "已启用" : "已停用")}{state} · {next} {task.NextRun ?? "暂无安排"} · 上次 {previous}");
            }
            if (schedule?.LastAttempt is { Time: not null } attempt)
            {
                var result = attempt.Channel == "none" ? "本地演练" : attempt.Ok == true ? "完成" : "失败";
                lines.Add($"最近定时任务 {attempt.Time} · {result} {attempt.Error}");
            }
            lines.Add($"班级最近发送 {ReceiptTime("class")} · 个人最近发送 {ReceiptTime("personal")}");
            if (failure?.Reason is { Length: > 0 }) lines.Add($"今日失败 {failure.Time} · {failure.Reason}");
        }
        else lines.Add(schedule?.Error ?? "定时任务状态暂时无法读取。");
        scheduleSummary.Text = string.Join("\n", lines);
        if (setSchedule is not null) setSchedule.IsEnabled = available;
        if (cancelSchedule is not null) cancelSchedule.IsEnabled = available && tasks.Any(task => task.Registered && task.Enabled);
    }

    private string ReceiptTime(string audience) => schedule?.LastSuccess?.GetValueOrDefault(audience)?.Time ?? "暂无记录";

    private static string NextScheduleLabel(ScheduleTask task) => task.Name == "BUCT-Homework-Weekly" &&
        TimeOnly.TryParse(task.ScheduleTime, CultureInfo.InvariantCulture, out var time) &&
        DateTime.TryParse(task.NextRun, CultureInfo.InvariantCulture, DateTimeStyles.None, out var next) &&
        next.DayOfWeek == DayOfWeek.Sunday && next.TimeOfDay == time.ToTimeSpan() ? "下次首次发布" : "下次补推检查";

    private Task ChangeScheduleAsync(string action) => WorkAsync(async () =>
    {
        if (schedule?.Available != true) throw new IOException("请先刷新定时任务状态。");
        var time = scheduleTime.Text;
        var days = Weekly?.Days ?? 7;
        if (action == "cancel")
        {
            if (!Confirm("停用定时任务", "停用每周发布及补推检查？")) return;
            time = Weekly?.ScheduleTime ?? "09:00";
        }
        else if (!TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                 !int.TryParse(scheduleDays.Text, out days) || days is < 1 or > 30)
        {
            throw new IOException("请填写有效的时间，以及 1–30 之间的提醒天数。");
        }
        Report("正在保存。Windows 可能会请求修改计划任务的权限。");
        var result = await backend.PostAsync<ScheduleChange>("api/schedule", new
        {
            action, expected_revision = schedule.Revision, time, days, catchup = false,
        }, Token, 125);
        if (result.Schedule is { } state) schedule = state;
        PresentSchedule(false, null);
        Report(result.Note ?? "定时设置已保存。");
    }, conflict: "输入仍保留。请先刷新定时状态，再核对设置结果。");

    private async Task ReadHistoryAsync(bool more)
    {
        if (more && nextCursor is null) return;
        var selected = (historyList.SelectedItem as RunEntry)?.TaskId;
        var result = await backend.RunsAsync(Token, more ? nextCursor : null, 20);
        if (!more) pagedHistory.Clear();
        var existing = pagedHistory.Select(entry => entry.TaskId).ToHashSet();
        var entries = more ? result.History ?? [] : (result.Active ?? []).Concat(result.History ?? []);
        pagedHistory.AddRange(entries.Where(entry => existing.Add(entry.TaskId)));
        historyList.ItemsSource = pagedHistory.ToArray();
        historyList.SelectedItem = pagedHistory.Find(entry => entry.TaskId == selected) ?? pagedHistory.FirstOrDefault();
        nextCursor = result.NextCursor;
        if (moreHistory is not null) moreHistory.IsEnabled = nextCursor is not null;
        historyCount.Text = $"已显示 {pagedHistory.Count} 条记录";
        if (pagedHistory.Count == 0) historyDetail.Text = "暂无运行记录。";
    }

    private static string FormatRun(RunEntry entry)
    {
        static string LocalTime(double seconds) => seconds > 0
            ? DateTimeOffset.FromUnixTimeSeconds((long)seconds).LocalDateTime.ToString("M/d HH:mm:ss", CultureInfo.InvariantCulture)
            : "";
        var heading = $"{LocalTime(entry.CreatedAt)}  {entry.Description}";
        return string.Join("\n", new[] { heading }.Concat((entry.Events ?? []).Select(item => $"{LocalTime(item.At)}  {item.Message}")));
    }

    private async Task ReadRuntimeAsync()
    {
        if (backendStopped) { PresentRuntime(); return; }
        runtime = await backend.ReadRuntimeAsync(Token);
        PresentRuntime();
    }

    private void PresentRuntime()
    {
        runtimeSummary.Text = backendStopped ? "本项目后台已停止。" : runtime is { } state
            ? $"运行版本 {state.RunningVersion} · 本地版本 {state.DiskVersion} · 进程 {state.Pid}\n" +
              (state.Busy ? "有任务运行或排队，请等待完成。" :
                updates is not null ? "安装版后台正在运行。" :
                state.NeedsUpdate ? "有本地新版本可加载。" : "后台已是本地最新版本。")
            : "正在读取后台版本。";
        SetRuntimeButtons();
    }

    private void SetRuntimeButtons()
    {
        if (updateButton is not null) updateButton.IsEnabled = !backendStopped && runtime is { Busy: false, Updating: false, NeedsUpdate: true };
        if (stopButton is not null) stopButton.IsEnabled = !backendStopped && runtime is { Busy: false, Updating: false, DesktopGuardedShutdown: true };
        if (startButton is not null) startButton.IsEnabled = backendStopped;
    }

    private Task UpdateBackendAsync() => WorkAsync(async () =>
    {
        if (runtime is not { NeedsUpdate: true } previous) return;
        if (!Confirm("更新后台", "重新加载本项目的后台版本？")) return;
        Report("正在更新后台并核对新进程…");
        runtime = await backend.UpdateRuntimeAsync(previous, Token);
        PresentRuntime();
        Saved = true;
        loadedTabs.Clear();
        Report("后台已更新并重新连接。");
    }, conflict: "请刷新后台版本和任务状态。");

    private Task StopBackendAsync() => WorkAsync(async () =>
    {
        if (runtime is not { } previous) return;
        if (!Confirm("停止后台", "停止本项目的空闲后台？关闭桌面窗口可让后台继续运行。")) return;
        Report("正在停止后台…");
        await backend.StopRuntimeAsync(previous, Token);
        backendStopped = true;
        stopped();
        PresentRuntime();
        Report("后台已停止。");
    }, conflict: "请刷新后台状态。");

    private Task ResumeBackendAsync() => WorkAsync(async () =>
    {
        await reconnect();
        backendStopped = false;
        await ReadRuntimeAsync();
        loadedTabs.Clear();
        Report("后台已启动并重新连接。");
    }, "正在连接项目后台…");
}
