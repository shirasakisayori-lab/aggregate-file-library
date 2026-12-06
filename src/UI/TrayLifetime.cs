using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace FileLibrary.UI;

internal sealed class TrayLifetime : IDisposable
{
    private const int HotKeyId = 1, HotKeyMessage = 0x0312;
    private const uint WakeModifiers = 0x4007, WakeKey = 0x4C; // No repeat, Alt+Ctrl+Shift+L
    private readonly Window window;
    private readonly Icon icon;
    private readonly Forms.NotifyIcon notification;
    private readonly Forms.ContextMenuStrip menu;
    private readonly Forms.ToolStripMenuItem open;
    private readonly Forms.ToolStripMenuItem pause;
    private readonly Func<bool> markHintShown;
    private readonly Action exit;
    private bool exiting;
    private bool disposed;
    private HwndSource? hotKeySource;

    public TrayLifetime(Window window, string iconPath, Func<bool> markHintShown,
        Action showQueue, Action togglePause, Action exit)
    {
        this.window = window;
        this.markHintShown = markHintShown;
        this.exit = exit;
        icon = File.Exists(iconPath) ? new Icon(iconPath) : (Icon)SystemIcons.Application.Clone();
        menu = new Forms.ContextMenuStrip();
        open = Add("打开主窗口", ShowWindow);
        Add("音频待整理", () => { ShowWindow(); showQueue(); });
        pause = Add("暂停收取", togglePause);
        menu.Items.Add(new Forms.ToolStripSeparator());
        Add("退出程序", RequestExit);
        notification = new Forms.NotifyIcon { Text = "聚合文件库", Icon = icon, ContextMenuStrip = menu, Visible = true };
        notification.DoubleClick += (_, _) => RunOnUi(ShowWindow);
        window.Closing += OnWindowClosing;
        window.SourceInitialized += RegisterWakeHotKey;
        window.Closed += ReleaseWakeHotKey;
    }

    private void RegisterWakeHotKey(object? sender, EventArgs e)
    {
        if (PresentationSource.FromVisual(window) is not HwndSource source) return;
        if (!RegisterHotKey(source.Handle, HotKeyId, WakeModifiers, WakeKey)) return;
        source.AddHook(OnWindowMessage);
        hotKeySource = source;
        open.ShortcutKeyDisplayString = "Ctrl+Alt+Shift+L";
    }

    private void ReleaseWakeHotKey(object? sender, EventArgs e)
    {
        if (hotKeySource is not { } source) return;
        if (!source.IsDisposed)
        {
            UnregisterHotKey(source.Handle, HotKeyId);
            source.RemoveHook(OnWindowMessage);
        }
        hotKeySource = null;
    }

    private IntPtr OnWindowMessage(IntPtr handle, int message, IntPtr parameter, IntPtr data, ref bool handled)
    {
        if (message == HotKeyMessage && parameter.ToInt64() == HotKeyId)
        {
            handled = true;
            RunOnUi(ShowWindow);
        }
        return IntPtr.Zero;
    }

    private Forms.ToolStripMenuItem Add(string label, Action action)
    {
        var item = new Forms.ToolStripMenuItem(label);
        item.Click += (_, _) => RunOnUi(action);
        menu.Items.Add(item);
        return item;
    }

    private void RunOnUi(Action action)
    {
        if (!exiting && !disposed && !window.Dispatcher.HasShutdownStarted)
            window.Dispatcher.BeginInvoke(action);
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (exiting) return;
        e.Cancel = true;
        window.Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (exiting || disposed) return;
            if (window is MainWindow main) main.CloseSecondaryWindows();
            window.Hide();
            if (markHintShown())
                notification.ShowBalloonTip(4500, "聚合文件库仍在运行",
                    "可从托盘重新打开主窗口。要停止收取并关闭应用，请选择“退出程序”。", Forms.ToolTipIcon.Info);
        });
    }

    public void ShowWindow()
    {
        if (exiting || disposed) return;
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        if (window.ShowActivated)
        {
            window.Activate();
            if (window is MainWindow main) main.FocusSearchBox();
        }
    }

    public void Refresh(bool paused, int count)
    {
        if (disposed) return;
        pause.Text = paused ? "继续收取" : "暂停收取";
        notification.Text = paused ? $"聚合文件库 · 收取已暂停（{count:N0} 项）" : $"聚合文件库 · {count:N0} 项待整理";
    }

    public void AllowExit() => exiting = true;

    public void RequestExit()
    {
        if (exiting || disposed) return;
        AllowExit();
        notification.Visible = false;
        exit();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ReleaseWakeHotKey(null, EventArgs.Empty);
        window.SourceInitialized -= RegisterWakeHotKey;
        window.Closed -= ReleaseWakeHotKey;
        window.Closing -= OnWindowClosing;
        notification.Visible = false;
        notification.Dispose();
        menu.Dispose();
        icon.Dispose();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
}
