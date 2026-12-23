using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace HomeworkReminder.Desktop;

internal sealed class FirstUseWindow : ToolWindow
{
    private readonly BackendClient backend;
    private readonly Func<PreviewReply, CancellationToken, Task<(DisplayPart[] Class, DisplayPart[] Personal)>> render;
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TextBlock step = Text("", "FirstUseStep");
    private readonly TextBlock detail = Text("", "FirstUseDetail");
    private readonly TextBlock outcome = Text("", "FirstUseOutcome");
    private readonly TextBox username = Input("FirstUseUsername", 160);
    private readonly PasswordBox password = Named(new PasswordBox { MaxLength = 4096, Margin = new Thickness(0, 0, 0, 6) }, "FirstUsePassword");
    private readonly StackPanel form = new();
    private readonly ItemsControl classParts;
    private readonly ItemsControl personalParts;
    private readonly Button primary, configure, edgeDownload;
    private FirstUseReply current;
    private string? shownPreview;
    private bool draftInitialized;
    public bool OpenOptions { get; private set; }

    public FirstUseWindow(Window owner, BackendClient backend, FirstUseReply initial,
        Func<PreviewReply, CancellationToken, Task<(DisplayPart[] Class, DisplayPart[] Personal)>> render)
        : base(owner, "首次使用", "FirstUseWindow", "FirstUseLater", "FirstUseStatus")
    {
        Title = "首次使用 · 每周作业提醒";
        this.backend = backend;
        this.render = render;
        current = initial;
        ((Button)Header.Children[0]).Content = "稍后继续";
        HeaderAction(AsyncButton("重新检测", "FirstUseRefresh", ReadAsync));
        primary = AsyncButton("保存并登录", "FirstUsePrimary", () => AdvanceAsync());
        primary.SetResourceReference(StyleProperty, "PrimaryButton");
        HeaderAction(primary);

        var welcome = Page("学校账号", "FirstUseWelcome");
        welcome.Children.Add(step);
        welcome.Children.Add(detail);
        AutomationProperties.SetLiveSetting(detail, AutomationLiveSetting.Polite);
        edgeDownload = Button("获取 Microsoft Edge", "FirstUseEdge", OpenEdgeDownload);
        Actions(welcome, edgeDownload);
        welcome.Children.Add(form);
        Field(form, "学校账号", username);
        Field(form, "学校密码", password);
        form.Children.Add(Text("已保存同一账号时，密码可留空。遇到验证码，请在随后打开的学校登录窗口完成。"));
        welcome.Children.Add(outcome);

        classParts = AddPreviewPage("班级预览", "FirstUseClass", "FirstUseClassText");
        personalParts = AddPreviewPage("个人预览", "FirstUsePersonal", "FirstUsePersonalText");
        configure = AsyncButton("开始使用并查看推送设置", "FirstUseConfigure", () => AdvanceAsync(true));
        HeaderAction(configure);
        Closed += (_, _) => { poll.Stop(); password.Clear(); };
        Loaded += async (_, _) =>
        {
            await WorkAsync(() => PresentAsync(initial));
            poll.Start();
        };
        poll.Tick += async (_, _) => { if (current.Active && !Working) await ReadAsync(); };
    }

    private ItemsControl AddPreviewPage(string label, string tabId, string id)
    {
        var page = Page(label, tabId);
        page.Children.Add(Text("本地预览"));
        var parts = Named(new ItemsControl { ItemTemplate = (DataTemplate)Owner.Resources["DocumentPart"] }, id);
        page.Children.Add(parts);
        return parts;
    }

    private Task ReadAsync() => WorkAsync(async () =>
        await PresentAsync(await backend.GetAsync<FirstUseReply>("api/first-use", Token)));

