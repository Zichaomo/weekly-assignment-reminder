using System.Globalization;
using System.IO;

namespace HomeworkReminder.Desktop;

internal sealed partial class MainViewModel
{
    private bool dailyBusy, checkingRuns;
    private RunEntry[] activeRuns = [];
    private PreviewReply? previewForPublish;

    public bool ScanTests { get; set; } = true;
    public bool CanRunOperations => connected && backend.SupportsDailyActions && !dailyBusy && !activeRuns.Any(run => run.Op != "preview");
    public bool CanRetryCourse => CanRunOperations && Selected is { IsManual: false, Lid.Length: > 0 };
    public bool CanRefreshBody => CanRunOperations && Selected is { IsManual: false, Kind: not "test", ItemKey.Length: > 0 };
    public bool CanEditManual => CanRunOperations && Selected?.ManualId is not null;
    public bool CanToggleReminder => CanRunOperations && Selected is { IsManual: false, ItemKey.Length: > 0, IdentityGeneration: not null };
    public string ReminderAction => Selected?.ReminderExcluded == true ? "恢复推送" : "不推本条作业";
    public bool CanPublish => CanRunOperations && PreviewOpen && previewForPublish is
        { CacheBlocked: false, PublishRevision.Length: 64, Audiences: { } targets } &&
        (TargetEnabled(targets.ClassChannel) || TargetEnabled(targets.PersonalChannel));

    private static bool TargetEnabled(string? channel) => channel is not (null or "none" or "");

    private static string ChannelText(string? channel) => channel switch
    {
        "wecom" => "按配置发往企业微信", "pushplus" => "按配置发送 PushPlus", "wechat" => "按配置通过桌面微信发送",
        "clipboard" => "仅复制到系统剪贴板", "none" or null or "" => "本次不发送", _ => "按已配置的通道处理",
    };

    public string PublishConfirmation => $"未来 {days} 天\n班级提醒 · {ChannelText(previewForPublish?.Audiences?.ClassChannel)}\n" +
        $"个人提醒 · {ChannelText(previewForPublish?.Audiences?.PersonalChannel)}\n\n请先核对班级和个人两份预览。确认后后台会再次校验内容与通道。";
    public bool HasActiveTasks => activeRuns.Length > 0;
    public string TaskProgress => string.Join("\n", activeRuns.Take(5).Select(run => run.Description));

    private void NotifyDailyActions() => Changed(nameof(CanRunOperations), nameof(CanRetryCourse), nameof(CanRefreshBody),
        nameof(CanEditManual), nameof(CanToggleReminder), nameof(ReminderAction), nameof(CanPublish), nameof(CanEditAssignment));

    public async Task RefreshRunsAsync()
    {
        if (!connected || checkingRuns || lifetime.IsCancellationRequested) return;
        checkingRuns = true;
        var token = lifetime.Token;
        try
        {
            var records = await backend.RunsAsync(token);
            token.ThrowIfCancellationRequested();
            var previouslyActive = activeRuns.Select(run => run.TaskId).ToHashSet();
            activeRuns = records.Active ?? [];
            var history = records.History ?? [];
            Changed(nameof(HasActiveTasks), nameof(TaskProgress));
            NotifyDailyActions();
            var completed = history.FirstOrDefault(run => previouslyActive.Contains(run.TaskId) && run.Op != "preview");
            if (!dailyBusy && completed is not null)
            {
                if (completed.Op is "fetch" or "content" or "first-use")
                {
                    InvalidatePreview();
                    await ReloadAsync();
                }
                ReportStatus(completed.Description);
            }
        }
        catch (Exception error) when (Expected(error))
        {
            // Keep the last known active state until the next local status read succeeds.
            if (!token.IsCancellationRequested && activeRuns.Length > 0)
                ReportStatus("暂时无法读取任务状态，恢复连接后会继续查询。");
        }
        finally { checkingRuns = false; }
    }

    public Task FetchAsync()
    {
        if (!int.TryParse(DaysText, out var requested) || requested is < 1 or > 30)
        {
            ReportStatus("请输入 1 到 30 之间的提醒天数。");
            return Task.CompletedTask;
        }
        return RunDailyTaskAsync(new { op = "fetch", days = requested, all = includeExpired, tests = ScanTests,
            desktop_auto_content = true }, "检索完成");
    }

    public Task RetryCourseAsync() => Selected?.Lid is not { Length: > 0 } course ? Task.CompletedTask : RunDailyTaskAsync(
        new { op = "fetch", days, tests = ScanTests, lids = new[] { course } }, "课程检索完成");

    public Task RefreshBodyAsync() => Selected?.ItemKey is not { Length: > 0 } key ? Task.CompletedTask : RunDailyTaskAsync(
        new { op = "content", item_keys = new[] { key }, force = true }, "正文已刷新");

    private Task RunDailyTaskAsync(object request, string completed) => ChangeAsync(async token =>
    {
        InvalidatePreview();
        var id = await backend.SubmitAsync(request, token);
        ReportStatus("任务已提交，正在等待后台处理…");
        var task = await backend.WaitForTaskAsync<OperationReply>(id, TimeSpan.FromMinutes(10), token);
        await ReloadAsync();
        if (task.Status == "done" && task.Result?.Ok == true)
            return JoinOutcome(completed, DailyOutcome.Detail(task.Result));
        if (task.Status == "partial")
            return JoinOutcome(task.Result?.Error ?? "任务部分完成，请查看运行记录", task.Result is { } partial ? DailyOutcome.Detail(partial) : null);
        return task.Result?.Error ?? task.Error ?? "任务未完成，请查看运行记录。";
    });

