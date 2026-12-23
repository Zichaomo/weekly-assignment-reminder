using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace HomeworkReminder.Desktop;

internal sealed class AssignmentEditor : ToolWindow
{
    private const int ImageLimit = 2 * 1024 * 1024;
    private const string Preserve = "当前草稿保留。请读取最新版本并核对后再保存。";
    private readonly BackendClient backend;
    private readonly string route;
    private readonly TextBox review = Input("ReviewDraft", 1200, 7);
    private readonly TextBox supplement = Input("SupplementDraft", 4000, 5);
    private readonly ListBox imageList = Named(new ListBox { Height = 108, DisplayMemberPath = "Label" }, "SupplementImages");
    private readonly Image supplementPreview = new() { Height = 95, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ComboBox originals = Named(new ComboBox { DisplayMemberPath = "Label" }, "CropImage");
    private readonly ComboBox regionPicker = Named(new ComboBox(), "CropRegion");
    private readonly TextBox[] coordinates = new[] { "CropLeft", "CropTop", "CropRight", "CropBottom" }.Select(id => Input(id, 16)).ToArray();
    private readonly CropSurface surface = new() { Height = 240, Cursor = Cursors.Cross };
    private readonly List<DraftImage> images = [];
    private readonly List<CropRegion> regions = [];
    private readonly HashSet<string> dirtyCrops = [];
    private readonly Dictionary<string, BitmapSource> originalImages = new();
    private ContentReply? content;
    private SupplementState? snapshot;
    private string originalReview = "";
    private bool imagesDirty, updating;
    private int selectedRegion = -1;
    private string? selectedAsset;

    private sealed record DraftImage(string Label, string? AssetId, byte[]? Bytes);
    private sealed record Original(string Id, string Label);

    public AssignmentEditor(Window owner, BackendClient backend, AssignmentRow item)
        : base(owner, item.Title, "AssignmentEditorWindow", "CloseEditor", "EditorStatus")
    {
        this.backend = backend;
        route = $"api/assignments/{Uri.EscapeDataString(item.ItemKey!)}";
        HeaderAction(AsyncButton("读取最新版本", "ReloadEditor", () => LoadAsync(true)));

        var reviewPage = Page("正文复核", "ReviewTab");
        reviewPage.Children.Add(Text("修改适用于当前原文。保存后会更新下一次提醒预览。"));
        Field(reviewPage, "最终推送正文", review);
        Actions(reviewPage, AsyncButton("保存正文", "SaveReview", () => SaveReviewAsync("include")),
            AsyncButton("不推正文", "OmitReview", () => SaveReviewAsync("omit")),
            AsyncButton("恢复自动", "RestoreReview", () => SaveReviewAsync("auto")));

        var supplementPage = Page("补充要求", "SupplementTab");
        supplementPage.Children.Add(Text("可补充 4000 字和 6 张图片。每张 PNG 或 JPG 最大 2 MB。"));
        Field(supplementPage, "补充文字", supplement);
        Field(supplementPage, "补充图片", imageList);
        supplementPage.Children.Add(supplementPreview);
        Actions(supplementPage, AsyncButton("选择文件", "ChooseSupplement", ChooseImagesAsync),
            AsyncButton("粘贴截图", "PasteSupplement", PasteImageAsync),
            Button("移除选中图片", "RemoveSupplement", RemoveImage),
            Button("上移", "MoveSupplementUp", () => MoveImage(-1)), Button("下移", "MoveSupplementDown", () => MoveImage(1)),
            AsyncButton("保存补充", "SaveSupplement", SaveSupplementAsync));
        imageList.SelectionChanged += async (_, _) => await ShowSupplementPreviewAsync();
        supplementPage.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.V || Keyboard.Modifiers != ModifierKeys.Control) return;
            try { if (!Clipboard.ContainsImage()) return; }
            catch (System.Runtime.InteropServices.ExternalException) { Report("剪贴板暂时不可用，请重试。"); return; }
            e.Handled = true;
            await PasteImageAsync();
        };