    private async Task AdvanceAsync(bool manage = false)
    {
        await WorkAsync(async () =>
        {
            if (current.Completed) { Saved = true; OpenOptions = manage; return; }
            if (current.Stage == "ready")
            {
                await PresentAsync(await backend.PostAsync<FirstUseReply>("api/first-use", new { action = "complete" }, Token));
                Saved = current.Completed;
                OpenOptions = manage && Saved;
                return;
            }
            if (current.Active || !current.Edge) return;
            var original = current.Account;
            var name = username.Text.Trim();
            if (name.Length == 0) { Report("请填写学校账号。"); return; }
            if (!original.PasswordSaved || !string.Equals(name, original.Username, StringComparison.Ordinal) || password.Password.Length > 0)
            {
                if (password.Password.Length == 0) { Report("请填写该账号的学校密码。"); return; }
                await backend.PostAsync<AccountState>("api/settings/account", new
                {
                    expected_revision = original.Revision,
                    action = "save",
                    username = name,
                    password = password.Password,
                    new_account = !original.PasswordSaved || name != original.Username,
                }, Token);
                password.Clear();
                await PresentAsync(await backend.GetAsync<FirstUseReply>("api/first-use", Token));
            }
            await PresentAsync(await backend.PostAsync<FirstUseReply>("api/first-use", new { action = "start" }, Token));
        }, "正在保存并读取首次使用进度…", "请点击重新检测后再试。");
        if (Saved) Close();
    }

    private async Task PresentAsync(FirstUseReply reply)
    {
        current = reply;
        if (!draftInitialized)
        {
            username.Text = reply.Account.Username ?? "";
            draftInitialized = true;
        }
        var ready = reply.Preview is not null;
        var stageLabel = reply.Stage switch
        {
            "courses" => "刷新课程表",
            "fetch" => "检索作业和在线测试",
            "preview" => "生成两份本地预览",
            "ready" => "首轮预览已就绪",
            "complete" => "首次使用已完成",
            _ => "登录北化在线",
        };
        step.Text = stageLabel;
        var info = !reply.Edge ? "未找到 Microsoft Edge。安装后点击「重新检测」。" :
            reply.Active && reply.Stage == "login" ? "请在学校登录窗口完成验证码。关闭该窗口可取消此次登录。" :
            reply.Active ? "可以稍后继续，已开始的任务会在后台运行。" :
            ready ? $"已完成未来 {reply.Days} 天的首轮检查。" : "登录后将自动刷新课程、检索作业并生成预览。";
        if (reply.Progress is { Total: > 0 } progress && reply.Active)
            info += $" 已完成 {progress.Done}/{progress.Total} 门课程。";
        detail.Text = info;
        var issues = (reply.MissingCourses ?? []).Concat(reply.FailedCourses ?? []).Distinct().ToArray();
        outcome.Text = issues.Length > 0 ? "需要重试的课程 " + string.Join("、", issues) : "";
        if (ready)
            outcome.Text = reply.Preview!.CountPersonal == 0 ? "近期无作业。" : $"近期有 {reply.Preview.CountPersonal} 条提醒。";
        Report(reply.Error ?? (reply.Active ? reply.Activity ?? stageLabel : ready ? outcome.Text : stageLabel));

        edgeDownload.Visibility = reply.Edge ? Visibility.Collapsed : Visibility.Visible;
        form.IsEnabled = !reply.Active && !ready && reply.Edge;
        primary.Content = reply.Completed ? "关闭" : ready ? "开始使用" : reply.Active ? "后台运行中" :
            (reply.Stage == "login" ? "保存并登录" : "继续");
        primary.IsEnabled = !reply.Active && (reply.Edge || ready);
        configure.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        ((TabItem)Tabs.Items[1]).IsEnabled = ready;
        ((TabItem)Tabs.Items[2]).IsEnabled = ready;

        if (reply.Preview is not { Message: not null, MessagePersonal: not null } preview)
        {
            shownPreview = null;
            classParts.ItemsSource = null;
            personalParts.ItemsSource = null;
            Tabs.SelectedIndex = 0;
            return;
        }
        if (shownPreview == reply.TaskId) return;
        shownPreview = reply.TaskId;
        classParts.ItemsSource = new[] { new DisplayPart(preview.Message) };
        personalParts.ItemsSource = new[] { new DisplayPart(preview.MessagePersonal) };
        Tabs.SelectedIndex = 1;
        var parts = await render(preview, Token);
        classParts.ItemsSource = parts.Class;
        personalParts.ItemsSource = parts.Personal;
    }

    protected override void OnWorkFinished()
    {
        primary.IsEnabled = !current.Active && (current.Edge || current.Preview is not null);
        configure.IsEnabled = current.Preview is not null;
    }

    private void OpenEdgeDownload()
    {
        try { Process.Start(new ProcessStartInfo("https://explore.microsoft.com/en-us/edge/download") { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { Report("无法打开 Microsoft Edge 下载页。"); }
    }
}