    public Task<bool> SaveManualAsync(int? id, ManualDraft draft)
    {
        const string format = "yyyy-MM-dd HH:mm";
        var input = $"{draft.Date.Trim().Replace('/', '-')} {draft.Time.Trim()}";
        if (string.IsNullOrWhiteSpace(draft.Course) || string.IsNullOrWhiteSpace(draft.Title))
        {
            ReportStatus("请填写科目和作业内容。");
            return Task.FromResult(false);
        }
        if (!DateTime.TryParseExact(input, new[] { format, "yyyy-M-d H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            ReportStatus("请填写有效的截止日期和时间，例如 2026/12/08 和 23:59。");
            return Task.FromResult(false);
        }
        return MutateAsync(new { action = id.HasValue ? "edit" : "add", id, draft.Course, draft.Title,
            deadline = date.ToString(format, CultureInfo.InvariantCulture), draft.Note }, "手动作业已保存");
    }

    public Task<bool> FinishManualAsync(int id, bool remove) => MutateAsync(new { action = remove ? "rm" : "done", id },
        remove ? "手动作业已删除" : "手动作业已标记完成");

    private Task<bool> MutateAsync(object request, string completed) => ChangeAsync(async token =>
    {
        await backend.ChangeManualAsync(request, token);
        InvalidatePreview();
        await ReloadAsync();
        return completed;
    });

    public Task<bool> ToggleReminderAsync(AssignmentRow item) => ChangeAsync(async token =>
    {
        if (item.ItemKey is not { Length: > 0 } key || !item.IdentityGeneration.HasValue)
            throw new IOException("该条目需要重新读取后才能修改提醒设置。");
        await backend.SetReminderAsync(key, new { excluded = !item.ReminderExcluded,
            expected_identity_generation = item.IdentityGeneration.Value }, token);
        InvalidatePreview();
        await ReloadAsync();
        return item.ReminderExcluded ? "已恢复此条作业的提醒" : "已排除班级和个人提醒中的这条作业";
    });

    public Task<bool> PublishAsync()
    {
        if (!CanPublish || previewForPublish?.PublishRevision is not { } revision) return Task.FromResult(false);
        var requestId = Guid.NewGuid().ToString("N");
        var confirmedDays = days;
        return ChangeAsync(async token =>
        {
            InvalidatePreview();
            string? id = null;
            try
            {
                id = await backend.SubmitAsync(new { op = "publish", days = confirmedDays,
                    expected_preview_revision = revision, client_request_id = requestId }, token);
                ReportStatus("发布任务已提交，等待后端确认结果…");
                var task = await backend.WaitForTaskAsync<OperationReply>(id, TimeSpan.FromMinutes(3), token);
                if (PublicationOutcome(task) is { } result) return result;
            }
            catch (BackendReplyException) when (id is null) { throw; }
            catch (Exception error) when (!token.IsCancellationRequested && Expected(error)) { }
            return await RecoverPublicationAsync(id, requestId, token);
        });
    }

    private static string? PublicationOutcome(TaskReply<OperationReply> task) => task.Result is { } result
        ? DailyOutcome.Detail(result) ?? result.Error ?? task.Error
        : task.Error;

    private async Task<string> RecoverPublicationAsync(string? id, string requestId, CancellationToken token)
    {
        try
        {
            var records = await backend.RunsAsync(token);
            var match = (records.History ?? []).Concat(records.Active ?? []).FirstOrDefault(run => run.Op == "publish" &&
                (id is not null ? run.TaskId == id : run.ClientRequestId == requestId));
            if (match is not null)
            {
                if (match.Status is not ("running" or "queued")) return match.Description;
                ReportStatus("已找到原发布任务，正在等待分受众结果…");
                var task = await backend.WaitForTaskAsync<OperationReply>(match.TaskId, TimeSpan.FromMinutes(3), token);
                if (PublicationOutcome(task) is { } result) return result;
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested && Expected(error)) { }
        return "发布状态未确认。请先查看运行记录，确认上次结果后再尝试。";
    }

    private async Task<bool> ChangeAsync(Func<CancellationToken, Task<string>> action)
    {
        if (!CanRunOperations)
        {
            ReportStatus("后台正忙或等待更新，请查看运行记录后重试。");
            return false;
        }
        dailyBusy = true;
        NotifyDailyActions();
        var token = lifetime.Token;
        try
        {
            var result = await action(token);
            if (!token.IsCancellationRequested) ReportStatus(result);
            return !token.IsCancellationRequested;
        }
        catch (Exception error) when (Expected(error))
        {
            if (!token.IsCancellationRequested) ReportStatus(error.Message);
            return false;
        }
        finally
        {
            dailyBusy = false;
            NotifyDailyActions();
        }
    }

    private static string JoinOutcome(string text, string? detail) => detail is null ? text : $"{text} · {detail}";

    private void InvalidatePreview()
    {
        if (PreviewOpen) ClosePreview();
    }
}
