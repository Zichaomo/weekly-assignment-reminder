using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace HomeworkReminder.Desktop;

internal sealed partial class ManagementWindow
{
    private static readonly Option[] Channels = [new("clipboard", "复制到剪贴板"), new("wecom", "企业微信"),
        new("none", "仅生成本地文案"), new("pushplus", "PushPlus"), new("wechat", "桌面微信")];
    private static readonly (string Key, string Name)[] Hooks =
    [
        ("wecom_webhook", "主用地址"), ("wecom_webhook_test", "测试群地址"),
        ("wecom_webhook_prod", "正式群备用地址"), ("personal_webhook", "个人提醒地址"),
    ];

    private readonly TextBox username = Input("SchoolUsername", 160);
    private readonly PasswordBox password = Named(new PasswordBox { MaxLength = 4096 }, "SchoolPassword");
    private readonly CheckBox newAccount = new() { Content = "作为新账号使用单独缓存" };
    private readonly TextBlock accountSummary = Text("", "AccountSummary");
    private readonly ComboBox mainChannel = Named(new ComboBox(), "ClassChannel");
    private readonly ComboBox personalChannel = Named(new ComboBox(), "PersonalChannel");
    private readonly CheckBox personalEnabled = new() { Content = "启用个人完整提醒" };
    private readonly Dictionary<string, (PasswordBox Value, CheckBox Clear, TextBlock State)> hooks = new();
    private readonly TextBlock wecomSummary = Text("", "WecomSummary");
    private readonly TextBlock setupSummary = Text("", "SetupSummary");
    private readonly TextBox pythonPath = Input("PythonPath", 350);
    private readonly StackPanel pythonControls = new();
    private Button? completeSetup;
    private AccountState? account;
    private WecomState? wecom;
    private SetupState? setup;

    private void BuildSettings()
    {
        var accounts = Page("学校账号", "AccountTab");
        accounts.Children.Add(accountSummary);
        Field(accounts, "学校账号", username);
        Field(accounts, "密码（已有密码时可留空）", password);
        accounts.Children.Add(newAccount);
        Actions(accounts, AsyncButton("保存账号", "SaveAccount", () => ChangeAccountAsync("save")),
            AsyncButton("从 Edge 导入", "ImportAccount", () => ChangeAccountAsync("import-edge")),
            AsyncButton("清除已保存凭据", "ClearAccount", () => ChangeAccountAsync("clear")));
        Actions(accounts, AsyncButton("登录北化在线", "SchoolLogin", () => LoginAsync("login")),
            AsyncButton("检查登录", "CheckSchoolLogin", () => LoginAsync("check-login")));

        var channels = Page("企微推送", "WecomTab");
        channels.Children.Add(Text("地址留空保留现有值。保存设置后，可从提醒预览核对两个通道。"));
        channels.Children.Add(wecomSummary);
        SetOptions(mainChannel, Channels, "clipboard");
        Field(channels, "班级提醒渠道", mainChannel);
        foreach (var (key, name) in Hooks)
        {
            var value = Named(new PasswordBox { MaxLength = 2048 }, key);
            var clear = new CheckBox { Content = "清除已保存地址", Margin = new Thickness(0, 2, 8, 3) };
            var state = Text("");
            Field(channels, name, value);
            Actions(channels, clear, state);
            hooks[key] = (value, clear, state);
        }
        channels.Children.Add(personalEnabled);
        SetOptions(personalChannel, Channels, "wecom");
        Field(channels, "个人提醒渠道", personalChannel);
        Actions(channels, AsyncButton("保存推送设置", "SaveWecom", SaveWecomAsync));

        var deployment = Page("环境与部署", "SetupTab");
        deployment.Children.Add(setupSummary);
        deployment.Children.Add(pythonControls);
        Field(pythonControls, "指定 Python（留空采用自动查找）", pythonPath);
        Actions(pythonControls, Button("选择 python.exe", "ChoosePython", ChoosePython),
            AsyncButton("检查并保存解释器", "SavePython", SavePythonAsync));
        completeSetup = AsyncButton("完成部署", "CompleteSetup", CompleteSetupAsync);
        Actions(deployment, AsyncButton("刷新课程表", "SetupRefreshCourses", RefreshCoursesAsync), completeSetup);
        deployment.Children.Add(Text("选择的解释器会在后台下次启动时生效。登录与推送设置可在对应标签页完成。"));
        Closed += (_, _) =>
        {
            password.Clear();
            foreach (var h in hooks.Values) h.Value.Clear();
        };
    }

    private async Task ReadAccountAsync(bool preserveDraft)
    {
        var current = await backend.GetAsync<AccountState>("api/settings/account", Token);
        SetAccount(current, preserveDraft && account is not null);
    }

    private void SetAccount(AccountState state, bool preserveDraft = false)
    {
        account = state;
        if (!preserveDraft)
        {
            username.Text = state.Username ?? "";
            password.Clear();
            newAccount.IsChecked = false;
        }
        accountSummary.Text = !string.IsNullOrWhiteSpace(state.Error) ? state.Error
            : (state.PasswordSaved ? "本机已保存学校凭据。" : "本机暂无学校凭据。") +
            (state.NeedsLogin ? " 请重新登录并检索。" : state.SessionSaved ? " 已有本地会话，可检查登录状态。" : "");
    }

