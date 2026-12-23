using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace HomeworkReminder.Desktop;

internal record ApiReply(bool Ok, string? Error);
internal sealed record RuntimeReply(bool Ok, string? Error, int ApiVersion, string? InstanceId, int Pid,
    bool DesktopDailyActions, bool DesktopGuardedShutdown, bool Busy, bool Updating, bool NeedsUpdate,
    string? RunningVersion, string? DiskVersion, bool Installed) : ApiReply(Ok, Error);
internal sealed record FirstUseReply(bool Ok, string? Error, string Stage, bool Active, bool Completed,
    bool Edge, int Days, AccountState Account, string? TaskId, string? ErrorCode, string? Activity,
    RunProgress? Progress, string[]? MissingCourses, string[]? FailedCourses, PreviewReply? Preview) : ApiReply(Ok, Error);
internal sealed record AssignmentListReply(bool Ok, string? Error, AssignmentRow[] Rows, Coverage? Cache) : ApiReply(Ok, Error);
internal sealed record Coverage(string? UpdatedAt, string[]? PublishBlockReasons);
internal sealed record ContentReply(bool Ok, string? Error, bool Ready, bool Stale, string? Text,
    string[]? AssetIds, string? CheckedAt, string? SourceVersion, ContentSummary? Summary, CropView? View) : ApiReply(Ok, Error);
