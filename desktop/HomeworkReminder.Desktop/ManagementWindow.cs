using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace HomeworkReminder.Desktop;

internal sealed partial class ManagementWindow : ToolWindow
{
    private readonly BackendClient backend;
    private readonly Action stopped;
    private readonly Func<Task> reconnect;
    private readonly InstalledUpdates? updates;
    private readonly Func<CancellationToken, Task> applyUpdate;
    private readonly ComboBox listKind = Named(new ComboBox(), "ListKind");
    private readonly TextBox listCourse = Input("ListCourse", 160);
    private readonly ListBox allCourses = Named(new ListBox { Height = 112, DisplayMemberPath = "Label" }, "AvailableCourses");
    private readonly ListBox listMembers = Named(new ListBox { Height = 112, DisplayMemberPath = "Label" }, "ListMembers");
    private readonly TextBlock listDescription = Text("");
    private readonly ComboBox rulePicker = Named(new ComboBox { DisplayMemberPath = "Label" }, "SavedRules");
    private readonly TextBox ruleCourse = Input("RuleCourse", 160);
    private readonly ComboBox ruleMatch = Named(new ComboBox(), "RuleMatch");
    private readonly ComboBox ruleMode = Named(new ComboBox(), "RuleMode");
    private readonly TextBox ruleLines = Input("RuleLines", 2);
    private readonly ComboBox samplePicker = Named(new ComboBox { DisplayMemberPath = "Label" }, "RuleSample");
    private readonly TextBox sampleText = Input("RuleSampleText", 30000, 4);
    private readonly TextBlock trialText = Text("", "RuleTrialResult");
    private CourseRuleState? rules;
    private RuleSample[] samples = [];
    private CourseEntry[] directory = [];
    private readonly Dictionary<string, CourseEntry[]> members = new();
    private string ruleId = "";
    private bool populatingRules, pendingTabRead;

    private sealed record Option(string Key, string Label);
    private static readonly Option[] ListKinds = [
        new("course", "课程黑名单"), new("test", "测试黑名单"), new("elective", "选修课名单"),
    ];
    private static readonly Option[] Matches = [new("exact", "课程全名"), new("prefix", "名称前缀")];

    public ManagementWindow(Window owner, BackendClient backend, bool wasStopped, Action stopped, Func<Task> reconnect,
        InstalledUpdates? updates, Func<CancellationToken, Task> applyUpdate)
        : base(owner, "管理与设置", "ManagementWindow", "CloseManagement", "ManagementStatus")
    {
        this.backend = backend;
        backendStopped = wasStopped;
        this.stopped = stopped;
        this.reconnect = reconnect;
        this.updates = updates;
        this.applyUpdate = applyUpdate;
        HeaderAction(AsyncButton("刷新当前页", "RefreshManagement", RefreshSelectedAsync));
        BuildLists();
        BuildRules();
        BuildSettings();
        BuildSystem();
        Tabs.SelectionChanged += async (sender, args) =>
        {
            if (!IsLoaded || !ReferenceEquals(sender, args.Source)) return;
            if (Working) pendingTabRead = true;
            else await RefreshSelectedAsync(false);
        };
        Loaded += async (_, _) => await RefreshSelectedAsync(false);
    }

    private async Task RefreshSelectedAsync() => await RefreshSelectedAsync(true);

