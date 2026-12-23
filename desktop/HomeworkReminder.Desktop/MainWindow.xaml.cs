using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace HomeworkReminder.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel model;
    private readonly DispatcherTimer clock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer runsClock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1.4) };
    private readonly DispatcherTimer updateClock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(30) };
    private readonly CancellationTokenSource updateLifetime = new();
    private readonly InstalledUpdates? updates = null;
    private readonly StartupOptions startup;
    private Func<Task>? confirmation;
    private int? editingManual;
    private string loadedDays = "7";
    private bool compact;
    private bool firstUseOffered, firstUseOpen;

    internal MainWindow(StartupOptions options, bool updateProbe = false)
    {
        startup = options;
        model = new MainViewModel(options);
#if INSTALLER_BUILD
        if (!updateProbe && options.UserData is { } userData) updates = new InstalledUpdates(options.ProjectRoot, userData);
#endif
        InitializeComponent();
        DataContext = model;
        Loaded += async (_, _) =>
        {
            Width = Math.Min(Width, SystemParameters.WorkArea.Width);
            Height = Math.Min(Height, SystemParameters.WorkArea.Height);
            await ReloadAsync();
            await model.RefreshRunsAsync();
            await OfferFirstUseAsync();
        };
        clock.Tick += (_, _) => model.UpdateClock();
        clock.Start();
        runsClock.Tick += async (_, _) => await model.RefreshRunsAsync();
        runsClock.Start();
        if (updates is { Configured: true })
        {
            Loaded += async (_, _) => await updates.CheckAsync(updateLifetime.Token);
            updateClock.Tick += async (_, _) => await updates.CheckAsync(updateLifetime.Token);
            updateClock.Start();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        clock.Stop();
        runsClock.Stop();
        updateClock.Stop();
        updateLifetime.Cancel();
        updateLifetime.Dispose();
        model.Dispose();
        base.OnClosed(e);
    }

    private async Task ReloadAsync()
    {
        loadedDays = model.DaysText;
        await model.ReloadAsync();
    }

    private async void OnReload(object sender, RoutedEventArgs e)
    {
        await ReloadAsync();
        await OfferFirstUseAsync();
    }

    private async Task OfferFirstUseAsync(bool requested = false)
    {
        if (!IsVisible || !model.Backend.SupportsFirstUse) return;
        FirstUseAction.Visibility = Visibility.Visible;
        if (firstUseOpen || (!requested && firstUseOffered)) return;
        firstUseOpen = true;
        try
        {
            var state = await model.ReadFirstUseAsync();
            if (!IsVisible || state is null) return;
            firstUseOffered = true;
            if (state.Completed && !requested) return;
            var firstUse = new FirstUseWindow(this, model.Backend, state, model.RenderPreviewPartsAsync);
            firstUse.ShowDialog();
            if (firstUse.Saved) await model.RefreshAfterEditAsync();
            if (firstUse.OpenOptions) await OpenManagementAsync("WecomTab");
        }
        finally { firstUseOpen = false; }
    }

    private async void OnOpenFirstUse(object sender, RoutedEventArgs e) => await OfferFirstUseAsync(true);

    private async void OnDaysKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await ReloadAsync();
    }

    private async void OnDaysFocusLost(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (loadedDays != model.DaysText) await ReloadAsync();
    }

    private async void OnPreview(object sender, RoutedEventArgs e) => await ShowPreviewAsync();

    private async Task ShowPreviewAsync()
    {
        PreviewTabs.SelectedIndex = 0;
        var loading = model.OpenPreviewAsync();
        PreviewClose.Focus();
        await loading;
    }

    private void OnClosePreview(object sender, RoutedEventArgs e) => ClosePreview();

    private void ClosePreview()
    {
        model.ClosePreview();
        PreviewAction.Focus();
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (ConfirmationOverlay.Visibility == Visibility.Visible) ClearConfirmation();
        else if (ManualOverlay.Visibility == Visibility.Visible && ManualSaveButton.IsEnabled) ManualOverlay.Visibility = Visibility.Collapsed;
        else if (model.PreviewOpen) ClosePreview();
        else return;
        e.Handled = true;
    }

    private async void OnFetch(object sender, RoutedEventArgs e) => await model.FetchAsync();
    private async void OnRetryCourse(object sender, RoutedEventArgs e) => await model.RetryCourseAsync();
    private async void OnRefreshBody(object sender, RoutedEventArgs e) => await model.RefreshBodyAsync();

    private async void OnOpenAssignmentEditor(object sender, RoutedEventArgs e)
    {
        if (!model.CanEditAssignment || model.Selected is not { } item) return;
        var editor = new AssignmentEditor(this, model.Backend, item);
        editor.ShowDialog();
        if (editor.Saved) await model.RefreshAfterEditAsync();
    }

    private async void OnOpenRuns(object sender, RoutedEventArgs e) => await OpenManagementAsync("HistoryTab");
    private async void OnOpenManagement(object sender, RoutedEventArgs e) => await OpenManagementAsync("ListsTab");

    private async Task OpenManagementAsync(string page)
    {
        if (!model.CanManage) return;
        var manager = new ManagementWindow(this, model.Backend, model.IsBackendStopped,
            model.BackendStopped, model.ReconnectAsync, updates, ApplyUpdateAsync);
        manager.SelectPage(model.IsBackendStopped ? "RuntimeTab" : page);
        manager.ShowDialog();
        if (manager.Saved) await model.RefreshAfterEditAsync();
        if (manager.PreviewRequested && model.CanPreview) await ShowPreviewAsync();
    }

    private async Task ApplyUpdateAsync(CancellationToken token)
    {
        if (updates is null || firstUseOpen || ManualOverlay.Visibility == Visibility.Visible)
            throw new System.IO.IOException("请先完成当前引导或作业编辑。");
        await updates.PrepareApplyAsync(startup.Port, startup.InstanceId, token);
        Application.Current.Shutdown();
    }
    private void OnAddManual(object sender, RoutedEventArgs e) => OpenManual(null);

    private void OnEditManual(object sender, RoutedEventArgs e)
    {
        if (model.Selected?.ManualId is not null) OpenManual(model.Selected);
    }

    private void OpenManual(AssignmentRow? item)
    {
        editingManual = item?.ManualId;
        ManualHeading.Text = editingManual.HasValue ? "编辑手动作业" : "添加作业";
        ManualCourse.Text = item?.Course ?? "";
        ManualTitle.Text = item?.Title ?? "";
        ManualDate.Text = (item?.Due ?? DateTime.Today.AddDays(1)).ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture);
        ManualTime.Text = item?.Due?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "23:59";
        ManualNote.Text = item?.Note ?? "";
        ManualError.Text = "";
        ManualOverlay.Visibility = Visibility.Visible;
        ManualCourse.Focus();
    }

    private void OnCloseManual(object sender, RoutedEventArgs e)
    {
        if (ManualSaveButton.IsEnabled) ManualOverlay.Visibility = Visibility.Collapsed;
    }

    private async void OnSaveManual(object sender, RoutedEventArgs e)
    {
        ManualSaveButton.IsEnabled = false;
        ManualError.Text = "";
        try
        {
            var draft = new ManualDraft(ManualCourse.Text, ManualTitle.Text, ManualDate.Text, ManualTime.Text, ManualNote.Text);
            if (await model.SaveManualAsync(editingManual, draft)) ManualOverlay.Visibility = Visibility.Collapsed;
            else ManualError.Text = model.Status;
        }
        finally { ManualSaveButton.IsEnabled = true; }
    }

    private void OnCompleteManual(object sender, RoutedEventArgs e) => ConfirmManual(false);
    private void OnRemoveManual(object sender, RoutedEventArgs e) => ConfirmManual(true);

    private void ConfirmManual(bool remove)
    {
        if (model.Selected is not { ManualId: int id } row) return;
        ShowConfirmation(remove ? "删除这条手动作业？" : "标记为完成？", row.Title,
            remove ? "删除" : "标记完成", () => model.FinishManualAsync(id, remove));
    }

    private async void OnToggleReminder(object sender, RoutedEventArgs e)
    {
        if (model.Selected is not { } row || !model.CanToggleReminder) return;
        if (row.ReminderExcluded) { await model.ToggleReminderAsync(row); return; }
        ShowConfirmation("跳过这条作业的提醒？", $"{row.Title}\n本条会从班级及个人提醒中排除，仍可在列表中查看。",
            "确认排除", () => model.ToggleReminderAsync(row));
    }

    private void OnConfirmPublish(object sender, RoutedEventArgs e)
    {
        if (model.CanPublish)
            ShowConfirmation("提前发布提醒？", model.PublishConfirmation, "确认发布", model.PublishAsync);
    }

    private void ShowConfirmation(string heading, string body, string actionLabel, Func<Task> action)
    {
        confirmation = action;
        ConfirmationHeading.Text = heading;
        ConfirmationText.Text = body;
        ConfirmOperation.Content = actionLabel;
        ConfirmationOverlay.Visibility = Visibility.Visible;
        CancelOperation.Focus();
    }

    private void ClearConfirmation()
    {
        confirmation = null;
        ConfirmationOverlay.Visibility = Visibility.Collapsed;
    }

    private void OnCancelConfirmation(object sender, RoutedEventArgs e) => ClearConfirmation();

    private async void OnConfirmOperation(object sender, RoutedEventArgs e)
    {
        var action = confirmation;
        ClearConfirmation();
        if (action is not null) await action();
    }

    private void OnCopyClass(object sender, RoutedEventArgs e) => Copy(model.ClassMessage);
    private void OnCopyPersonal(object sender, RoutedEventArgs e) => Copy(model.PersonalMessage);

    private void Copy(string? message)
    {
        if (message is null) return;
        try
        {
            Clipboard.SetText(message);
            model.ReportStatus("提醒文案已复制。");
        }
        catch (ExternalException) { model.ReportStatus("剪贴板暂时被占用，请重试。"); }
    }

    private void OnOpenPlatform(object sender, RoutedEventArgs e)
    {
        if (model.Selected?.PlatformLink is not Uri link) return;
        try { Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { model.ReportStatus("无法打开系统浏览器。"); }
    }

    private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        PreviewPane.Width = Math.Min(510, Math.Max(0, e.NewSize.Width - 20));
        bool stacked = e.NewSize.Width < 840;
        if (compact == stacked) return;
        compact = stacked;
        ListColumn.Width = new GridLength(stacked ? 1 : 2, GridUnitType.Star);
        ListColumn.MaxWidth = stacked ? double.PositiveInfinity : 500;
        DetailColumn.Width = stacked ? new GridLength(0) : new GridLength(3, GridUnitType.Star);
        ListRow.Height = new GridLength(stacked ? 2 : 1, GridUnitType.Star);
        DetailRow.Height = stacked ? new GridLength(3, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(DetailPane, stacked ? 0 : 1);
        Grid.SetRow(DetailPane, stacked ? 1 : 0);
        ListPane.BorderThickness = stacked ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 0);
        DetailContent.Margin = stacked ? new Thickness(16, 9, 16, 13) : new Thickness(35, 18, 30, 20);
        Stats.Visibility = stacked ? Visibility.Collapsed : Visibility.Visible;
        CacheLabel.Visibility = stacked ? Visibility.Collapsed : Visibility.Visible;
    }
}