        var cropPage = Page("图片裁剪", "CropTab");
        cropPage.Children.Add(Text("在原图上拖动框选。也可输入 0–1 的左、上、右、下坐标。每份作业最多 20 个区域。"));
        Field(cropPage, "选择原图", originals);
        cropPage.Children.Add(surface);
        Field(cropPage, "选择区域", regionPicker);
        var coordinateRow = new UniformGrid { Columns = 4 };
        string[] labels = ["左", "上", "右", "下"];
        for (var i = 0; i < coordinates.Length; i++)
        {
            var column = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
            Field(column, labels[i], coordinates[i]);
            coordinateRow.Children.Add(column);
        }
        cropPage.Children.Add(coordinateRow);
        Actions(cropPage, Button("添加区域", "AddRegion", AddRegion), Button("移除选中区域", "RemoveRegion", RemoveRegion),
            Button("本图恢复原图", "ResetCrop", ResetCrop), AsyncButton("保存裁剪", "SaveCrop", SaveCropAsync),
            AsyncButton("导出裁剪 JSON", "ExportCrops", ExportAsync));
        originals.SelectionChanged += async (_, _) => await SelectOriginalAsync();
        regionPicker.SelectionChanged += (_, _) => SelectRegion();
        surface.RegionDrawn += SetDrawnRegion;
        Loaded += async (_, _) => await LoadAsync(false);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || snapshot is null) return;
        var coordinatesModified = !CommitCoordinates();
        if (coordinatesModified || review.Text != originalReview || supplement.Text != snapshot.Text ||
            imagesDirty || dirtyCrops.Count > 0)
            e.Cancel = !Confirm("有未保存的作业编辑", "关闭此窗口并放弃未保存的编辑？");
    }

    private Task LoadAsync(bool keepDraft) => WorkAsync(async () =>
    {
        if (!CommitCoordinates()) return;
        var currentContent = backend.GetAsync<ContentReply>(route + "/content", Token);
        var currentSupplement = backend.GetAsync<SupplementReply>(route + "/supplement", Token);
        await Task.WhenAll(currentContent, currentSupplement);
        var body = await currentContent;
        var extra = (await currentSupplement).Supplement;
        if (keepDraft && snapshot is not null && snapshot.IdentityGeneration != extra.IdentityGeneration)
        {
            Report("学校账号已变化，旧草稿仍保留，请退出编辑并核对当前账号。");
            return;
        }

        var sameBody = content?.SourceVersion == body.SourceVersion;
        var bodyDraft = !string.Equals(review.Text, originalReview, StringComparison.Ordinal);
        if (keepDraft && !sameBody && dirtyCrops.Count > 0)
        {
            if (!Confirm("原图版本已变化", "放弃旧原图的选区，重新载入并在当前原图上框选？"))
            {
                Report("原图已变化，旧选区草稿仍保留。");
                return;
            }
            dirtyCrops.Clear();
        }

        if (keepDraft && imagesDirty)
        {
            var available = extra.Images.Select(image => image.AssetId).ToHashSet();
            for (var i = 0; i < images.Count; i++)
            {
                var image = images[i];
                if (image.AssetId is { } id && !available.Contains(id))
                    images[i] = new DraftImage(image.Label, null, await backend.ReadImageAsync(id, Token));
            }
        }
        else LoadSupplementImages(extra);

        if (!keepDraft || snapshot is null || supplement.Text == snapshot.Text) supplement.Text = extra.Text;
        snapshot = extra;
        originalReview = body.Summary?.Text ?? body.Text ?? "";
        if (!keepDraft || !bodyDraft) review.Text = originalReview;

        var fresh = body.View?.Regions ?? [];
        selectedRegion = -1;
        regions.RemoveAll(region => !keepDraft || !dirtyCrops.Contains(region.AssetId));
        regions.AddRange(fresh.Where(region => !keepDraft || !dirtyCrops.Contains(region.AssetId)));
        content = body;
        updating = true;
        try
        {
            originals.ItemsSource = (body.AssetIds ?? []).Select((id, index) => new Original(id, $"原图 {index + 1}")).ToArray();
            originals.SelectedIndex = IndexOfOriginal(selectedAsset);
        }
        finally { updating = false; }
        await SelectOriginalAsync(false);
        Report(keepDraft ? "已读取最新版本。请核对保留的草稿后保存。" : "已读取本地作业。");
    }, conflict: Preserve);

    private int IndexOfOriginal(string? id)
    {
        for (var i = 0; i < originals.Items.Count; i++)
            if (((Original)originals.Items[i]).Id == id) return i;
        return originals.Items.IsEmpty ? -1 : 0;
    }

    private Task SaveReviewAsync(string mode) => WorkAsync(async () =>
    {
        if (content?.SourceVersion is not { Length: > 0 } version) throw new IOException("原文尚未就绪，请先刷新正文。");
        if (mode == "include" && string.IsNullOrWhiteSpace(review.Text)) throw new IOException("请填写推送正文。");
        await backend.PostAsync<ApiReply>(route + "/review", new { expected_version = version, mode, text = review.Text }, Token);
        Saved = true;
        if (mode != "include")
        {
            var updated = await backend.GetAsync<ContentReply>(route + "/content", Token);
            review.Text = updated.Summary?.Text ?? updated.Text ?? "";
        }
        originalReview = review.Text;
        Report(mode == "auto" ? "已恢复自动正文。" : mode == "omit" ? "已保存不推正文。" : "正文已保存。");
    }, conflict: Preserve);

    private Task SaveSupplementAsync() => WorkAsync(async () =>
    {
        if (snapshot is null) throw new IOException("请先读取补充内容。");
        var reply = await backend.PostAsync<SupplementReply>(route + "/supplement", new
        {
            expected_revision = snapshot.Revision,
            expected_identity_generation = snapshot.IdentityGeneration,
            text = supplement.Text,
            images = images.Select(image => image.Bytes is { } bytes
                ? (object)new { data = Convert.ToBase64String(bytes) } : new { asset_id = image.AssetId }).ToArray(),
        }, Token, 45);
        Saved = true;
        snapshot = reply.Supplement;
        supplement.Text = snapshot.Text;
        LoadSupplementImages(snapshot);
        Report("补充已保存。");
    }, conflict: Preserve);

    private void LoadSupplementImages(SupplementState source)
    {
        images.Clear();
        images.AddRange(source.Images.Select((image, index) => new DraftImage($"已保存的图片 {index + 1}", image.AssetId, null)));
        imagesDirty = false;
        RefreshImageList();
    }

    private void RefreshImageList(int index = -1)
    {
        imageList.ItemsSource = images.ToArray();
        imageList.SelectedIndex = index;
    }

    private Task ChooseImagesAsync() => WorkAsync(async () =>
    {
        var dialog = new OpenFileDialog { Filter = "图片 (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg", Multiselect = true };
        if (dialog.ShowDialog(this) != true) return;
        if (images.Count + dialog.FileNames.Length > 6) throw new IOException("最多添加 6 张补充图片。");
        var selected = new List<DraftImage>();
        foreach (var path in dialog.FileNames)
        {
            await using var file = File.OpenRead(path);
            if (file.Length is <= 0 or > ImageLimit) throw new IOException("每张补充图片最大 2 MB。");
            var bytes = new byte[(int)file.Length];
            await file.ReadExactlyAsync(bytes, Token);
            AddImage(selected, Path.GetFileName(path), bytes);
        }
        images.AddRange(selected);
        imagesDirty = true;
        RefreshImageList(images.Count - 1);
    });

    private Task PasteImageAsync() => WorkAsync(() =>
    {
        if (images.Count >= 6) throw new IOException("最多添加 6 张补充图片。");
        var bitmap = Clipboard.GetImage() ?? throw new IOException("剪贴板中没有截图。");
        using var output = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(output);
        AddImage(images, "剪贴板截图", output.ToArray());
        imagesDirty = true;
        RefreshImageList(images.Count - 1);
        return Task.CompletedTask;
    });

    private static void AddImage(List<DraftImage> target, string filename, byte[] bytes)
    {
        if (bytes.Length > ImageLimit) throw new IOException("每张补充图片最大 2 MB。");
        ReadOnlySpan<byte> data = bytes;
        if (!data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
            !data.StartsWith(new byte[] { 255, 216, 255 })) throw new IOException("请选择 PNG 或 JPG 图片。");
        target.Add(new DraftImage(filename, null, bytes));
    }

    private void RemoveImage()
    {
        var index = imageList.SelectedIndex;
        if (index < 0) return;
        images.RemoveAt(index);
        imagesDirty = true;
        RefreshImageList(Math.Min(index, images.Count - 1));
    }

    private void MoveImage(int step)
    {
        var index = imageList.SelectedIndex;
        var target = index + step;
        if (index < 0 || target < 0 || target >= images.Count) return;
        (images[index], images[target]) = (images[target], images[index]);
        imagesDirty = true;
        RefreshImageList(target);
    }

    private async Task ShowSupplementPreviewAsync()
    {
        supplementPreview.Source = null;
        if (imageList.SelectedItem is not DraftImage image) return;
        try
        {
            var bytes = image.Bytes ?? await backend.ReadImageAsync(image.AssetId!, Token);
            if (ReferenceEquals(image, imageList.SelectedItem)) supplementPreview.Source = Decode(bytes, 450);
        }
        catch (Exception error) when (error is IOException or FormatException or NotSupportedException or
                                      System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            if (ReferenceEquals(image, imageList.SelectedItem)) Report("暂时无法预览这张补充图片。");
        }
    }

    private async Task SelectOriginalAsync(bool useWork = true)
    {
        if (updating) return;
        var asset = (originals.SelectedItem as Original)?.Id;
        if (!CommitCoordinates())
        {
            updating = true;
            originals.SelectedIndex = IndexOfOriginal(selectedAsset);
            updating = false;
            return;
        }
        selectedAsset = asset;
        SetRegions(0);
        surface.Show(null, null);
        if (asset is null) return;
        async Task Load()
        {
            if (!originalImages.TryGetValue(asset, out var bitmap))
            {
                bitmap = Decode(await backend.ReadImageAsync(asset, Token), 1200);
                originalImages[asset] = bitmap;
            }
            if (asset == selectedAsset) surface.Show(bitmap, CurrentBox());
        }
        if (useWork) await WorkAsync(Load);
        else await Load();
    }

    private static BitmapSource Decode(byte[] bytes, int decodeWidth)
    {
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = decodeWidth;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private int[] CurrentRegions() => regions.Select((region, index) => (region, index))
        .Where(entry => entry.region.AssetId == selectedAsset).Select(entry => entry.index).ToArray();

    private double[]? CurrentBox() => selectedRegion >= 0 && selectedRegion < regions.Count ? regions[selectedRegion].Box : null;

    private void SetRegions(int index)
    {
        updating = true;
        try
        {
            regionPicker.ItemsSource = CurrentRegions().Select((_, i) => $"区域 {i + 1}").ToArray();
            regionPicker.SelectedIndex = regionPicker.Items.IsEmpty ? -1 : Math.Clamp(index, 0, regionPicker.Items.Count - 1);
            ShowRegion();
        }
        finally { updating = false; }
    }

    private void SelectRegion()
    {
        if (updating) return;
        if (!CommitCoordinates())
        {
            var current = Array.IndexOf(CurrentRegions(), selectedRegion);
            updating = true;
            regionPicker.SelectedIndex = current;
            updating = false;
            return;
        }
        ShowRegion();
    }

    private void ShowRegion()
    {
        var index = regionPicker.SelectedIndex;
        selectedRegion = index >= 0 ? CurrentRegions()[index] : -1;
        var box = CurrentBox();
        for (var i = 0; i < coordinates.Length; i++)
        {
            coordinates[i].IsEnabled = box is not null;
            coordinates[i].Text = box is null ? "" : FormatCoordinate(box[i]);
        }
        if (selectedAsset is { } asset && originalImages.TryGetValue(asset, out var bitmap)) surface.Show(bitmap, box);
    }

    private bool CommitCoordinates()
    {
        if (CurrentBox() is not { } existing) return true;
        if (coordinates.Select(input => input.Text).SequenceEqual(existing.Select(FormatCoordinate))) return true;
        var box = new double[4];
        for (var i = 0; i < box.Length; i++)
        {
            if (double.TryParse(coordinates[i].Text, NumberStyles.Float, CultureInfo.InvariantCulture, out box[i]) &&
                double.IsFinite(box[i]) && box[i] is >= 0 and <= 1) continue;
            Report("坐标必须介于 0 和 1。");
            return false;
        }
        if (box[0] >= box[2] || box[1] >= box[3]) { Report("请使左坐标小于右坐标，上坐标小于下坐标。"); return false; }
        if (!box.SequenceEqual(existing)) UpdateRegion(box);
        return true;
    }

    private static string FormatCoordinate(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);

    private void AddRegion()
    {
        if (!CommitCoordinates() || selectedAsset is not { } id) return;
        if (regions.Count >= 20) { Report("最多保存 20 个区域。"); return; }
        regions.Add(new CropRegion(id, [0, 0, 1, 1]));
        dirtyCrops.Add(id);
        SetRegions(CurrentRegions().Length - 1);
    }

    private void SetDrawnRegion(double[] box)
    {
        if (selectedRegion < 0) AddRegion();
        if (selectedRegion < 0) return;
        UpdateRegion(box);
        ShowRegion();
    }

    private void UpdateRegion(double[] box)
    {
        var region = regions[selectedRegion];
        regions[selectedRegion] = region with { Box = box };
        dirtyCrops.Add(region.AssetId);
        if (originalImages.TryGetValue(region.AssetId, out var bitmap)) surface.Show(bitmap, box);
    }

    private void RemoveRegion()
    {
        if (CurrentBox() is null || selectedAsset is not { } id) return;
        regions.RemoveAt(selectedRegion);
        dirtyCrops.Add(id);
        SetRegions(regionPicker.SelectedIndex);
    }

    private void ResetCrop()
    {
        if (selectedAsset is not { } id) return;
        regions.RemoveAll(region => region.AssetId == id);
        dirtyCrops.Add(id);
        SetRegions(0);
    }

    private Task SaveCropAsync() => WorkAsync(async () =>
    {
        if (content?.SourceVersion is not { Length: > 0 } version) throw new IOException("原文尚未就绪，请先刷新正文。");
        if (!CommitCoordinates()) return;
        await backend.PostAsync<ApiReply>(route + "/view", new
        {
            expected_version = version,
            expected_view_revision = content.View?.Revision ?? "none",
            regions,
            folded_block_ids = content.View?.FoldedBlockIds ?? [],
            summary = content.View?.Summary ?? "",
        }, Token, 45);
        Saved = true;
        content = await backend.GetAsync<ContentReply>(route + "/content", Token);
        dirtyCrops.Clear();
        Report("裁剪已保存。");
    }, conflict: Preserve);

    private Task ExportAsync() => WorkAsync(async () =>
    {
        var dialog = new SaveFileDialog { Filter = "JSON 文件 (*.json)|*.json", FileName = "homework-views.json" };
        if (dialog.ShowDialog(this) != true) return;
        var result = await backend.GetAsync<ViewExport>("api/views/export", Token);
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true });
        await File.WriteAllTextAsync(dialog.FileName, json, Token);
        Report("裁剪记录已导出。");
    });
}
