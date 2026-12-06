using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FileLibrary.Core;
using FileLibrary.UI;
using Forms = System.Windows.Forms;

namespace FileLibrary;

internal static class AudioInboxSmoke
{
    public static async Task Run(MainWindow owner, string output, Action<bool,string> check)
    {
        var root = Path.Combine(output,"audio-inbox-fixture");
        var sourcePath = Path.Combine(root,"landing");
        Directory.CreateDirectory(sourcePath);
        WriteWave(Path.Combine(sourcePath,"baseline.wav"));
        var clock = new TestClock();
        using var store = new LibraryStore(Path.Combine(root,"data"),clock:clock);
        var node = store.AddNode("合成音频");
        var source = store.AddSource(node.Id,sourcePath,"FolderSync 验收");
        var requests = new List<string>();
        var queue = new AudioInboxWindow(owner,store,requests.Add,() => {});
        using var owned = new WindowScope(queue);
        queue.Show();
        await Layout(queue);
        var artwork = Descendants<Image>(queue).Single(image => ReferenceEquals(image.Source, UiIcons.Source("audio-empty", UiTheme.AccentText)));
        check(artwork.IsVisible, "empty audio inbox displays its generated illustration");
        Render(queue, Path.Combine(output, "ui-audio-empty.png"));
        var sourceList = Descendants<ComboBox>(queue).Single(item => AutomationProperties.GetName(item) == "检测来源");
        var list = Descendants<ListView>(queue).Single(item => AutomationProperties.GetName(item) == "音频队列");
        sourceList.SelectedIndex = 0;
        var sync = Descendants<CheckBox>(queue).Single(item => item.Content?.ToString()?.Contains("FolderSync",StringComparison.Ordinal) == true);
        sync.IsChecked = true;
        Click(Button(queue,"启用"));
        check(requests.SequenceEqual([source.Id]) && store.GetAudioInboxSources().Single().IsFolderSync,
            "queue window enrolls only the selected source in FolderSync mode and requests baseline scan");
        await store.ScanSourceAsync(source.Id);
        queue.Refresh();
        check(list.Items.Count == 0 && store.GetAudioInboxSources().Single().HasBaseline,
            "queue window keeps the first baseline out of pending items");
        var newFile = Path.Combine(sourcePath,"合成新到.wav");
        WriteWave(newFile);
        await store.ScanSourceAsync(source.Id);
        for (int step = 0; step < 3; step++)
        {
            clock.Advance();
            await store.CheckPendingAudioAsync();
        }
        queue.Refresh();
        check(list.Items.Count == 1 && store.GetAudioInboxEntries().Single().State == AudioInboxState.NeedsReview,
            "stable FolderSync audio appears for confirmation in the queue");
        check(!artwork.IsVisible, "audio inbox hides its illustration when the queue contains items");
        list.SelectedIndex = 0;
        check(Button(queue,"确认可用").IsEnabled && !Button(queue,"整理播放列表…").IsEnabled,
            "queue keeps manual export disabled until sync completeness is confirmed");
        Click(Button(queue,"确认可用"));
        check(store.GetAudioInboxEntries().Single().State == AudioInboxState.Ready && Button(queue,"整理播放列表…").IsEnabled,
            "confirm action enables manual playlist for the selected ready item");
        await Layout(queue);
        Render(queue,Path.Combine(output,"audio-inbox-ready.png"));
        Click(Button(queue, "foobar2000 投递…"));
        var deliveryWindow = queue.OwnedWindows.OfType<FoobarDeliveryWindow>().Single();
        await Layout(deliveryWindow);
        check(Button(deliveryWindow, "选择连接文件…").IsEnabled && Button(deliveryWindow, "检查回执").IsEnabled,
            "delivery connection and receipt history are available before pairing");
        deliveryWindow.Close();
        Click(Button(queue, "整理播放列表…"));
        var sendWindow = queue.OwnedWindows.OfType<PlaylistWindow>().Single();
        using (var manualWindow = new WindowScope(new PlaylistWindow(queue, store, [], "手工导出", _ => { })))
        {
            manualWindow.Window.Show();
            await Layout(manualWindow.Window);
            check(!Descendants<Button>(manualWindow.Window).Any(button => Equals(button.Content, "发送到「待分类」")),
                "delivery remains scoped to the audio inbox playlist");
        }
        await Layout(sendWindow);
        check(Button(sendWindow, "保存 M3U8…").Visibility == Visibility.Visible &&
            Button(sendWindow, "发送到「待分类」").Visibility == Visibility.Visible,
            "inbox playlist exposes manual export and explicit foobar delivery");
        sendWindow.Close();
        Click(Button(queue,"标记已处理"));
        check(list.Items.Count == 0 && store.GetAudioInboxEntries(includeHistory:true).Single().State == AudioInboxState.Processed,
            "processed audio leaves the pending view and persists in history");
        Click(Button(queue,"暂停收取"));
        check(store.AudioInboxPaused,"queue pause action persists");
        Click(Button(queue,"继续收取"));
        check(!store.AudioInboxPaused && requests.Count == 2,"resume schedules an enabled-source scan");

        using var trayWindow = new WindowScope(new Window
        {
            Owner = owner, ShowActivated = false, ShowInTaskbar = false, Width = 280, Height = 140,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = owner.Left + 35, Top = owner.Top + 35
        });
        var target = trayWindow.Window;
        target.Show();
        bool exited = false;
        int closes = 0, pauseClicks = 0;
        using var tray = new TrayLifetime(target,Path.Combine(AppContext.BaseDirectory,"assets","app-icon.ico"),
            () => { closes++; return false; },() => {},() => pauseClicks++,() => { exited = true; target.Close(); });
        var trayMenu = (Forms.ContextMenuStrip)typeof(TrayLifetime).GetField("menu",BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tray)!;
        Forms.ToolStripMenuItem TrayItem(string label) => trayMenu.Items.OfType<Forms.ToolStripMenuItem>().Single(item => item.Text == label);
        target.Close();
        await Layout(owner);
        check(!target.IsVisible && closes == 1 && !exited,"closing the main window hides it without requesting exit");
        TrayItem("打开主窗口").PerformClick();
        await Layout(owner);
        check(target.IsVisible,"the tray command reopens the same WPF window");
        tray.Refresh(paused:true,count:1);
        TrayItem("继续收取").PerformClick();
        await Layout(owner);
        check(pauseClicks == 1,"the tray pause command dispatches through the WPF UI thread");
        TrayItem("退出程序").PerformClick();
        await Layout(owner);
        check(exited && !target.IsVisible,"explicit tray exit closes the window");

        var instanceName = @"Local\AggregateFileLibrary-Smoke-" + Guid.NewGuid().ToString("N");
        using var instance = LibraryInstance.TryOpen(instanceName) ?? throw new InvalidOperationException("fixture instance ownership");
        var activation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        instance.Listen(() => activation.TrySetResult());
        bool forwarded = await Task.Run(() =>
        {
            using var second = LibraryInstance.TryOpen(instanceName);
            return second is null;
        });
        await activation.Task.WaitAsync(TimeSpan.FromSeconds(2));
        check(forwarded,"a second launch for the same Windows user signals the resident instance");
    }

    private static Task Layout(Window window) => window.Dispatcher.InvokeAsync(window.UpdateLayout,DispatcherPriority.ApplicationIdle).Task;
    private static Button Button(Window window,string label) =>
        Descendants<Button>(window).Single(button => button.Content?.ToString() == label);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T item) yield return item;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root,i))) yield return child;
    }

    private static void Render(Window window,string path)
    {
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)content.ActualWidth,(int)content.ActualHeight,96,96,PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        encoder.Save(output);
    }

    private static void WriteWave(string path)
    {
        using var file = File.Create(path);
        using var writer = new BinaryWriter(file,Encoding.ASCII);
        writer.Write("RIFF"u8); writer.Write(1636); writer.Write("WAVE"u8);
        writer.Write("fmt "u8); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(8000); writer.Write(16000); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(1600); writer.Write(new byte[1600]);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026,1,1,0,0,0,TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance() => now = now.AddSeconds(4);
    }

    private sealed class WindowScope(Window window) : IDisposable
    {
        public Window Window { get; } = window;
        public void Dispose()
        {
            if (Window.IsVisible) Window.Close();
        }
    }
}
