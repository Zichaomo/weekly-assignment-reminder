using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HomeworkReminder.Desktop;

internal abstract class ToolWindow : Window
{
    protected static readonly Brush Olive = new SolidColorBrush(Color.FromRgb(59, 74, 45));
    protected static readonly Brush Paper = new SolidColorBrush(Color.FromRgb(251, 249, 243));
    protected readonly TabControl Tabs = new() { Background = Paper };
    protected readonly TextBlock StatusText;
    protected readonly DockPanel Header = new() { Margin = new Thickness(0, 0, 0, 10) };
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<Button> headerButtons = [];
    protected CancellationToken Token => lifetime.Token;
    protected bool Working { get; private set; }
    public bool Saved { get; protected set; }

    protected ToolWindow(Window owner, string heading, string id, string closeId, string statusId)
    {
        Owner = owner;
        Title = heading;
        Width = Math.Min(875, SystemParameters.WorkArea.Width);
        Height = Math.Min(700, SystemParameters.WorkArea.Height);
        MinWidth = 430;
        MinHeight = 350;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Paper;
        Foreground = Olive;
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        UseLayoutRounding = true;
        Resources.MergedDictionaries.Add(owner.Resources);
        AutomationProperties.SetAutomationId(this, id);
        var root = new DockPanel { Margin = new Thickness(15) };
        var close = Button("关闭", closeId, () => Close());
        headerButtons.Add(close);
        DockPanel.SetDock(close, Dock.Right);
        Header.Children.Add(close);
        Header.Children.Add(new TextBlock
        {
            Text = heading, FontSize = 21, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
        });
        DockPanel.SetDock(Header, Dock.Top);
        root.Children.Add(Header);
        StatusText = Text("正在读取本地数据…", statusId);
        StatusText.Margin = new Thickness(2, 9, 2, 0);
        AutomationProperties.SetLiveSetting(StatusText, AutomationLiveSetting.Polite);
        DockPanel.SetDock(StatusText, Dock.Bottom);
        root.Children.Add(StatusText);
        root.Children.Add(Tabs);
        Content = root;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Close(); e.Handled = true; } };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = Working;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        lifetime.Cancel();
        lifetime.Dispose();
        base.OnClosed(e);
    }

    protected async Task WorkAsync(Func<Task> action, string? pending = null, string? conflict = null)
    {
        if (Working) return;
        Working = true;
        SetPagesEnabled(false);
        if (pending is not null) Report(pending);
        try { await action(); }
        catch (BackendReplyException error) when (error.StatusCode == 409)
        {
            Report("未保存 · " + error.Message + (conflict is null ? "" : " " + conflict));
        }
        catch (OperationCanceledException) { Report("本机后台响应超时，请刷新状态后再试。"); }
        catch (Exception error) when (error is IOException or HttpRequestException or JsonException or
                                      FormatException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
        {
            Report(error.Message);
        }
        finally
        {
            SetPagesEnabled(true);
            Working = false;
            OnWorkFinished();
        }
    }

    protected virtual void OnWorkFinished() { }

    private void SetPagesEnabled(bool enabled)
    {
        foreach (var tab in Tabs.Items.OfType<TabItem>())
            if (tab.Content is UIElement panel) panel.IsEnabled = enabled;
        foreach (var button in headerButtons) button.IsEnabled = enabled;
    }

    protected void Report(string text) => StatusText.Text = text;

    protected void HeaderAction(Button button)
    {
        headerButtons.Add(button);
        DockPanel.SetDock(button, Dock.Right);
        Header.Children.Insert(1, button);
    }

    protected bool Confirm(string action, string text)
    {
        var prompt = Named(new Window
        {
            Owner = this, Title = action, Width = 410, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Paper, Foreground = Olive, FontFamily = FontFamily, FontSize = FontSize,
            ShowInTaskbar = false,
        }, "ToolConfirmation");
        prompt.Resources.MergedDictionaries.Add(Owner.Resources);
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(Text(text));
        var cancel = Button("取消", "CancelToolAction", () => prompt.DialogResult = false);
        cancel.IsCancel = true;
        var confirm = Button("确认", "ConfirmToolAction", () => prompt.DialogResult = true);
        confirm.SetResourceReference(StyleProperty, "PrimaryButton");
        Actions(panel, cancel, confirm);
        prompt.Content = panel;
        prompt.Loaded += (_, _) => cancel.Focus();
        return prompt.ShowDialog() == true;
    }

    protected StackPanel Page(string header, string id)
    {
        var content = new StackPanel { Margin = new Thickness(12) };
        var tab = new TabItem
        {
            Header = header,
            Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            Padding = new Thickness(10, 7, 10, 7),
        };
        AutomationProperties.SetAutomationId(tab, id);
        Tabs.Items.Add(tab);
        return content;
    }

    protected static TextBlock Text(string value, string? id = null)
    {
        var label = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 5) };
        if (id is not null) AutomationProperties.SetAutomationId(label, id);
        return label;
    }

    protected static TextBox Input(string id, int maxLength = 0, int rows = 1) => Named(new TextBox
    {
        MaxLength = maxLength, MinLines = rows, MaxLines = rows == 1 ? 1 : rows + 7, AcceptsReturn = rows > 1,
        TextWrapping = rows > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap,
        VerticalScrollBarVisibility = rows > 1 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden,
        Padding = new Thickness(7, 4, 7, 4), Margin = new Thickness(0, 0, 0, 6),
    }, id);

    protected static T Named<T>(T element, string id) where T : UIElement
    {
        AutomationProperties.SetAutomationId(element, id);
        return element;
    }

    protected static void Field(Panel page, string name, Control control)
    {
        page.Children.Add(new Label { Content = name, Target = control, Padding = new Thickness(0, 3, 0, 2) });
        page.Children.Add(control);
    }

    protected static Button Button(string label, string id, Action action)
    {
        var button = Named(new Button
        {
            Content = label, Padding = new Thickness(11, 5, 11, 5), Margin = new Thickness(0, 0, 6, 5),
            MinHeight = 30, Foreground = Olive, Background = Paper,
        }, id);
        button.Click += (_, _) => action();
        return button;
    }

    protected static Button AsyncButton(string label, string id, Func<Task> action) => Button(label, id, async () => await action());

    protected static WrapPanel Actions(Panel page, params UIElement[] controls)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 5, 0, 2) };
        foreach (var control in controls) row.Children.Add(control);
        page.Children.Add(row);
        return row;
    }
}