    private Task ChangeAccountAsync(string action) => WorkAsync(async () =>
    {
        if (account is null) throw new IOException("请先读取账号设置。");
        if (action == "import-edge" && !Confirm("导入学校账号", "读取当前 Windows 用户在 Edge 保存的学校账号凭据？")) return;
        if (action == "clear" && !Confirm("清除学校凭据", "清除本程序保存的学校账号凭据？")) return;
        var result = await backend.PostAsync<AccountState>("api/settings/account", new
        {
            action, expected_revision = account.Revision,
            username = action == "save" ? username.Text : "",
            password = action == "save" ? password.Password : "",
            new_account = newAccount.IsChecked == true,
        }, Token, 25);
        Saved = true;
        SetAccount(result);
        InvalidateSettings("AccountTab");
        Report(action == "clear" ? "已清除保存的账号凭据。" : "学校账号设置已保存。请重新登录并检索。");
    }, conflict: "当前输入保留。刷新当前页后核对再保存。");

    private Task LoginAsync(string op) => WorkAsync(async () =>
    {
        await RunAsync(op, TimeSpan.FromMinutes(5));
        Saved = true;
        await ReadAccountAsync(false);
        InvalidateSettings("AccountTab");
        Report("已验证北化在线登录。");
    }, op == "login" ? "正在登录。有验证码时，请在学校登录窗口完成验证。" : "正在检查学校登录状态…");

    private async Task ReadWecomAsync(bool preserveDraft)
    {
        var current = await backend.GetAsync<WecomState>("api/settings/wecom", Token);
        SetWecom(current, preserveDraft && wecom is not null);
    }

    private void SetWecom(WecomState state, bool preserveDraft = false)
    {
        wecom = state;
        var channels = Channels.Where(channel => state.AvailableChannels?.Contains(channel.Key) != false).ToArray();
        SetOptions(mainChannel, channels, preserveDraft ? Choice(mainChannel) : state.Channel);
        SetOptions(personalChannel, channels, preserveDraft ? Choice(personalChannel) : state.PersonalChannel);
        if (!preserveDraft)
        {
            personalEnabled.IsChecked = state.PersonalEnabled;
        }
        wecomSummary.Text = state.EnvironmentOverride ? "主用地址目前由环境变量覆盖。" : "";
        foreach (var (key, fields) in hooks)
        {
            if (!preserveDraft) { fields.Value.Clear(); fields.Clear.IsChecked = false; }
            fields.State.Text = state.Configured.GetValueOrDefault(key) ? "已配置" : "未配置";
        }
    }

    private Task SaveWecomAsync() => WorkAsync(async () =>
    {
        if (wecom is null) throw new IOException("请先读取推送设置。");
        var request = new Dictionary<string, object>
        {
            ["expected_revision"] = wecom.Revision, ["channel"] = Choice(mainChannel),
            ["personal_channel"] = Choice(personalChannel), ["personal_enabled"] = personalEnabled.IsChecked == true,
        };
        foreach (var (key, fields) in hooks)
        {
            request[key] = fields.Value.Password;
            request["clear_" + key] = fields.Clear.IsChecked == true;
        }
        var result = await backend.PostAsync<WecomState>("api/settings/wecom", request, Token, 15);
        Saved = true;
        SetWecom(result);
        InvalidateSettings("WecomTab");
        Report("推送设置已保存。");
    }, conflict: "当前输入保留。刷新当前页后核对再保存。");

    private async Task ReadSetupAsync(bool preserveDraft)
    {
        var current = await backend.GetAsync<SetupState>("api/setup", Token);
        SetSetup(current, preserveDraft && setup is not null);
    }

    private void SetSetup(SetupState state, bool preserveDraft = false)
    {
        setup = state;
        pythonControls.Visibility = state.Installed ? Visibility.Collapsed : Visibility.Visible;
        if (completeSetup is not null)
            completeSetup.Visibility = state.Installed ? Visibility.Collapsed : Visibility.Visible;
        if (!preserveDraft) pythonPath.Text = state.SelectedPythonPath ?? "";
        static string Available(bool ready) => ready ? "可用" : "缺失";
        setupSummary.Text = $"{(state.Installed ? "随包" : "当前")} Python {state.Python} · {state.PythonPath}\n" +
            $"Playwright {Available(state.Playwright)} · Pillow {Available(state.Pillow)} · Edge {Available(state.Edge)}\n" +
            $"学校会话 {(state.Account?.SessionSaved == true ? "已保存" : "待登录")} · 本地课程 {state.CourseCount} 门 · " +
            (state.NeedsSetup ? "待完成部署" : "部署已完成");
        if (!string.IsNullOrEmpty(state.SelectedPythonPath) && !state.SelectedPythonAvailable)
            setupSummary.Text += "\n目前找不到已选解释器，请重新选择。";
    }

    private void ChoosePython()
    {
        var dialog = new OpenFileDialog { Filter = "Python 解释器 (python.exe)|python.exe", FileName = "python.exe" };
        if (dialog.ShowDialog(this) == true) pythonPath.Text = dialog.FileName;
    }

    private Task SavePythonAsync() => WorkAsync(async () =>
    {
        if (setup is null) throw new IOException("请先读取部署状态。");
        var state = await backend.PostAsync<SetupState>("api/settings/python",
            new { expected_revision = setup.Revision, python_path = pythonPath.Text.Trim() }, Token, 20);
        SetSetup(state);
        Saved = true;
        InvalidateSettings("SetupTab");
        Report("解释器设置已保存。");
    }, "正在检测所选解释器…", "当前路径保留。刷新当前页后核对再保存。");

    private Task CompleteSetupAsync() => WorkAsync(async () =>
    {
        if (setup is null) throw new IOException("请先读取部署状态。");
        await backend.PostAsync<ApiReply>("api/setup", new { expected_revision = setup.Revision }, Token);
        await ReadSetupAsync(false);
        InvalidateSettings("SetupTab");
        Report("部署状态已保存。");
    }, conflict: "刷新当前页后再次确认。");

    private void InvalidateSettings(string keep)
    {
        foreach (var page in new[] { "AccountTab", "WecomTab", "SetupTab" })
            if (page != keep) loadedTabs.Remove(page);
    }
}