    protected override void OnWorkFinished()
    {
        if (!pendingTabRead) return;
        pendingTabRead = false;
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (IsLoaded) await RefreshSelectedAsync(false);
        }));
    }

    private Task RefreshSelectedAsync(bool force) => WorkAsync(async () =>
    {
        if (Tabs.SelectedItem is not TabItem tab) return;
        var page = System.Windows.Automation.AutomationProperties.GetAutomationId(tab);
        if (!force && loadedTabs.Contains(page)) return;
        switch (page)
        {
            case "ListsTab": await ReadListsAsync(); break;
            case "RulesTab": await ReadRulesAsync(force); break;
            case "AccountTab": await ReadAccountAsync(force); break;
            case "WecomTab": await ReadWecomAsync(force); break;
            case "SetupTab": await ReadSetupAsync(force); break;
            case "ScheduleTab": await ReadScheduleAsync(force); break;
            case "RuntimeTab": await ReadRuntimeAsync(); break;
            case "HistoryTab": await ReadHistoryAsync(false); break;
        }
        loadedTabs.Add(page);
        Report(force ? "已读取最新状态。请核对当前输入后保存。" : "已读取本机数据。");
    });

    private readonly HashSet<string> loadedTabs = [];

    private void BuildLists()
    {
        var page = Page("课程名单", "ListsTab");
        SetOptions(listKind, ListKinds, "course");
        Field(page, "名单类别", listKind);
        page.Children.Add(listDescription);
        Field(page, "查找课程，或输入课程编号", listCourse);
        Field(page, "可加入", allCourses);
        Actions(page, AsyncButton("加入名单", "AddCourse", () => ChangeListAsync("apply")));
        Field(page, "名单内", listMembers);
        Actions(page, AsyncButton("移出名单", "RemoveCourse", () => ChangeListAsync("remove")),
            AsyncButton("刷新课程表", "RefreshCourses", RefreshCoursesAsync));
        listKind.SelectionChanged += (_, _) => ShowLists();
        listCourse.TextChanged += (_, _) => ShowLists();
    }

    private async Task ReadListsAsync()
    {
        var courseRequest = backend.GetAsync<CourseDirectory>("api/courses", Token);
        var requests = ListKinds.ToDictionary(kind => kind.Key,
            kind => backend.GetAsync<CourseDirectory>($"api/blacklist?kind={kind.Key}", Token));
        await Task.WhenAll(requests.Values.Append(courseRequest));
        directory = (await courseRequest).Courses ?? [];
        foreach (var (key, request) in requests) members[key] = (await request).Blacklist ?? [];
        ShowLists();
    }

    private void ShowLists()
    {
        var kind = Choice(listKind);
        listDescription.Text = kind switch
        {
            "test" => "跳过该课程的在线测试，作业照常检索。",
            "elective" => "课程照常检索，提醒只进个人通道。",
            _ => "跳过整个课程的作业和在线测试。",
        };
        var active = members.GetValueOrDefault(kind) ?? [];
        var ids = active.Select(course => course.Lid).ToHashSet();
        var query = listCourse.Text.Trim();
        bool Match(CourseEntry course) => course.Label.Contains(query, StringComparison.OrdinalIgnoreCase);
        allCourses.ItemsSource = directory.Where(course => !ids.Contains(course.Lid) && Match(course)).ToArray();
        listMembers.ItemsSource = active.Where(Match).ToArray();
    }

    private Task ChangeListAsync(string action) => WorkAsync(async () =>
    {
        bool add = action == "apply";
        var selected = (add ? allCourses : listMembers).SelectedItem as CourseEntry;
        var typed = listCourse.Text.Trim();
        var kind = Choice(listKind);
        var local = (add ? directory : members.GetValueOrDefault(kind) ?? [])
            .Where(course => course.Lid == typed || course.Name == typed).Take(2).ToArray();
        var lid = selected?.Lid ?? (local.Length == 1 ? local[0].Lid : null);
        if (lid is null && (kind != "elective" || !add || typed.Length == 0))
            throw new IOException("请选择课程，或输入唯一匹配的课程编号。");
        var result = await backend.PostAsync<CourseDirectory>("api/blacklist",
            new { action, kind, lids = new[] { lid ?? typed } }, Token);
        if (result.Unknown?.Length > 0 || result.UnknownLids?.Length > 0) throw new IOException("课程未能唯一匹配，请使用课程编号。");
        Saved = true;
        await ReadListsAsync();
        Report("名单已保存。");
    });

    private Task RefreshCoursesAsync() => WorkAsync(async () =>
    {
        await RunAsync("refresh-courses", TimeSpan.FromMinutes(5));
        Saved = true;
        await ReadListsAsync();
        await ReadSetupAsync(false);
        Report("课程表已刷新。");
    }, "正在刷新课程表…");

    private void BuildRules()
    {
        var page = Page("课程正文规则", "RulesTab");
        Field(page, "已有规则", rulePicker);
        Actions(page, Button("新建规则", "NewRule", NewRule));
        Field(page, "课程名称", ruleCourse);
        SetOptions(ruleMatch, Matches, "exact");
        Field(page, "匹配方式", ruleMatch);
        Field(page, "正文策略", ruleMode);
        Field(page, "推送正文行数（1–20）", ruleLines);
        Actions(page, AsyncButton("保存规则", "SaveRule", () => ChangeRuleAsync("save")),
            AsyncButton("恢复默认或移除自定义规则", "ResetRule", () => ChangeRuleAsync("reset")));
        Field(page, "试用作业样本（可选）", samplePicker);
        Field(page, "或粘贴试用正文", sampleText);
        Actions(page, AsyncButton("试算推送正文", "TryRule", TryRuleAsync),
            Button("清除样本选择", "ClearSample", () => samplePicker.SelectedIndex = -1));
        page.Children.Add(trialText);
        rulePicker.SelectionChanged += (_, _) =>
        {
            if (!populatingRules && rulePicker.SelectedItem is CourseRule rule) ApplyRule(rule);
        };
        ruleCourse.TextChanged += (_, _) => FilterSamples();
        ruleMatch.SelectionChanged += (_, _) => FilterSamples();
    }

    private async Task ReadRulesAsync(bool preserveDraft)
    {
        var state = backend.GetAsync<CourseRuleState>("api/course-rules", Token);
        var choices = backend.GetAsync<RuleSamples>("api/course-rules/samples", Token);
        await Task.WhenAll(state, choices);
        samples = (await choices).Items;
        SetRuleState(await state, preserveDraft && rules is not null);
    }

    private void SetRuleState(CourseRuleState state, bool keepDraft)
    {
        rules = state;
        populatingRules = true;
        try
        {
            var oldMode = Choice(ruleMode);
            rulePicker.ItemsSource = state.Rules;
            rulePicker.SelectedItem = state.Rules.FirstOrDefault(rule => rule.Id == ruleId);
            SetOptions(ruleMode, state.Modes.Select(pair => new Option(pair.Key, pair.Value)).ToArray(), oldMode);
            if (!keepDraft)
            {
                if (rulePicker.SelectedItem is CourseRule rule) ApplyRule(rule);
                else NewRule();
            }
        }
        finally { populatingRules = false; }
        FilterSamples();
    }

    private void FilterSamples()
    {
        var name = ruleCourse.Text.Trim();
        var prefix = Choice(ruleMatch) == "prefix";
        var current = samplePicker.SelectedItem as RuleSample;
        var options = samples.Where(sample => sample.Course == name ||
            (name.Length > 0 && prefix && sample.Course?.StartsWith(name, StringComparison.Ordinal) == true)).ToArray();
        samplePicker.ItemsSource = options;
        samplePicker.SelectedItem = options.FirstOrDefault(sample => sample.ItemKey == current?.ItemKey);
    }

    private void ApplyRule(CourseRule rule)
    {
        ruleId = rule.Id;
        ruleCourse.Text = rule.Course;
        ruleMatch.SelectedValue = rule.Match;
        ruleMode.SelectedValue = rule.Mode;
        ruleLines.Text = rule.Lines.ToString(CultureInfo.InvariantCulture);
    }

    private void NewRule()
    {
        rulePicker.SelectedIndex = -1;
        ApplyRule(new CourseRule(Guid.NewGuid().ToString("N"), "", "exact", "full", 3));
    }

    private CourseRule RuleDraft()
    {
        if (ruleCourse.Text.Trim().Length == 0 || !int.TryParse(ruleLines.Text, out var lines) || lines is < 1 or > 20)
            throw new IOException("请填写课程名称和 1–20 的正文行数。");
        return new CourseRule(ruleId, ruleCourse.Text.Trim(), Choice(ruleMatch), Choice(ruleMode), lines);
    }

    private Task ChangeRuleAsync(string action) => WorkAsync(async () =>
    {
        if (rules is null) return;
        object request;
        if (action == "reset")
        {
            if (rulePicker.SelectedItem is not CourseRule { Customized: true } rule)
                throw new IOException("请选择已经自定义的规则。");
            if (!Confirm("恢复课程规则", "恢复内置规则或移除此自定义规则？")) return;
            request = new { action, expected_revision = rules.Revision, id = rule.Id };
        }
        else request = new { action, expected_revision = rules.Revision, rule = RuleDraft() };
        var state = await backend.PostAsync<CourseRuleState>("api/course-rules", request, Token);
        Saved = true;
        SetRuleState(state, false);
        Report(action == "save" ? "课程规则已保存。" : "规则已恢复。");
    }, conflict: "当前输入保留。刷新当前页后核对再保存。");

    private Task TryRuleAsync() => WorkAsync(async () =>
    {
        var result = await backend.PostAsync<RuleTrial>("api/course-rules/preview", new
        {
            rule = RuleDraft(),
            item_key = (samplePicker.SelectedItem as RuleSample)?.ItemKey,
            text = sampleText.Text,
        }, Token);
        trialText.Text = string.Join("\n", new[] { result.PushText, result.Reason }.Where(line => !string.IsNullOrWhiteSpace(line)));
        Report("试算完成。");
    });

    private async Task RunAsync(string op, TimeSpan timeout)
    {
        var id = await backend.SubmitAsync(new { op }, Token);
        var result = await backend.WaitForTaskAsync<OperationReply>(id, timeout, Token);
        if (result.Status != "done" || result.Result?.Ok != true)
            throw new IOException(result.Result?.Error ?? result.Error ?? "操作未完成，请查看运行记录。");
    }

    private static string Choice(ComboBox field) => field.SelectedValue as string ?? "";

    private static void SetOptions(ComboBox field, Option[] options, string key)
    {
        field.DisplayMemberPath = "Label";
        field.SelectedValuePath = "Key";
        field.ItemsSource = options;
        field.SelectedValue = key;
        if (field.SelectedIndex < 0 && options.Length > 0) field.SelectedIndex = 0;
    }
}
