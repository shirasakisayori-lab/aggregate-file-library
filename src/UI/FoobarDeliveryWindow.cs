using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using FileLibrary.Core;
using Microsoft.Win32;

namespace FileLibrary.UI;

internal sealed class FoobarDeliveryWindow : Window
{
    private readonly LibraryStore store;
    private readonly TextBlock connection = new() { Foreground = UiTheme.Muted, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock feedback = new() { Foreground = UiTheme.Muted, TextWrapping = TextWrapping.Wrap };
    private readonly ListView receipts = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool busy, closed;

    private readonly bool privacyMode;
    public FoobarDeliveryWindow(Window owner, LibraryStore store, bool privacyMode = false)
    {
        this.store = store;
        this.privacyMode = privacyMode;
        Owner = owner;
        ShowInTaskbar = false;
        Title = "foobar2000 投递";
        Width = 630;
        Height = 390;
        MinWidth = 480;
        MinHeight = 300;
        Background = UiTheme.Canvas;
        Foreground = UiTheme.Ink;
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        UiTheme.Install(this);

        var body = new DockPanel { Margin = new Thickness(16) };
        body.SetResourceReference(Panel.BackgroundProperty, UiTheme.CanvasTextureKey);
        Content = body;
        var setup = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(setup, Dock.Top);
        body.Children.Add(setup);
        var title = new TextBlock { Text = "发送到 foobar2000 的「待分类」", FontWeight = FontWeights.SemiBold };
        setup.Children.Add(title);
        connection.Margin = new Thickness(0, 5, 0, 6);
        setup.Children.Add(connection);
        var actions = new WrapPanel();
        setup.Children.Add(actions);
        var choose = new Button { Content = "选择连接文件…" };
        UiTheme.FormatControl(choose, inWrapRow: true);
        choose.Click += async (_, _) => await ChooseConnection();
        actions.Children.Add(choose);
        var refresh = new Button { Content = "检查回执" };
        UiTheme.FormatControl(refresh, inWrapRow: true);
        refresh.Click += async (_, _) => await Refresh();
        actions.Children.Add(refresh);
        feedback.Margin = new Thickness(0, 7, 0, 0);
        setup.Children.Add(feedback);

        var listTitle = new TextBlock { Text = "最近投递", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(listTitle, Dock.Top);
        body.Children.Add(listTitle);
        AutomationProperties.SetName(receipts, "最近投递记录");
        var view = new GridView();
        view.Columns.Add(new GridViewColumn { Header = "时间", DisplayMemberBinding = new Binding(nameof(ReceiptRow.When)), Width = 132 });
        view.Columns.Add(new GridViewColumn { Header = "数量", DisplayMemberBinding = new Binding(nameof(ReceiptRow.Count)), Width = 55 });
        var state = new FrameworkElementFactory(typeof(TextBlock));
        state.SetBinding(TextBlock.TextProperty, new Binding(nameof(ReceiptRow.Status)));
        state.SetBinding(ToolTipProperty, new Binding(nameof(ReceiptRow.BatchId)));
        state.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        view.Columns.Add(new GridViewColumn { Header = "结果", CellTemplate = new DataTemplate { VisualTree = state }, Width = 390 });
        receipts.View = view;
        body.Children.Add(receipts);

        Loaded += async (_, _) => { timer.Start(); await Refresh(); };
        timer.Tick += async (_, _) => await Refresh();
        Closed += (_, _) => { closed = true; timer.Stop(); };
    }

    private async Task ChooseConnection()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 foobar2000 建立的连接文件",
            Filter = "foobar2000 连接文件 (connect.afl)|connect.afl",
            FileName = LibraryStore.FoobarConnectionFileName,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        if (busy) return;
        busy = true;
        try
        {
            var selected = await Task.Run(() => store.SetFoobarConnection(dialog.FileName));
            if (closed) return;
            connection.Text = $"连接文件：{selected.FilePath}";
            feedback.Text = "已连接。发送时会重新检查目标绑定。";
        }
        catch (Exception ex) { if (!closed) feedback.Text = $"连接失败：{ex.Message}"; }
        finally { busy = false; }
    }

    private async Task Refresh()
    {
        if (busy || closed) return;
        busy = true;
        try
        {
            var result = await Task.Run(() => (store.GetFoobarConnection(), store.RefreshFoobarDeliveries(privacyMode)));
            if (closed) return;
            connection.Text = result.Item1 is { } linked ? $"连接文件：{linked.FilePath}" :
                "未连接。请在 foobar2000 中建立连接，再选择其配置目录里的 connect.afl。";
            var selected = (receipts.SelectedItem as ReceiptRow)?.BatchId;
            var rows = result.Item2.Select(item => new ReceiptRow(item)).ToArray();
            receipts.ItemsSource = rows;
            receipts.SelectedItem = rows.FirstOrDefault(row => row.BatchId == selected);
            feedback.Text = rows.Length == 0 ? "暂无投递记录。" : "等待中的投递会在此窗口打开期间自动检查回执。";
        }
        catch (Exception ex) { if (!closed) feedback.Text = $"检查回执失败：{ex.Message}"; }
        finally { busy = false; }
    }

    private sealed record ReceiptRow(FoobarDeliveryReceipt Receipt)
    {
        public string BatchId => Receipt.BatchId;
        public string When => Receipt.CreatedUtc.ToLocalTime().ToString("MM-dd HH:mm:ss");
        public int Count => Receipt.Count;
        public string Status => Receipt.State switch
        {
            FoobarDeliveryState.Pending => "等待回执",
            FoobarDeliveryState.Confirmed => $"已确认（新增 {Receipt.Appended:N0}、已在列表 {Receipt.AlreadyPresent:N0}）",
            FoobarDeliveryState.Rejected => $"未追加（{Receipt.Detail}）",
            _ => $"待核对（{Receipt.Detail}）"
        };
    }
}
