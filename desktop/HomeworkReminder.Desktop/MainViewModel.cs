using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace HomeworkReminder.Desktop;

internal sealed partial class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly BackendClient backend;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? listRequest, detailRequest, previewRequest;
    private AssignmentRow[] assignments = [];
    private AssignmentRow? selected;
    private string filter = "";
    private DateTime lastTick = DateTime.Now;
    private bool connected, includeExpired, previewOpen;
    private int days = 7;

    public MainViewModel(StartupOptions options)
    {
        backend = new BackendClient(options);
        Rows = CreateRows();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    private void Changed(params string[] names) { foreach (var name in names) Changed(name); }

    public ListCollectionView Rows { get; private set; }
    public string CacheStatus { get; private set; } = "正在读取本地缓存…";
    public string Status { get; private set; } = "正在连接项目后台…";
    public bool CanPreview => connected;
    public bool CanEditAssignment => CanRunOperations && Selected is { IsManual: false, Kind: not "test", ItemKey.Length: > 0 };
    public bool CanManage => connected || IsBackendStopped;
    public bool IsBackendStopped { get; private set; }
    internal BackendClient Backend => backend;

    internal void BackendStopped()
    {
        connected = false;
        IsBackendStopped = true;
        activeRuns = [];
        InvalidatePreview();
        ReportStatus("后台已停止。点击“读取本地缓存”可重新启动。");
        Changed(nameof(CanPreview), nameof(CanManage), nameof(HasActiveTasks), nameof(TaskProgress));
        NotifyDailyActions();
    }

    internal async Task ReconnectAsync()
    {
        await backend.ConnectAsync(lifetime.Token);
        await ReloadAsync();
    }

    internal async Task RefreshAfterEditAsync()
    {
        if (IsBackendStopped) return;
        InvalidatePreview();
        await ReloadAsync();
    }
    public bool HasRows => !Rows.IsEmpty;
    public string Today => DateTime.Now.ToString("M月d日 · dddd", CultureInfo.GetCultureInfo("zh-CN"));
    public string Statistics => $"共 {Rows.Count} 项 · 在线测试 {Rows.OfType<AssignmentRow>().Count(row => row.Kind == "test")} · 选修 {Rows.OfType<AssignmentRow>().Count(row => row.Elective)}";
    public string DueDate => Selected?.Due?.ToString("M月d日 dddd HH:mm", CultureInfo.GetCultureInfo("zh-CN")) ?? "未设截止";
    public string Remaining
    {
        get
        {
            if (Selected?.Due is not DateTime due) return "—";
            var left = due - DateTime.Now;
            if (left < TimeSpan.Zero) return "已逾期";
            return left.TotalDays >= 1 ? $"{left.Days} 天 {left.Hours} 小时" : $"{left.Hours} 小时 {left.Minutes} 分";
        }
    }
    public double DeadlineProgress => Selected?.Due is DateTime due
        ? 100 * Math.Clamp(1 - (due - DateTime.Now).TotalDays / Math.Max(days, 1), 0, 1) : 0;
    public string DetailText { get; private set; } = "";
    public string DetailTime { get; private set; } = "";
    public IReadOnlyList<DisplayPart> DetailPictures { get; private set; } = [];

    public AssignmentRow? Selected
    {
        get => selected;
        set
        {
            if (ReferenceEquals(selected, value)) return;
            selected = value;
            Changed(nameof(Selected), nameof(DueDate), nameof(Remaining), nameof(DeadlineProgress), nameof(HasSelection), nameof(CanOpenPlatform));
            NotifyDailyActions();
            _ = LoadDetailAsync(value);
        }
    }
    public bool HasSelection => Selected is not null;
    public bool CanOpenPlatform => Selected?.PlatformLink is not null;

    public string Filter
    {
        get => filter;
        set
        {
            if (filter == value) return;
            filter = value;
            Changed(nameof(Filter));
            RefreshRows();
        }
    }
    public string DaysText { get; set; } = "7";
    public bool IncludeExpired
    {
        get => includeExpired;
        set
        {
            if (includeExpired == value) return;
            includeExpired = value;
            Changed(nameof(IncludeExpired));
            _ = ReloadAsync();
        }
    }

    public bool PreviewOpen
    {
        get => previewOpen;
        private set { previewOpen = value; Changed(); }
    }
    public string PreviewStatus { get; private set; } = "";
    public string? ClassMessage { get; private set; }
    public string? PersonalMessage { get; private set; }
    public bool CanCopy => ClassMessage is not null && PersonalMessage is not null;
    public IReadOnlyList<DisplayPart> ClassParts { get; private set; } = [];
    public IReadOnlyList<DisplayPart> PersonalParts { get; private set; } = [];

    private CancellationToken Replace(ref CancellationTokenSource? request)
    {
        request?.Cancel();
        request?.Dispose();
        request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        return request.Token;
    }

    private ListCollectionView CreateRows()
    {
        var now = DateTime.Now;
        var end = now.AddDays(days);
        var query = filter.Trim();
        IList items = assignments.Where(row =>
            (row.Due is DateTime due ? due <= end && (includeExpired || due >= now) : row.IsManual) &&
            (row.Course.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
             row.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase))).ToList();
        var result = new ListCollectionView(items);
        result.GroupDescriptions.Add(new PropertyGroupDescription(nameof(AssignmentRow.Group)));
        return result;
    }

    private void RefreshRows()
    {
        var previous = Selected;
        Rows = CreateRows();
        var next = Rows.OfType<AssignmentRow>().FirstOrDefault(row => previous is not null && row.ItemKey == previous.ItemKey)
                   ?? Rows.OfType<AssignmentRow>().FirstOrDefault();
        Changed(nameof(Rows), nameof(HasRows), nameof(Statistics));
        Selected = next;
    }

    public async Task ReloadAsync()
    {
        if (!int.TryParse(DaysText, out var requested) || requested is < 1 or > 30)
        {
            ReportStatus("请输入 1 到 30 之间的提醒天数。");
            return;
        }
        if (days != requested) ClosePreview();
        days = requested;
        var token = Replace(ref listRequest);
        ReportStatus(connected ? "正在读取本地作业…" : "正在连接项目后台…");
        try
        {
            await backend.ConnectAsync(token);
            var reply = await backend.ListAsync(days, includeExpired, token);
            token.ThrowIfCancellationRequested();
            connected = true;
            IsBackendStopped = false;
            assignments = reply.Rows ?? [];
            RefreshRows();
            CacheStatus = DateTime.TryParse(reply.Cache?.UpdatedAt, out var updated) ? $"缓存更新于 {updated:M/d HH:mm}" : "尚无扫描缓存";
            var reason = reply.Cache?.PublishBlockReasons?.FirstOrDefault();
            ReportStatus(!backend.SupportsDailyActions ? "已读取本地缓存。重启后台后可使用检索、编辑和发布。" :
                reason is null ? "已读取本地缓存" : $"本地缓存 · {reason}");
        }
        catch (Exception error) when (Expected(error))
        {
            if (token.IsCancellationRequested) return;
            connected = false;
            CacheStatus = "后台暂不可用";
            ReportStatus(error.Message);
        }
        Changed(nameof(CacheStatus), nameof(CanPreview), nameof(CanManage));
        NotifyDailyActions();
    }

    private async Task LoadDetailAsync(AssignmentRow? row)
    {
        var token = Replace(ref detailRequest);
        DetailText = row?.IsManual == true ? row.Note ?? "无备注" : "";
        DetailTime = "";
        DetailPictures = [];
        Changed(nameof(DetailText), nameof(DetailTime), nameof(DetailPictures));
        if (row?.IsManual != false || row.ItemKey is null) return;
        try
        {
            var result = await backend.ContentAsync(row.ItemKey, token);
            token.ThrowIfCancellationRequested();
            DetailText = !result.Ready || result.Stale ? result.Error ?? (result.Stale ? "本地正文已过期。" : "尚未缓存正文。")
                : string.IsNullOrWhiteSpace(result.Text) ? "作业原文见下方图片。" : result.Text;
            DetailTime = DateTime.TryParse(result.CheckedAt, out var checkedAt) ? $"抓取于 {checkedAt:M/d HH:mm} · 北化在线" : "";
            Changed(nameof(DetailText), nameof(DetailTime));
            var images = (result.AssetIds ?? []).Select(id => (Id: id, Caption: "作业原图"))
                .Concat((row.Supplement?.Images ?? []).Select(image => (image.Id, Caption: "作业补充截图"))).Distinct().ToArray();
            var pictures = await Task.WhenAll(images.Select(item => LoadImageAsync(item.Id, item.Caption, token)));
            token.ThrowIfCancellationRequested();
            DetailPictures = pictures;
            Changed(nameof(DetailPictures));
        }
        catch (Exception error) when (Expected(error))
        {
            if (token.IsCancellationRequested) return;
            DetailText = !row.ContentStale && !string.IsNullOrWhiteSpace(row.ContentText) ? row.ContentText : row.ContentError ?? error.Message;
            Changed(nameof(DetailText));
        }
    }

    public async Task OpenPreviewAsync()
    {
        if (!connected) return;
        var token = Replace(ref previewRequest);
        PreviewOpen = true;
        previewForPublish = null;
        PreviewStatus = "正在生成本地预览…";
        ClassMessage = PersonalMessage = null;
        ClassParts = PersonalParts = [];
        Changed(nameof(ClassParts), nameof(PersonalParts), nameof(PreviewStatus), nameof(CanCopy));
        NotifyDailyActions();
        try
        {
            var result = await backend.PreviewAsync(days, token);
            token.ThrowIfCancellationRequested();
            ClassMessage = result.Message;
            PersonalMessage = result.MessagePersonal;
            previewForPublish = result;
            PreviewStatus = result.CacheBlocked
                ? $"仅本地预览 · {result.Coverage?.PublishBlockReasons?.FirstOrDefault() ?? "缓存需要刷新"}"
                : "仅本地预览";
            ClassParts = [new DisplayPart(ClassMessage)];
            PersonalParts = [new DisplayPart(PersonalMessage)];
            Changed(nameof(ClassParts), nameof(PersonalParts), nameof(PreviewStatus), nameof(CanCopy));
            NotifyDailyActions();
            (ClassParts, PersonalParts) = await RenderPreviewPartsAsync(result, token);
            Changed(nameof(ClassParts), nameof(PersonalParts));
        }
        catch (Exception error) when (Expected(error))
        {
            if (token.IsCancellationRequested) return;
            PreviewStatus = error.Message;
            Changed(nameof(PreviewStatus));
        }
    }

    internal async Task<FirstUseReply?> ReadFirstUseAsync()
    {
        if (!backend.SupportsFirstUse) return null;
        try { return await backend.GetAsync<FirstUseReply>("api/first-use", lifetime.Token); }
        catch (Exception error) when (Expected(error))
        {
            if (!lifetime.IsCancellationRequested) ReportStatus(error.Message);
            return null;
        }
    }

    internal async Task<(DisplayPart[] Class, DisplayPart[] Personal)> RenderPreviewPartsAsync(PreviewReply result, CancellationToken token)
    {
        var classImages = result.Images ?? [];
        var personalImages = result.ImagesPersonal ?? [];
        var images = (await Task.WhenAll(classImages.Concat(personalImages).DistinctBy(image => image.Id)
            .Select(async image => (image.Id, Part: await LoadImageAsync(image.Id, image.Caption, token)))))
            .ToDictionary(image => image.Id, image => image.Part);
        token.ThrowIfCancellationRequested();
        DisplayPart[] Compose(string message, PreviewImage[] manifest) => PreviewLayout.Arrange(message, manifest)
            .Select(part => part.Image is null ? new DisplayPart(part.Text) : images[part.Image.Id]).ToArray();
        return (Compose(result.Message!, classImages), Compose(result.MessagePersonal!, personalImages));
    }

    private async Task<DisplayPart> LoadImageAsync(string id, string caption, CancellationToken token)
    {
        try
        {
            var bytes = await backend.ReadImageAsync(id, token);
            using var data = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 960;
            image.StreamSource = data;
            image.EndInit();
            image.Freeze();
            return new DisplayPart(null, image, caption);
        }
        catch (Exception error) when (Expected(error) || error is NotSupportedException or FormatException)
        {
            token.ThrowIfCancellationRequested();
            return new DisplayPart($"图片暂不可用 · {caption}");
        }
    }

    private static bool Expected(Exception error) => error is IOException or HttpRequestException or JsonException or
        OperationCanceledException or System.ComponentModel.Win32Exception;

    public void ClosePreview()
    {
        previewRequest?.Cancel();
        PreviewOpen = false;
        previewForPublish = null;
        NotifyDailyActions();
    }

    public void ReportStatus(string message)
    {
        Status = message;
        Changed(nameof(Status));
    }

    public void UpdateClock()
    {
        var now = DateTime.Now;
        if (lastTick.Date != now.Date || assignments.Any(row => row.Due is DateTime due && lastTick <= due && due < now))
            RefreshRows();
        lastTick = now;
        Changed(nameof(Today), nameof(DueDate), nameof(Remaining), nameof(DeadlineProgress));
    }

    public void Dispose()
    {
        lifetime.Cancel();
        foreach (var request in new[] { listRequest, detailRequest, previewRequest }) request?.Dispose();
        backend.Dispose();
        lifetime.Dispose();
    }
}