internal sealed record ContentSummary(string? Text, string? Status, string? Reason);
internal sealed record AssignmentSupplement(string? Text, PreviewImage[]? Images);
internal sealed record AssignmentRow(string? ItemKey, string Source, string? Kind, string Course, string Title,
    string? Deadline, string? Note, string? SubmitState, bool Elective, bool ReminderExcluded,
    bool ContentStale, string? ContentError, string? ContentText,
    ContentSummary? ContentSummary, AssignmentSupplement? Supplement, string? ContentUrl, string? SubmitUrl, string? ResultUrl,
    string? Lid, int? IdentityGeneration, int? ManualId)
{
    public bool IsManual => Source == "手动";
    public string SourceLabel => IsManual ? "手动补录" : Kind == "test" ? "在线测试" : "平台作业";
    public DateTime? Due => DateTime.TryParse(Deadline, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
        ? date : null;
    public string Group => Due is not DateTime date ? "未设截止" : date < DateTime.Now ? "已过期" :
        (date.Date - DateTime.Today).Days switch { 0 => "今天", 1 => "明天", _ => "本周稍后" };
    public string DueTime => Due?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "—";
    public string DueDay => Due?.ToString("M/d", CultureInfo.InvariantCulture) ?? "";
    public string Summary => ContentSummary?.Text is { Length: > 0 } summary ? summary :
        IsManual ? Note ?? "未填写备注" : ContentSummary?.Status == "images" ? "作业要求见下方图片。" :
        ContentSummary?.Reason ?? "正文尚未就绪。";
    public string Audience => ReminderExcluded ? "已跳过班级和个人提醒" : Elective ? "选修 · 进入个人提醒" : "进入班级提醒 · 进入个人提醒";
    public string Submission => IsManual ? "" : SubmitState switch
    {
        "submitted" => "本人已提交", "pending" or "unsubmitted" => "本人未提交", _ => "提交状态未知",
    };
    public Uri? PlatformLink => new[] { SubmitState == "submitted" ? ResultUrl : SubmitUrl, ContentUrl, SubmitUrl, ResultUrl }
        .Select(value => Uri.TryCreate(value, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps &&
                         link.IsDefaultPort && link.UserInfo.Length == 0 &&
                         (link.Host == "buct.edu.cn" || link.Host.EndsWith(".buct.edu.cn", StringComparison.OrdinalIgnoreCase)) ? link : null)
        .FirstOrDefault(link => link is not null);
}

internal sealed record SubmitReply(bool Ok, string? Error, string? TaskId) : ApiReply(Ok, Error);
internal sealed record MutationReply(bool Ok, string? Error, string? Output) : ApiReply(Ok, Error);
internal sealed record TaskReply<TResult>(bool Ok, string? Error, string? Status, TResult? Result) : ApiReply(Ok, Error);
internal sealed record Delivery(string? Status, string? Error);
internal sealed record Audiences(string? ClassChannel, string? PersonalChannel);
internal sealed record ContentFollowup(int Requested, int Attempted, int Failed);
internal sealed record OperationReply(bool Ok, string? Error, int? Failed, Delivery? ClassDelivery,
    Delivery? PersonalDelivery, ContentFollowup? ContentFollowup) : ApiReply(Ok, Error);
internal sealed record RunList(bool Ok, string? Error, RunEntry[]? Active, RunEntry[]? History, string? NextCursor) : ApiReply(Ok, Error);
internal sealed record RunProgress(int Done, int Total, int Failed);
internal sealed record RunEvent(string? Message, double At);
internal sealed record RunEntry(string TaskId, string Op, string Status, RunProgress? Progress, RunEvent[]? Events,
    OperationReply? Summary, string? ClientRequestId, double CreatedAt)
{
    public string Label => Op switch
    {
        "fetch" => "检索北化在线", "content" => "获取正文", "preview" => "本地预览", "publish" => "发布提醒",
        "login" => "学校登录", "check-login" => "检查登录", "refresh-courses" => "刷新课程表",
        "first-use" => "首次使用引导", _ => Op,
    };
    public string Description
    {
        get
        {
            var state = Status switch
            {
                "running" => "运行中", "queued" => "排队中", "done" => "已完成", "partial" => "部分完成",
                "interrupted" => "已中断", "cancelled" => "已取消", _ => "执行失败",
            };
            var last = Events?.LastOrDefault()?.Message;
            var coverage = Progress is { Total: > 0 } p ? $" · 已完成 {p.Done}/{p.Total} 门课程" : "";
            var suffix = Status is "running" or "queued" ? last : Summary?.Error;
            if (Status is not ("running" or "queued") && Summary is { } result)
                suffix = DailyOutcome.Detail(result) ?? suffix;
            return $"{Label} · {state}{coverage}" + (string.IsNullOrWhiteSpace(suffix) ? "" : $" · {suffix}");
        }
    }
}

internal static class DailyOutcome
{
    public static string? Detail(OperationReply result)
    {
        if (result.ClassDelivery is not null || result.PersonalDelivery is not null)
            return $"班级提醒：{Describe(result.ClassDelivery)} · 个人提醒：{Describe(result.PersonalDelivery)}";
        if (result.ContentFollowup is { } bodies)
            return $"正文补齐 {bodies.Attempted}/{bodies.Requested} 条，失败 {bodies.Failed} 条";
        return null;
    }

    private static string Describe(Delivery? delivery)
    {
        var label = delivery?.Status switch
        {
            "sent" => "发送成功", "failed" => "发送失败", "deduped" => "去重跳过", "copied" => "已复制",
            "skipped" => "本次不发送", "unattempted" => "未执行", _ => "结果未知",
        };
        return string.IsNullOrWhiteSpace(delivery?.Error) ? label : $"{label}（{delivery.Error}）";
    }
}

internal sealed record ManualDraft(string Course, string Title, string Date, string Time, string Note);
internal sealed record PreviewImage(string AssetId, string? DeliveryAssetId, string? ItemKey, string? Course, string? Title, bool Supplement)
{
    public string Id => string.IsNullOrEmpty(DeliveryAssetId) ? AssetId : DeliveryAssetId;
    public string Caption => $"{Course} · {Title}";
}
internal sealed record PreviewReply(bool Ok, string? Error, bool Sent, string? Message, string? MessagePersonal,
    PreviewImage[]? Images, PreviewImage[]? ImagesPersonal, Coverage? Coverage, bool CacheBlocked,
    string? PublishRevision, Audiences? Audiences, int CountPersonal = 0) : ApiReply(Ok, Error);
internal sealed record DisplayPart(string? Text, BitmapSource? Image = null, string? Caption = null);

internal static partial class PreviewLayout
{
    internal sealed record Part(string? Text, PreviewImage? Image = null);

    [GeneratedRegex(@"^(?: {3}|\u3000{2})(?:作业(?:原图|图片)|补充图片)随提醒发送（\d+ 张）。\r?$", RegexOptions.Multiline)]
    private static partial Regex ImageMarker();

    public static IEnumerable<Part> Arrange(string message, PreviewImage[] images)
    {
        var lines = message.Split('\n');
        int Heading(PreviewImage image) => Array.FindIndex(lines, line => line.TrimEnd('\r') == $"• {image.Course}｜{image.Title}" ||
            line.TrimEnd('\r') == $"• {image.Course} 🎓选修｜{image.Title}");
        var groups = images.GroupBy(image => (image.ItemKey, image.Supplement))
            .OrderBy(group => Heading(group.First())).ThenBy(group => group.Key.Supplement).ToArray();
        var sections = ImageMarker().Split(message);
        if (sections.Length != groups.Length + 1)
        {
            yield return new Part(message);
            foreach (var image in images) yield return new Part(null, image);
            yield break;
        }

        for (int i = 0; i < sections.Length; i++)
        {
            var text = sections[i].Trim('\r', '\n');
            if (text.Length > 0) yield return new Part(text);
            if (i >= groups.Length) continue;
            foreach (var image in groups[i]) yield return new Part(null, image);
        }
    }
}
