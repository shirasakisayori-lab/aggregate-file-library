using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FileLibrary.Core;

internal static class ExclusionLayoutAcceptance
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly List<string> Checks = new();
    private static readonly List<object> Layouts = new();
    private static bool HasToast(Window owner, string message) => Descendants<Border>(owner)
        .Any(border => border.Name == "OperationToast" && border.Visibility == Visibility.Visible &&
            border.Child is TextBlock text && text.Text == message);

    private const string Manage = "管理索引排除项…";
    private const string Exclude = "从索引排除";

    internal static int Run(string appRoot, string output, string area)
    {
        var root = Path.Combine(area, "synthetic source");
        var covered = Path.Combine(root, "IgnoredSubfolder");
        var sibling = Path.Combine(root, "IgnoredSubfolder-Backup");
        var direct = Sample(covered, "synthetic-chat.txt");
        Sample(sibling, "ordinary.txt");
        using var store = new LibraryStore(Path.Combine(area, "synthetic data"));
        var parent = store.AddSource(store.AddNode("合成来源").Id, root, "合成父来源", recursive: true);
        var overlap = store.AddSource(store.AddNode("合成独立来源").Id, covered, "合成重叠来源", recursive: true);
        store.ScanSourceAsync(parent.Id).GetAwaiter().GetResult();
        store.ScanSourceAsync(overlap.Id).GetAwaiter().GetResult();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var assembly = Assembly.LoadFrom(Path.Combine(appRoot, "AggregateFileLibrary.dll"));
        var mainType = assembly.GetType("FileLibrary.UI.MainWindow", true)!;
        app.Dispatcher.BeginInvoke(async () =>
        {
            Exception? failure = null;
            try
            {
                var window = (Window)Activator.CreateInstance(mainType, store, true)!;
                window.ShowActivated = false;
                window.ShowInTaskbar = false;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = -20000;
                window.Top = -20000;
                window.Width = 1000;
                window.Height = 640;
                window.Show();
                var tree = Field<TreeView>(window, "_tree");
                await Until(() => Rows(window).Length == 2, "synthetic source and sibling are shown at startup");
                var parentItem = Source(tree, parent.Id);
                parentItem.IsExpanded = true;
                await Until(() => HasFolder(parentItem, "IgnoredSubfolder"), "expanding the real source loads the actual child context menu");
                var child = parentItem.Items.OfType<TreeViewItem>().Single(item => Model(item) is SourceFolder { Name: "IgnoredSubfolder" });
                var excludeMenu = Menu(child, Exclude + "…");

                await Modal(window, Exclude, () => Click(excludeMenu), dialog =>
                {
                    Check(HasText(dialog, "文件保留在磁盘"), "folder context confirmation explains files stay on disk");
                    Check(HasText(dialog, @"\IgnoredSubfolder"), "folder context confirmation shows complete target");
                    Render(dialog, output, "exclusion-confirm-100", 1);
                    Click(Button(dialog, "取消"));
                    return Task.CompletedTask;
                });
                Check(store.GetIndexExclusions(parent.Id).Count == 0 && Rows(window).Length == 2,
                    "cancelling context confirmation keeps rule list and visible rows intact");
                await Modal(window, Exclude, () => Click(excludeMenu), dialog =>
                {
                    Click(Button(dialog, Exclude));
                    return Task.CompletedTask;
                });
                await Until(() => Rows(window).Length == 1 && Rows(window).Single().Name == "ordinary.txt",
                    "confirming from the context menu refreshes search immediately and keeps same-prefix sibling");
                await Until(() => HasToast(window, "目录已从索引排除"), "context success shows an exclusion toast");
                Check(File.Exists(direct), "context action does not delete source file");
                var overlapItem = Source(tree, overlap.Id);
                Check(overlapItem.Header is Panel header && header.Children.OfType<TextBlock>().Any(text => text.Text.Contains("已从索引排除")),
                    "overlapping explicit source explains inherited exclusion in its header");
                Check(overlapItem.ContextMenu!.Items.OfType<MenuItem>().All(item => !Equals(item.Header, "刷新来源")),
                    "blocked explicit source offers management without manual scan");
                await Modal(window, "索引排除项", () => Click(Menu(Source(tree, parent.Id), Manage)), async dialog =>
                {
                    var input = Descendants<TextBox>(dialog).Single(control => AutomationProperties.GetName(control) == "要排除的目录路径");
                    var rules = Descendants<ListBox>(dialog).Single(control => AutomationProperties.GetName(control) == "排除目录列表");
                    var add = Button(dialog, Exclude);
                    var restore = Button(dialog, "恢复并局部扫描");
                    var cancel = Button(dialog, "取消扫描");
                    Check(HasText(dialog, "文件保留在磁盘"), "source manager explains files stay on disk");
                    Check(!add.IsEnabled && restore.IsEnabled && !cancel.IsEnabled &&
                        rules.SelectedItem is string rule && string.Equals(rule, covered, StringComparison.OrdinalIgnoreCase),
                        "manager shows persisted effective path and appropriate initial button state");
                    VerifyLayout(dialog, output, input, add, restore, cancel);
                    var renderedPath = Descendants<TextBlock>(rules).Single(text => Equals(text.Text, rules.SelectedItem));
                    Check(renderedPath.TextWrapping == TextWrapping.Wrap && renderedPath.ActualHeight > renderedPath.FontSize * 1.5 &&
                        ScrollViewer.GetHorizontalScrollBarVisibility(rules) == ScrollBarVisibility.Disabled,
                        "long directory row wraps to show the excluded folder name");
                    input.Text = @"..\unrelated";
                    Click(add);
                    await Until(() => add.IsEnabled && store.GetIndexExclusions(parent.Id).Count == 1 &&
                        HasText(dialog, "路径") && !HasText(dialog, "正在应用"), "invalid management input preserves the existing rule and resumes controls");
                    Check(rules.Items.Count == 1, "invalid management input leaves the selection available");
                    Click(restore);
                    await Until(() => !restore.IsEnabled && !cancel.IsEnabled && rules.Items.Count == 0 && HasText(dialog, "已恢复并局部扫描"),
                        "restore action removes the rule, locally rescans and displays completion");
                    await Until(() => HasToast(window, "目录索引规则已恢复"), "restore success shows a recovery toast");
                    Check(Rows(window).Count(file => file.FullPath == direct) == 1, "local restore makes old file visible once across both sources");
                    Render(dialog, output, "exclusion-manager-restored", 1);
                    input.Text = "ignoredsubfolder";
                    Click(add);
                    await Until(() => rules.Items.Count == 1 && restore.IsEnabled && HasText(dialog, "已保存排除规则"),
                        "management can add a relative directory path and select the saved rule");
                    await Until(() => HasToast(window, "目录已从索引排除"), "management exclusions show confirmation toast");
                    Check(Rows(window).Length == 1 && File.Exists(direct), "management action reapplies the exclusion and preserves files");
                    Click(Button(dialog, "关闭"));
                });

                await Modal(window, "索引排除项", () => Click(Menu(Source(tree, overlap.Id), Manage)), dialog =>
                {
                    var list = Descendants<ListBox>(dialog).Single();
                    Check(list.Items.Count == 1 && Button(dialog, "恢复并局部扫描").IsEnabled,
                        "explicit source manager exposes the rule that covers its root");
                    Click(Button(dialog, "关闭"));
                    return Task.CompletedTask;
                });
                window.Close();
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                File.WriteAllText(Path.Combine(output, "EXCLUSIONS.json"), JsonSerializer.Serialize(
                    new { status = failure is null ? "pass" : "fail", assertions = Checks.Count, checks = Checks, layouts = Layouts,
                        error = failure?.ToString(), coverage = "Actual WPF menus and dialogs in inactive offscreen windows; simulated visual DPI." },
                    new JsonSerializerOptions { WriteIndented = true }));
                if (failure is not null) Console.Error.WriteLine(failure);
                app.Shutdown(failure is null ? 0 : 1);
            }
        });
        return app.Run();
    }

    private static void VerifyLayout(Window dialog, string output, TextBox input, Button add, Button restore, Button cancel)
    {
        var original = VisualTreeHelper.GetDpi(dialog);
        var root = (FrameworkElement)dialog.Content;
        try
        {
            foreach (double scale in new[] { 1.0, 1.5 })
            {
                VisualTreeHelper.SetRootDpi(dialog, new DpiScale(scale, scale));
                foreach (var element in Descendants<UIElement>(dialog)) element.InvalidateMeasure();
                dialog.UpdateLayout();
                Check(VisualTreeHelper.GetDpi(input).DpiScaleX == scale, $"management controls use visual DPI {scale:P0}");
                Rect Bounds(FrameworkElement control) => control.TransformToAncestor(root).TransformBounds(new Rect(control.RenderSize));
                var field = Bounds(input);
                var action = Bounds(add);
                var restoreBounds = Bounds(restore);
                var cancelBounds = Bounds(cancel);
                var close = Bounds(Button(dialog, "关闭"));
                Check(Math.Abs(field.Top - action.Top) < .8 && Math.Abs(field.Bottom - action.Bottom) < .8 &&
                    field.Height >= 27 && field.Height <= 31 && action.Left - field.Right >= 7 && field.Width > 170,
                    $"input and add action align with a usable gap at {scale:P0}");
                Check(Math.Abs(restoreBounds.Top - cancelBounds.Top) < .8 && Math.Abs(restoreBounds.Bottom - cancelBounds.Bottom) < .8 &&
                    restoreBounds.Right < cancelBounds.Left, $"scan actions align and remain separated at {scale:P0}");
                Check(close.Right <= root.ActualWidth + .5 && close.Bottom <= root.ActualHeight + .5 && close.Top > cancelBounds.Bottom,
                    $"close button sits inside the footer below scan actions at {scale:P0}");
                Layouts.Add(new { scale, inputTop = field.Top, inputHeight = field.Height, addTop = action.Top, addHeight = action.Height,
                    inputGap = action.Left - field.Right, restoreTop = restoreBounds.Top, restoreHeight = restoreBounds.Height,
                    cancelTop = cancelBounds.Top, cancelHeight = cancelBounds.Height, closeTop = close.Top });
                Render(dialog, output, $"exclusion-manager-{scale * 100:0}", scale);
            }
        }
        finally
        {
            VisualTreeHelper.SetRootDpi(dialog, original);
            foreach (var element in Descendants<UIElement>(dialog)) element.InvalidateMeasure();
            dialog.UpdateLayout();
        }
    }

    private static void Render(Window dialog, string output, string name, double scale)
    {
        dialog.UpdateLayout();
        var content = (FrameworkElement)dialog.Content;
        var size = new Size(content.ActualWidth + content.Margin.Left + content.Margin.Right,
            content.ActualHeight + content.Margin.Top + content.Margin.Bottom);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var paint = background.RenderOpen()) paint.DrawRectangle(dialog.Background, null, new Rect(size));
        bitmap.Render(background);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(output, name + ".png"));
        encoder.Save(stream);
    }

    private static async Task Modal(Window owner, string title, Action show, Func<Window, Task> interact)
    {
        var elapsed = Stopwatch.StartNew();
        Task? interaction = null;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) =>
        {
            var dialog = owner.OwnedWindows.Cast<Window>().FirstOrDefault(item => item.Title == title && item.IsLoaded);
            if (dialog is not null)
            {
                timer.Stop();
                interaction = Drive(dialog);
            }
            else if (elapsed.Elapsed > TimeSpan.FromSeconds(8))
            {
                timer.Stop();
                foreach (Window other in owner.OwnedWindows.Cast<Window>().ToArray()) other.Close();
            }
        };
        async Task Drive(Window dialog)
        {
            try { dialog.UpdateLayout(); await interact(dialog); }
            catch { if (dialog.IsVisible) dialog.Close(); throw; }
        }
        timer.Start();
        try { show(); }
        finally { timer.Stop(); }
        await (interaction ?? throw new InvalidOperationException("Missing actual modal: " + title));
    }

    private static async Task Until(Func<bool> predicate, string label)
    {
        var elapsed = Stopwatch.StartNew();
        while (!predicate())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException(label);
            await Task.Delay(30);
        }
        Check(true, label);
    }

    private static string Sample(string directory, string name)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, "generated for the isolated WPF test");
        return path;
    }

    private static T Field<T>(Window window, string name) => (T)window.GetType().GetField(name, Private)!.GetValue(window)!;
    private static FileItem[] Rows(Window window) => Field<IEnumerable>(window, "_rows").Cast<object>()
        .Select(row => (FileItem)row.GetType().GetProperty("Item")!.GetValue(row)!).ToArray();
    private static TreeViewItem Source(TreeView tree, string id) => TreeItems(tree.Items)
        .Single(item => Model(item) is SourceRoot root && root.Id == id);
    private static bool HasFolder(TreeViewItem parent, string name) => parent.Items.OfType<TreeViewItem>()
        .Any(item => Model(item) is SourceFolder folder && folder.Name == name);
    private static object? Model(TreeViewItem item) => item.Tag?.GetType().GetProperty("Model")?.GetValue(item.Tag);
    private static IEnumerable<TreeViewItem> TreeItems(ItemCollection items)
    {
        foreach (var item in items.OfType<TreeViewItem>())
        {
            yield return item;
            foreach (var child in TreeItems(item.Items)) yield return child;
        }
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T element) yield return element;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var item in Descendants<T>(VisualTreeHelper.GetChild(root, index))) yield return item;
    }
    private static bool HasText(Window dialog, string fragment) =>
        Descendants<TextBlock>(dialog).Any(text => text.Text.Contains(fragment, StringComparison.Ordinal));
    private static MenuItem Menu(TreeViewItem item, string label) =>
        item.ContextMenu!.Items.OfType<MenuItem>().Single(menu => Equals(menu.Header, label));
    private static Button Button(Window dialog, string label) =>
        Descendants<Button>(dialog).Single(button => Equals(button.Content, label));
    private static void Click(MenuItem menu) => menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void Check(bool test, string label)
    {
        if (!test) throw new InvalidOperationException(label);
        Checks.Add(label);
    }
}
