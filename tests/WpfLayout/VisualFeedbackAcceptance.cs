using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FileLibrary.Core;

internal static class VisualFeedbackAcceptance
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static int Run(string appRoot, string output, string media)
    {
        var checks = new List<string>();
        var screenshots = new List<string>();
        void Check(bool result, string label)
        {
            if (!result) throw new InvalidOperationException(label);
            checks.Add(label);
        }

        var fixture = Directory.CreateDirectory(Path.Combine(output, "fixture"));
        var path = Path.Combine(fixture.FullName, "video.mp4");
        File.Copy(Path.Combine(media, "sample.mp4"), path);
        var recyclable = Path.Combine(fixture.FullName, "synthetic-recycle.txt");
        File.WriteAllText(recyclable, "synthetic test file");
        var stub = Path.Combine(fixture.FullName, "ordinary.txt");
        File.WriteAllText(stub, "synthetic test text");
        var options = VideoTools.Discover(Path.Combine(appRoot, "tools")) ?? throw new IOException("Locked FFmpeg missing");
        using var videoTools = new VideoTools(options);
        var tools = new DeferredCover(videoTools);
        using var store = new LibraryStore(Path.Combine(output, "profile"), tools);
        var source = store.AddSource(store.AddNode("Synthetic visual feedback").Id, fixture.FullName);
        store.SetSourceAllowRecycle(source.Id, true);
        store.ScanSourceAsync(source.Id).GetAwaiter().GetResult();
        store.SetVideoState(path, true, "ToWatch");
        var group = store.CreateFileGroup("Synthetic group");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var main = Assembly.LoadFrom(Path.Combine(appRoot, "AggregateFileLibrary.dll")).GetType("FileLibrary.UI.MainWindow", true)!;
        app.Dispatcher.BeginInvoke(async () =>
        {
            Window? window = null;
            string? failure = null;
            try
            {
                window = (Window)Activator.CreateInstance(main, store, true)!;
                window.ShowInTaskbar = false;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = -20000;
                window.Top = -20000;
                window.Width = 1380;
                window.Height = 850;
                Call(window, "SetViewMode", "large");
                window.Show();
                window.Activate();
                var results = Field<ListView>(window, "_results");
                await Until(() => window.IsActive && results.Items.Count == 3 && VideoContainer(results) is { } active &&
                    TilePart<Image>(active, "TileCover") is not null, "video template is realized and window receives focus");
                var cover = TilePart<Image>(VideoContainer(results)!, "TileCover")!;
                Check(cover.Visibility == Visibility.Collapsed, "cold video starts with its placeholder");
                tools.Release();
                bool animated = false;
                await Until(() =>
                {
                    if (cover.Visibility != Visibility.Visible) return false;
                    animated = cover.HasAnimatedProperties;
                    return true;
                }, "first real cover is displayed");
                Check(animated == SystemParameters.ClientAreaAnimation, "asynchronous cover uses the system animation setting");
                await Until(() => cover.Opacity == 1, "cover fade finishes at full opacity");
                Check(true, "asynchronous cover finishes at full opacity");

                var root = (FrameworkElement)window.Content;
                var toast = Field<Border>(window, "_operationToast");
                var label = Field<TextBlock>(window, "_operationToastText");
                var focusLine = Descendants<Border>(root).Single(element => element.Name == "ResultFocusLine");
                var privacyLine = Descendants<Border>(root).Single(element => element.Name == "PrivacyEdge");
                var count = Field<TextBlock>(window, "_count");
                Check(toast.Visibility == Visibility.Collapsed && !toast.IsHitTestVisible, "toast starts collapsed and is input transparent");
                Check(privacyLine.Visibility == Visibility.Collapsed && !privacyLine.IsHitTestVisible, "ordinary scope has no privacy edge");
                var video = store.GetAllResults(new SearchRequest(Kind: "video")).Single();
                var other = store.GetAllResults(new SearchRequest()).Single(item => item.FullPath == stub);
                var target = VideoContainer(results)!;
                results.SelectedItem = target.DataContext;
                target.Focus();
                await Until(() => focusLine.Visibility == Visibility.Visible, "keyboard focus shows the results edge");
                window.UpdateLayout();
                Check(focusLine.Height == 2 && Math.Abs(focusLine.ActualHeight - 2) < .5 && !focusLine.IsHitTestVisible,
                    $"result edge is a 2 DIP input-transparent overlay (rendered {focusLine.ActualHeight:F2} DIP)");
                Call(window, "SetFavorite", new[] { other }, true);
                await Until(() => label.Text.Contains("已收藏", StringComparison.Ordinal), "favorite success is surfaced");
                Check(store.GetAllResults(new SearchRequest(FavoritesOnly: true)).Any(item => item.FullPath == stub),
                    "favorite toast follows a persisted favorite");
                window.UpdateLayout();
                Check(results.IsKeyboardFocusWithin && toast.Visibility == Visibility.Visible &&
                    !Bounds(toast, root).IntersectsWith(Bounds(count, root)), "toast preserves results focus and stays above the count bar");

                foreach (var view in new[] { "large", "compact" })
                {
                    Call(window, "SetViewMode", view);
                    await Until(() => VideoContainer(results) is { } container &&
                        TilePart<Image>(container, "TileCover") is { Visibility: Visibility.Visible },
                        $"{view} video uses its warm thumbnail");
                    foreach (double scale in new[] { 1d, 1.5d })
                    {
                        VisualTreeHelper.SetRootDpi(window, new DpiScale(scale, scale));
                        foreach (var element in Descendants<UIElement>(window)) element.InvalidateMeasure();
                        window.UpdateLayout();
                        var container = VideoContainer(results)!;
                        var preview = TilePart<Grid>(container, "PreviewSurface")!;
                        Check(VisualTreeHelper.GetDpi(preview).DpiScaleX == scale, $"{view} visual DPI {scale:P0}");
                        var badges = new[] { "ExtensionBadge", "FavoriteBadge", "DriveBadge", "DurationBadge", "WatchBadge" }
                            .Select(name => TilePart<Border>(container, name) ?? throw new InvalidOperationException("Missing badge: " + name)).ToArray();
                        Check(badges.All(badge => badge.IsVisible && new Rect(preview.RenderSize).Contains(Bounds(badge, preview))),
                            $"{view} badges fit their preview at {scale:P0}");
                        for (int i = 0; i < badges.Length; i++)
                            for (int j = i + 1; j < badges.Length; j++)
                                Check(!Bounds(badges[i], preview).IntersectsWith(Bounds(badges[j], preview)),
                                    $"{view} {badges[i].Name} and {badges[j].Name} are separate at {scale:P0}");
                        Check(((TextBlock)badges[3].Child).Text.StartsWith("00:", StringComparison.Ordinal) &&
                            ((TextBlock)badges[4].Child).Text == "待看", $"{view} displays duration and watch state at {scale:P0}");
                        string name = $"{view}-{scale * 100:0}.png";
                        Render(root, Path.Combine(output, name), scale);
                        screenshots.Add(name);
                    }
                }
                var warm = TilePart<Image>(VideoContainer(results)!, "TileCover")!;
                Check(warm.Opacity == 1 && !warm.HasAnimatedProperties, "warm thumbnail is immediately opaque after view change");
                var rowType = VideoContainer(results)!.DataContext.GetType();
                object Model(FileItem item) => Activator.CreateInstance(rowType, item, false)!;
                string Label(FileItem item, string property) => (string)rowType.GetProperty(property)!.GetValue(Model(item))!;
                Check(Label(video with { Video = video.Video! with { DurationSeconds = 3922 }, WatchState = "Watched" }, "DurationBadge") == "1:05:22" &&
                    Label(video with { WatchState = "Watched" }, "WatchBadge") == "已看", "long duration and watched state format correctly");
                Check(Label(video with { Video = null }, "DurationBadge") == "" && Label(other, "WatchBadge") == "" &&
                    Label(other, "DurationBadge") == "", "unknown video duration and ordinary-file badges stay hidden");

                Call(window, "SetFavorite", new[] { other }, false);
                await Until(() => label.Text.Contains("取消收藏", StringComparison.Ordinal), "unfavorite success replaces the previous toast");
                Check(!store.GetAllResults(new SearchRequest(FavoritesOnly: true)).Any(item => item.FullPath == stub),
                    "unfavorite removes the persisted favorite");
                var batch = Interact(window, "添加标签", dialog =>
                {
                    var combo = Descendants<ComboBox>(dialog).Single();
                    ((TextBox)combo.Template.FindName("PART_EditableTextBox", combo)).Text = "fixture-tag";
                    Click(dialog, "添加标签");
                });
                Call(window, "AddTagsWithSuggestions", (object)new[] { other });
                await batch;
                await Until(() => label.Text.Contains("已添加标签", StringComparison.Ordinal), "batch tagging completes with feedback");
                Check(store.GetAllResults(new SearchRequest(TagFilter: "fixture-tag")).Any(item => item.FullPath == stub),
                    "batch tag is persisted");
                Call(window, "EditTag", new[] { other }, "fixture-tag", true);
                await Until(() => label.Text.Contains("已移除标签", StringComparison.Ordinal), "direct removal completes with feedback");
                Check(!store.GetAllResults(new SearchRequest(TagFilter: "fixture-tag")).Any(item => item.FullPath == stub),
                    "direct tag removal is persisted");
                Call(window, "ChangeGroupMembership", group.Id, new[] { other }, false);
                await Until(() => label.Text.Contains("已加入分组", StringComparison.Ordinal), "group membership completes with feedback");
                Check(store.GetAllResults(new SearchRequest(GroupId: group.Id)).Single().FullPath == stub, "joined group reflects the persisted membership");
                Call(window, "HideOperationToast");
                Call(window, "AddToBasket", (object)new[] { video });
                var basketDialog = Interact(window, "将暂存文件加入分组", dialog =>
                {
                    Descendants<ComboBox>(dialog).Single().SelectedIndex = 0;
                    Click(dialog, "确定");
                });
                var basket = (Task)Call(window, "AddBasketToGroup")!;
                await basketDialog;
                await basket;
                await Until(() => label.Text.Contains("已加入分组", StringComparison.Ordinal), "basket group success shows feedback");
                Check(Field<List<FileItem>>(window, "_dropBasket").Count == 0 &&
                    store.GetAllResults(new SearchRequest(GroupId: group.Id)).Any(item => item.FullPath == path),
                    "basket group completion consumes the basket and persists membership");
                var toastShown = Stopwatch.StartNew();
                await Task.Delay(1700);
                Check(toast.Visibility == Visibility.Visible, "toast remains visible before its display interval ends");
                await Until(() => toast.Visibility == Visibility.Collapsed && label.Text.Length == 0, "toast fades out and clears its text");
                Check(toastShown.Elapsed.TotalSeconds < 3.7, "toast dismisses automatically");

                var recycleItem = store.GetAllResults(new SearchRequest()).Single(item => item.FullPath == recyclable);
                var confirmation = Interact(window, "移到回收站", dialog => Click(dialog, "移到回收站"));
                var recycled = (Task)Call(window, "RecycleWithConfirmation", window, new[] { recycleItem }, false)!;
                await confirmation;
                await recycled;
                await Until(() => label.Text.Contains("已移至回收站", StringComparison.Ordinal), "confirmed recycle shows success");
                Check(!File.Exists(recyclable) && File.Exists(path) && File.Exists(stub), "only the isolated disposable fixture was recycled");

                var generation = Field<long>(window, "_privacyGeneration");
                Call(window, "SetPrivacyMode", true, false);
                Check(toast.Visibility == Visibility.Collapsed && label.Text == "" && privacyLine.Visibility == Visibility.Visible,
                    "entering privacy clears prior feedback and shows the privacy edge");
                Call(window, "ShowOperationToast", generation, "stale synthetic message");
                Check(toast.Visibility == Visibility.Collapsed && label.Text == "", "late completion cannot cross a privacy generation");
                Call(window, "ShowOperationToast", Field<long>(window, "_privacyGeneration"), "private fixture");
                Call(window, "SetPrivacyMode", false, false);
                Check(toast.Visibility == Visibility.Collapsed && label.Text == "" && privacyLine.Visibility == Visibility.Collapsed,
                    "leaving privacy clears the content immediately");
                var query = Field<TextBox>(window, "_query");
                query.Focus();
                await Until(() => focusLine.Visibility == Visibility.Collapsed, "results edge clears when focus moves to search");
                Check(true, "results edge follows keyboard focus without changing layout");
                Call(window, "ShowOperationToast", Field<long>(window, "_privacyGeneration"), "close fixture");
                window.Close();
                Check(toast.Visibility == Visibility.Collapsed && label.Text == "", "closing clears the toast content");
                window = null;
            }
            catch (Exception ex) { failure = ex.GetBaseException().ToString(); }
            finally
            {
                if (window is not null)
                {
                    foreach (Window dialog in window.OwnedWindows.Cast<Window>().ToArray()) dialog.Close();
                    window.Close();
                }
                File.WriteAllText(Path.Combine(output, "VISUAL_FEEDBACK.json"), JsonSerializer.Serialize(
                    new { status = failure is null ? "pass" : "fail", assertions = checks.Count, checks, screenshots, error = failure },
                    new JsonSerializerOptions { WriteIndented = true }));
                app.Shutdown(failure is null ? 0 : 1);
            }
        });
        return app.Run();
    }

    private static ListViewItem? VideoContainer(ListView results) => Descendants<ListViewItem>(results)
        .FirstOrDefault(item => item.DataContext?.GetType().GetProperty("Item")?.GetValue(item.DataContext) is FileItem { Kind: "video" });

    private static T? TilePart<T>(ListViewItem item, string name) where T : FrameworkElement
    {
        var presenter = Descendants<ContentPresenter>(item).FirstOrDefault(control =>
            ReferenceEquals(control.Content, item.DataContext) && control.ContentTemplate is not null);
        return presenter?.ContentTemplate.FindName(name, presenter) as T;
    }

    private static Rect Bounds(FrameworkElement element, Visual ancestor) =>
        element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

    private static IEnumerable<T> Descendants<T>(DependencyObject element) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            var child = VisualTreeHelper.GetChild(element, i);
            if (child is T matched) yield return matched;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void Render(FrameworkElement root, string path, double scale)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * scale), (int)Math.Ceiling(root.ActualHeight * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static async Task Interact(Window owner, string title, Action<Window> interact)
    {
        Window? dialog = null;
        await Until(() => (dialog = owner.OwnedWindows.Cast<Window>().FirstOrDefault(window => window.IsVisible && window.Title == title)) is not null,
            "real dialog: " + title);
        try { dialog!.UpdateLayout(); interact(dialog); }
        catch { dialog!.Close(); throw; }
    }

    private static void Click(Window window, string title)
    {
        var button = Descendants<Button>(window).Single(button =>
            Equals(button.Content, title) || System.Windows.Automation.AutomationProperties.GetName(button) == title);
        if (!button.IsEnabled) throw new InvalidOperationException("Disabled fixture action: " + title);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static object? Call(Window window, string name, params object[] args) =>
        window.GetType().GetMethod(name, Members)!.Invoke(window, args);

    private static T Field<T>(Window window, string name) => (T)window.GetType().GetField(name, Members)!.GetValue(window)!;

    private static async Task Until(Func<bool> condition, string label)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException(label);
            await Task.Delay(15);
        }
    }

    private sealed class DeferredCover(VideoTools tools) : IVideoTools
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => _ready.TrySetResult();
        public Task<VideoProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default) =>
            tools.ProbeAsync(path, cancellationToken);
        public async Task<byte[]?> ReadCoverAsync(FileItem file, double? manualSeconds = null, CancellationToken cancellationToken = default)
        {
            await _ready.Task.WaitAsync(cancellationToken);
            return await tools.ReadCoverAsync(file, manualSeconds, cancellationToken);
        }
        public Task<bool> CreateCoverAsync(FileItem file, string destination, double? manualSeconds = null, CancellationToken cancellationToken = default) =>
            tools.CreateCoverAsync(file, destination, manualSeconds, cancellationToken);
    }
}
