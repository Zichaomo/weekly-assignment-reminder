using System.Text.Json;

namespace HomeworkReminder.Desktop;

internal sealed record CropRegion(string AssetId, double[] Box, string Origin = "manual");
internal sealed record CropView(string Revision, CropRegion[]? Regions, string[]? FoldedBlockIds, string? Summary);
internal sealed record SupplementImage(string AssetId);
internal sealed record SupplementState(string Revision, int IdentityGeneration, string Text, SupplementImage[] Images);
internal sealed record SupplementReply(bool Ok, string? Error, SupplementState Supplement) : ApiReply(Ok, Error);
internal sealed record ViewExport(bool Ok, string? Error, JsonElement Views, string ExportedAt, string Scope) : ApiReply(Ok, Error);
internal sealed record CourseEntry(string Lid, string? Name)
{
    public string Label => $"{Name ?? "未命名课程"} · {Lid}";
}
internal sealed record CourseDirectory(bool Ok, string? Error, CourseEntry[]? Courses,
    CourseEntry[]? Blacklist, string[]? Unknown, string[]? UnknownLids) : ApiReply(Ok, Error);
internal sealed record CourseRule(string Id, string Course, string Match, string Mode, int Lines, bool Builtin = false, bool Customized = false)
{
    public string Label => $"{Course} · {(Match == "prefix" ? "前缀" : "全名")}";
}
internal sealed record CourseRuleState(bool Ok, string? Error, string Revision, CourseRule[] Rules, Dictionary<string, string> Modes) : ApiReply(Ok, Error);
internal sealed record RuleSample(string ItemKey, string? Course, string? Title, bool NeedsRule, int LineCount)
{
    public string Label => $"{Course} · {Title}（{LineCount} 行）" + (NeedsRule ? " · 待配置规则" : "");
}
internal sealed record RuleSamples(bool Ok, string? Error, RuleSample[] Items) : ApiReply(Ok, Error);
internal sealed record RuleTrial(bool Ok, string? Error, string? PushText, string? Status, string? Reason) : ApiReply(Ok, Error);
internal sealed record AccountState(bool Ok, string? Error, string Revision, string? Username,
    bool PasswordSaved, bool SessionSaved, bool NeedsLogin, string? Source) : ApiReply(Ok, Error);
internal sealed record WecomState(bool Ok, string? Error, string Revision, string Channel,
    Dictionary<string, bool> Configured, string PersonalChannel, bool PersonalEnabled, bool EnvironmentOverride,
    string[]? AvailableChannels) : ApiReply(Ok, Error);
internal sealed record SetupState(bool Ok, string? Error, string Revision, bool NeedsSetup, string? Python, string? PythonPath,
    string? SelectedPythonPath, bool SelectedPythonAvailable, bool Playwright, bool Pillow, bool Edge, int CourseCount,
    AccountState? Account, WecomState? Wecom, bool Installed) : ApiReply(Ok, Error);
internal sealed record ScheduleTask(string Name, bool Registered, bool Enabled, bool MatchesProject, int? State,
    int? Days, string? ScheduleTime, string? NextRun, string? LastRun, int? LastResult);
internal sealed record ScheduleAttempt(string? Time, bool? Ok, string? Channel, string? Error);
internal sealed record ScheduleReceipt(string? Time, string? Channel);
internal sealed record ScheduleState(bool Ok, string? Error, string Revision, bool Available, ScheduleTask[] Tasks,
    ScheduleAttempt? LastAttempt, Dictionary<string, ScheduleReceipt>? LastSuccess) : ApiReply(Ok, Error);
internal sealed record ScheduleChange(bool Ok, string? Error, string? Note, ScheduleState? Schedule) : ApiReply(Ok, Error);
internal sealed record ScheduledFailure(string? Time, string? Reason);
internal sealed record ConsoleConfig(bool Ok, string? Error, ScheduledFailure? ScheduledFailure) : ApiReply(Ok, Error);
