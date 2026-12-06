using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FileLibrary.Core;
using FileLibrary.UI;

namespace FileLibrary;

internal static class FileManagementSmoke
{
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string PngPrompt = "Smoke prompt";

    public static async Task Run(MainWindow window, LibraryStore store, string output, Action<bool, string> check, Func<string, Task> render)
    {
        var fixtures = Path.Combine(Path.GetFullPath(output), "file-management-fixture");
        var primary = Path.Combine(fixtures, "primary");
        var folder = Path.Combine(primary, "selected-folder");
        var sibling = Path.Combine(primary, "selected-folder-extra");
        var other = Path.Combine(fixtures, "other", "selected-folder");
        foreach (var path in new[] { folder, sibling, other }) Directory.CreateDirectory(path);

        const int total = 3807;
        var expected = Enumerable.Range(1, total).Select(number => $"WpfNatural-{number}.txt").ToArray();
        for (int number = total; number >= 1; number--)
            File.WriteAllText(Path.Combine(primary, $"WpfNatural-{number}.txt"), "owned search fixture");
        File.WriteAllText(Path.Combine(folder, "WpfScoped-target.txt"), "owned folder fixture");
        File.WriteAllText(Path.Combine(sibling, "WpfScoped-sibling.txt"), "owned sibling fixture");
        File.WriteAllText(Path.Combine(other, "WpfScoped-other.txt"), "owned other-source fixture");

        const string bomText = "UTF-16 プレビュー · 合成文本";
        var rgbPixels = new byte[320 * 64 * 3];
        for (int offset = 0; offset < rgbPixels.Length; offset += 3)
        {
            rgbPixels[offset] = 215;
            rgbPixels[offset + 1] = 105;
            rgbPixels[offset + 2] = (byte)((offset / 3 % 320) * 255 / 319);
        }

        var png = Path.Combine(folder, "WpfPreview-1.png");
        var webp = Path.Combine(folder, "WpfPreview-2.webp");
        var bom = Path.Combine(folder, "WpfPreview-3.txt");
        var invalid = Path.Combine(folder, "WpfPreview-4.txt");
        var longText = Path.Combine(folder, "WpfPreview-5.txt");
        WritePng(png, rgbPixels);
        await WriteWebPAsync(webp, check);
        File.WriteAllText(bom, bomText, Encoding.Unicode);
        File.WriteAllBytes(invalid, [0xC3, 0x28]);
        File.WriteAllText(longText, new string('x', 16383) + "界tail", new UTF8Encoding(false));

        var category = store.AddNode("文件管理验收");
        var source = store.AddSource(category.Id, primary, "验收主来源", recursive: true);
        var second = store.AddSource(category.Id, Path.GetDirectoryName(other)!, "验收次来源", recursive: true);
        await store.ScanSourceAsync(source.Id);
        await store.ScanSourceAsync(second.Id);

        var list = Field<ListView>(window, "_results");
        var query = Field<TextBox>(window, "_query");
        var detail = Field<StackPanel>(window, "_detail");
        var scopeMode = Field<ComboBox>(window, "_scopeMode");
        Call(window, "RebuildTree");
        Call(window, "SetNavigationVisible", true);
        Call(window, "SetInspectorVisible", true);
        Call(window, "SetTheme", "light");
        scopeMode.SelectedIndex = 0;
        Field<ComboBox>(window, "_source").SelectedIndex = 0;
        Field<ComboBox>(window, "_kind").SelectedIndex = 0;

        async Task Layout()
        {
            await window.Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.ApplicationIdle);
        }

        async Task Search(string text, bool descending = false)
        {
            query.Text = text;
            Call(window, "SetSort", 1, descending);
            Field<DispatcherTimer>(window, "_searchDelay").Stop();
            await (Task)Call(window, "SearchAsync", true)!;
            await Layout();
        }

        async Task WaitFor(Func<bool> condition, string description)
        {
            var clock = Stopwatch.StartNew();
            while (!condition() && clock.Elapsed < TimeSpan.FromSeconds(8))
            {
                await Task.Delay(40);
                await Layout();
            }
            check(condition(), description);
        }

        int Realized() => Enumerable.Range(0, list.Items.Count)
            .Count(index => list.ItemContainerGenerator.ContainerFromIndex(index) is ListViewItem);
        IReadOnlyList<FileItem> Selected() => (IReadOnlyList<FileItem>)Call(window, "SelectedFiles")!;
        string[] Names() => list.Items.Cast<object>().Select(row => Item(row).Name).ToArray();
        bool DetailHas(string value) => detail.Children.OfType<TextBlock>().Any(block => block.Text == value);
        object FindRow(string path) => list.Items.Cast<object>().Single(row => Item(row).FullPath == path);
        Call(window, "SetViewMode", "large");
        window.Width = 1380;
        window.Height = 850;
        Call(window, "SwitchOrganizationMode", "sources");
        var navigationActions = Field<System.Windows.Controls.Primitives.UniformGrid>(window, "_navigationActions");
        string[] NavigationActions() => navigationActions.Children.OfType<Button>().Where(button => button.IsVisible)
            .Select(AutomationProperties.GetName).ToArray();
        await Layout();
        check(NavigationActions().SequenceEqual(["添加来源", "新建分类"]), "source sidebar offers add source and new category");
        Call(window, "SwitchOrganizationMode", "groups");
        await Layout();
        check(NavigationActions().SequenceEqual(["新建分组", "添加来源"]), "group sidebar offers new group and add source");
        Call(window, "SwitchOrganizationMode", "sources");
        scopeMode.SelectedIndex = 0;
        await Search("WpfNatural");
        check(Field<int>(window, "_total") == total && list.Items.Count == total && Names().SequenceEqual(expected),
            "natural ascending order binds all 3,807 results in one snapshot");
        check(Field<TextBlock>(window, "_selectionScope").Text.Length == 0,
            "selection scope omits the duplicate result count when nothing is selected");
        check(list.SelectionMode == SelectionMode.Extended && Realized() is > 0 and < 64,
            "large tile view keeps extended selection and realizes a sparse set of 3,807 items");
        var initial = list.Items[0];
        var distant = list.Items[174];
        list.SelectedItems.Add(initial);
        list.SelectedItems.Add(distant);
        check(Selected().Select(item => item.Name).SequenceEqual([expected[0], expected[174]]) && DetailHas("已选 2 项"),
            "extended selection spans unrealized rows and shows details in result order");

        list.ScrollIntoView(distant);
        await WaitFor(() => list.ItemContainerGenerator.ContainerFromItem(distant) is ListViewItem { IsSelected: true },
            "ScrollIntoView realizes the distant selected tile");
        check(list.ItemContainerGenerator.ContainerFromItem(initial) is null && Realized() < 64,
            "scrolling recycles old tiles while keeping their selection");
        window.Width = 1000;
        window.Height = 640;
        await Layout();
        var header = (Grid)((Border)((Grid)window.Content).Children[0]).Child;
        var navigation = (Grid)header.Children[0];
        var actions = (StackPanel)header.Children[1];
        var breadcrumb = Field<StackPanel>(window, "_breadcrumb");
        var longSegment = new TextBlock { Text = new string('长', 120) };
        breadcrumb.Children.Add(longSegment);
        await Layout();
        var pathViewer = Visuals<ScrollViewer>(navigation).Single();
        var actionsRight = actions.TranslatePoint(new Point(actions.ActualWidth, 0), header).X;
        var queryTop = query.TranslatePoint(new Point(), (Grid)window.Content).Y;
        check(pathViewer.ExtentWidth > pathViewer.ViewportWidth && actions.Children.OfType<Button>()
            .Select(AutomationProperties.GetName).SequenceEqual(["导航", "详情", "待整理", "更多", "设置"]) &&
            actionsRight <= header.ActualWidth && actions.Children.OfType<Button>().All(button => button.ActualWidth >= button.DesiredSize.Width - button.Margin.Left - button.Margin.Right - 1) &&
            queryTop - header.ActualHeight is >= 0 and < 16,
            "long paths clip at minimum width while the five global actions and the first search row stay visible");
        breadcrumb.Children.Remove(longSegment);
        list.ScrollIntoView(distant);
        await Layout();
        check(Realized() is > 0 and < 64 && Selected().Count == 2 &&
            list.ItemContainerGenerator.ContainerFromItem(distant) is ListViewItem { IsSelected: true },
            "minimum layout keeps scrolled tiles sparse and preserves extended selection");
        check(Field<TextBlock>(window, "_selectionScope").Text == "已选 2 项",
            "selected results show a concise selection count at minimum width");
        await render("file-management-grid-minimum.png");
        Call(window, "SetViewMode", "compact");
        await Layout();
        list.ScrollIntoView(distant);
        await Layout();
        check(Realized() is > 0 and < 64 && Selected().Count == 2 &&
            list.ItemContainerGenerator.ContainerFromItem(distant) is ListViewItem { IsSelected: true },
            "compact tile view keeps sparse realization and selected rows after changing view");

        list.SelectAll();
        check(Selected().Count == total && DetailHas($"已选 {total:N0} 项") &&
            Field<TextBlock>(window, "_selectionScope").Text == $"已选全部 {total:N0} 项",
            "ListView SelectAll selects the full bound snapshot");
        var rowsSource = list.ItemsSource;
        var thumbnails = Field<CancellationTokenSource>(window, "_thumbnailCancel");
        var scroll = Visuals<ScrollViewer>(list).First();
        scroll.ScrollToBottom();
        await Layout();
        check(Names().SequenceEqual(expected) && Selected().Count == total && Realized() is > 0 and < 64,
            "scrolling to the bottom preserves the full ordered snapshot and sparse realization");
        list.UnselectAll();
        Call(window, "SelectAllResults");
        await WaitFor(() => Selected().Count == total, "explicit select-all includes all filtered results");
        check(Selected().Count == total && Field<TextBlock>(window, "_selectionScope").Text == "已选全部 3,807 项",
            "explicit select-all covers the bound result set");
        list.UnselectAll();
        check(list.Items.Count == total && Names().Skip(3800).SequenceEqual(expected.Skip(3800)) && Realized() is > 0 and < 64,
            "the tail remains ordered and virtualized after scrolling");
        Click(Field<Button>(window, "_backToTop"));
        await Layout();
        check(Visuals<ScrollViewer>(list).First().VerticalOffset == 0 && ReferenceEquals(list.ItemsSource, rowsSource),
            "back-to-top returns to the start without replacing bound rows");
        await Search("");
        await Search("WpfNatural", descending: true);
        check(Names().SequenceEqual(expected.Reverse()), "natural descending order reverses the full numeric filename order");

        window.Width = 1380;
        window.Height = 850;
        Call(window, "SetViewMode", "list");
        await Search("WpfScoped");
        check(list.Items.Count == 3, "global search finds the two identically named folders and the sibling prefix");
        list.SelectedItem = FindRow(Path.Combine(folder, "WpfScoped-target.txt"));
        await Layout();
        Click(Visuals<Button>(detail).Single(button => AutomationProperties.GetName(button) == "仅看此子目录"));
        await Search("WpfScoped");
        check(list.Items.Count == 1 && Item(list.Items[0]).SourceId == source.Id &&
            Item(list.Items[0]).Name == "WpfScoped-target.txt",
            "inspector subfolder scope excludes the same relative folder in another source and sibling prefix");

        list.SelectedIndex = 0;
        await Layout();
        Call(window, "PopulateFileMenu", list.ContextMenu, Selected());
        var fileActions = list.ContextMenu.Items.OfType<MenuItem>().ToDictionary(menu => (string)menu.Header);
        check(fileActions["打开"].IsEnabled && fileActions["复制文件"].IsEnabled &&
            fileActions["复制完整路径"].IsEnabled && !fileActions["整理所选音视频…"].IsEnabled,
            "single text-file context menu enables safe file actions and disables media organization");
        var drop = (DataObject)typeof(MainWindow).GetMethod("FileDrop", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [Selected().Select(item => item.FullPath)])!;
        using var dropEffect = (MemoryStream)drop.GetData("Preferred DropEffect")!;
        check(drop.GetFileDropList().Cast<string>().SequenceEqual([Path.Combine(folder, "WpfScoped-target.txt")]) &&
            dropEffect.ToArray().SequenceEqual(new byte[] { 1, 0, 0, 0 }),
            "FileDrop carries selected absolute paths with copy preference");

        void EnterQuery()
        {
            var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(query), 0, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            query.RaiseEvent(enter);
            if (!enter.Handled) throw new InvalidOperationException("Enter did not submit the search box");
        }

        scopeMode.SelectedIndex = 0;
        query.Text = "WpfNatural";
        EnterQuery();
        check(!Field<DispatcherTimer>(window, "_searchDelay").IsEnabled,
            "search-box Enter starts immediately and cancels pending typed debounce");
        query.Text = "WpfNatural-37";
        query.Text = "WpfNatural-370";
        query.Text = "WpfNatural-3701";
        check(Field<DispatcherTimer>(window, "_searchDelay").IsEnabled, "consecutive typing shares the debounce timer");
        await WaitFor(() => list.Items.Count == 1 && Names()[0] == "WpfNatural-3701.txt",
            "latest typed query wins against an in-flight explicit search");
        await Search("WpfNatural");
        rowsSource = list.ItemsSource;
        thumbnails = Field<CancellationTokenSource>(window, "_thumbnailCancel");
        var retained = list.Items[650];
        list.SelectedItem = retained;
        list.ScrollIntoView(retained);
        await Layout();
        var viewer = Visuals<ScrollViewer>(list).First();
        var retainedOffset = viewer.VerticalOffset;
        await (Task)Call(window, "SearchAsync", true)!;
        await Layout();
        check(retainedOffset > 0 && Math.Abs(viewer.VerticalOffset - retainedOffset) < 1 &&
            ReferenceEquals(list.SelectedItem, retained) && ReferenceEquals(list.ItemsSource, rowsSource) &&
            ReferenceEquals(Field<CancellationTokenSource>(window, "_thumbnailCancel"), thumbnails) &&
            !thumbnails.IsCancellationRequested,
            "unchanged refresh preserves selection, scroll, rows and thumbnail work");

        var tree = Field<TreeView>(window, "_tree");
        var sourceTree = tree.Items.OfType<TreeViewItem>().SelectMany(Walk).First(item =>
            item.Tag?.GetType().GetProperty("Model")?.GetValue(item.Tag) is SourceRoot root && root.Id == source.Id);
        sourceTree.IsExpanded = true;
        var childFolder = sourceTree.Items.OfType<TreeViewItem>().First(item =>
        {
            var tag = item.Tag;
            var scope = tag?.GetType().GetProperty("Scope")?.GetValue(tag);
            return Equals(scope?.GetType().GetProperty("Folder")?.GetValue(scope), "selected-folder");
        });
        childFolder.IsSelected = true;
        childFolder.BringIntoView();
        var enterFolder = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(tree), 0, Key.Enter)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        tree.RaiseEvent(enterFolder);
        await Layout();
        check(ReferenceEquals(tree.SelectedItem, childFolder), "source child can be selected in the navigation tree");
        check(!Field<DispatcherTimer>(window, "_searchDelay").IsEnabled,
            "folder selection starts immediately without the typed debounce");
        await WaitFor(() => list.Items.Count == 0 && Field<int>(window, "_total") == 0, "folder keeps the current search text");
        await (Task)Call(window, "NavigateHistory", true)!;
        await Layout();
        viewer = Visuals<ScrollViewer>(list).First();
        await WaitFor(() => list.Items.Count == total && list.SelectedItem is not null,
            "back restores the full result snapshot and deep history anchor");
        check(query.Text == "WpfNatural" && Names().SequenceEqual(expected) &&
            list.SelectedItem is { } restored && Item(restored).Name == Item(retained).Name &&
            Math.Abs(viewer.VerticalOffset - retainedOffset) < 1,
            "back restores query, selected identity and scrolled position");
        await (Task)Call(window, "NavigateHistory", false)!;
        check(list.Items.Count == 0 && query.Text == "WpfNatural", "forward restores the narrowed folder and query");
        var returning = (Task)Call(window, "NavigateHistory", true)!;
        window.NotifyBackgroundScan(new ScanReport(source.Id, 0, 0, 0, source.FileCount, "Online", []));
        await returning;
        await WaitFor(() => Names().Length == total && list.SelectedItem is { } current && Item(current).Name == Item(retained).Name,
            "same-query background refresh restores the history selection");
        await Layout();
        viewer = Visuals<ScrollViewer>(list).First();
        check(Math.Abs(viewer.VerticalOffset - retainedOffset) < 1,
            $"same-query background refresh restores scroll (expected {retainedOffset}, actual {viewer.VerticalOffset})");
        check(Field<int>(window, "_total") == total && Names().SequenceEqual(expected),
            "same-query background refresh keeps the full ordered snapshot");
        await (Task)Call(window, "NavigateHistory", false)!;
        check(list.Items.Count == 0 && Field<int>(window, "_total") == 0,
            "forward after concurrent refresh returns to the empty folder");

        scopeMode.SelectedIndex = 0;
        Call(window, "SetViewMode", "large");
        await Search("WpfPreview");
        check(Names().SequenceEqual(Enumerable.Range(1, 5).Select(number => $"WpfPreview-{number}" +
            (number == 1 ? ".png" : number == 2 ? ".webp" : ".txt"))), "preview fixture appears as five naturally ordered tiles");

        var pngRow = FindRow(png);
        list.SelectedItem = pngRow;
        await WaitFor(() => IsRealThumbnail(pngRow) && detail.Children.OfType<Image>().Any() &&
            PreviewSection(detail, "生成参数") is not null, "selected PNG has a thumbnail and generation parameter preview");
        var parameters = PreviewSection(detail, "生成参数")!;
        parameters.IsExpanded = true;
        check(PreviewBox(parameters) is { IsReadOnly: true, Text: PngPrompt } &&
            Visuals<TextBlock>(detail).Any(block => block.Text == "320 × 64 像素"),
            "PNG inspector displays the exact parameters and source dimensions");
        // Leave the inspector scrolled to the expanded metadata for the screenshot.
        parameters.BringIntoView();
        await Layout();
        var gridImage = ThumbnailImage(list, pngRow);
        check(gridImage.Stretch == Stretch.Uniform && detail.Children.OfType<Image>().Single().Stretch == Stretch.Uniform,
            "whole-image mode preserves aspect ratio in grid and inspector");
        await render("file-management-whole.png");

        var prefs = Field<UiPreferences>(window, "_preferences");
        Call(window, "ApplySettings", prefs with { CropThumbnails = true });
        await Layout();
        var crop = ThumbnailImage(list, pngRow);
        check(crop.Stretch == Stretch.UniformToFill && IsThumbnailClipped(crop) &&
            detail.Children.OfType<Image>().Single().Stretch == Stretch.Uniform && ReferenceEquals(pngRow, list.SelectedItem),
            "crop mode clips grid overflow and keeps inspector image whole and selected");
        await render("file-management-crop.png");
        Call(window, "ApplySettings", prefs);

        var webpRow = FindRow(webp);
        var tools = (VideoTools)store.VideoTools!;
        var decodedWebP = await tools.ReadImageThumbnailAsync(Item(webpRow));
        check(decodedWebP is { Length: > 8 } && decodedWebP.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
            "packaged FFmpeg decodes the real WebP fixture as a PNG thumbnail");
        list.SelectedItem = webpRow;
        await WaitFor(() => IsRealThumbnail(webpRow) && detail.Children.OfType<Image>().Any() &&
            Visuals<TextBlock>(detail).Any(block => block.Text == "96 × 32 像素"),
            "WebP tile and inspector show a real thumbnail and original dimensions");

        var bomRow = FindRow(bom);
        list.SelectedItem = bomRow;
        await WaitFor(() => PreviewSection(detail, "文本预览") is not null && Thumbnail(bomRow) is not null,
            "text inspector and type icon loaded after switching from image");
        var textSection = PreviewSection(detail, "文本预览")!;
        textSection.IsExpanded = true;
        check(PreviewBox(textSection) is { IsReadOnly: true, Text: bomText } && !IsRealThumbnail(bomRow) &&
            !detail.Children.OfType<Image>().Any() && PreviewSection(detail, "生成参数") is null,
            "UTF-16 BOM decodes, fallback icon stays out of inspector, and prior image content is cleared");
        var invalidRow = FindRow(invalid);
        await WaitFor(() => Thumbnail(invalidRow) is not null, "second text tile loads its type icon");
        check(ReferenceEquals(Thumbnail(bomRow), Thumbnail(invalidRow)), "text files share a single extension icon");
        textSection.BringIntoView();
        await render("file-management-text.png");

        list.SelectedItem = FindRow(invalid);
        await WaitFor(() => PreviewSection(detail, "文本预览") is not null,
            "invalid UTF-8 fixture has a text preview status");
        var invalidSection = PreviewSection(detail, "文本预览")!;
        check(PreviewBox(invalidSection) is null &&
            ((StackPanel)invalidSection.Content).Children.OfType<TextBlock>().Any(block => block.Text == "无法识别文本编码。"),
            "strict text decoding rejects malformed UTF-8");

        list.SelectedItem = FindRow(longText);
        await WaitFor(() => PreviewSection(detail, "文本预览") is not null, "large text fixture has a preview");
        var truncatedSection = PreviewSection(detail, "文本预览")!;
        check(PreviewBox(truncatedSection) is { Text.Length: 16383 } truncated && truncated.Text.All(c => c == 'x') &&
            ((StackPanel)truncatedSection.Content).Children.OfType<TextBlock>().Any(block => block.Text.Contains("16 KiB")),
            "text preview truncates at 16 KiB without splitting a UTF-8 character");
        list.UnselectAll();
        foreach (var path in new[] { png, webp, bom, invalid, longText })
        {
            using (var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                check(exclusive.Length > 0, $"preview releases exclusive access to {Path.GetFileName(path)}");
            File.Move(path, path + ".renamed");
            File.Move(path + ".renamed", path);
        }

        await Search("WpfNatural");
        var focusedTile = (ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(0)!;
        var panel = Visuals<VirtualizingTilePanel>(list).Single();
        await WaitFor(() => Visuals<TextBlock>(focusedTile).Any(label => Equals(label.Tag, "tile-file-name") && label.Inlines.Count > 1),
            "realized tile displays keyword highlights");
        FocusManager.SetIsFocusScope(list, true);
        FocusManager.SetFocusedElement(list, focusedTile);
        check(ReferenceEquals(FocusManager.GetFocusedElement(list), focusedTile), "tile holds logical focus before collection reset");
        ((System.Collections.IList)list.ItemsSource).Clear();
        await Layout();
        check(panel.Children.Count == 0 && VisualTreeHelper.GetParent(focusedTile) != panel,
            "collection reset removes the logically focused tile and all old visual children");
        FocusManager.SetFocusedElement(list, null);
        FocusManager.SetIsFocusScope(list, false);
        await Search("");
        list.ScrollIntoView(list.Items[170]);
        await Layout();
        check(panel.Children.Cast<ListViewItem>().Any() && panel.Children.Cast<ListViewItem>().All(tile =>
            list.ItemContainerGenerator.IndexFromContainer(tile) >= 0 &&
            Visuals<TextBlock>(tile).FirstOrDefault(text => Equals(text.Tag, "tile-file-name")) is { } label &&
            label.Text == Item(tile.DataContext).Name && label.GetBindingExpression(TextBlock.TextProperty) != null),
            "recycled tile labels use the current row and a live name binding after clearing the keyword");

        await Search("WpfNatural");
        File.Move(Path.Combine(primary, expected[0]), Path.Combine(primary, "WpfNatural-3808.txt"));
        await store.ScanSourceAsync(source.Id);
        var reordered = expected.Skip(1).Append("WpfNatural-3808.txt").ToArray();
        var refreshing = (Task)Call(window, "SearchAsync", true)!;
        await refreshing;
        await Layout();
        check(Field<int>(window, "_total") == total && Names().SequenceEqual(reordered) && Realized() is > 0 and < 64,
            "same-total requery replaces the full snapshot with ordered rows and a virtualized viewport");
        Call(window, "SelectAllResults");
        await WaitFor(() => Selected().Count == total, "explicit selection includes the full reordered result set");
        Call(window, "SetFavorite", Selected(), true);
        await WaitFor(() => Selected().Count == total && Selected().All(file => file.Favorite),
            "batch favorite refresh retains all filtered selections and updates their data");
        Call(window, "EditTag", Selected(), "WpfBatchTag", false);
        await WaitFor(() => Selected().Count == total && Selected().All(file => file.Tags == "WpfBatchTag"),
            "batch tagging refresh retains the full result selection");
        Call(window, "SelectAllResults");
        await Search("WpfScoped");
        check(Selected().Count == 0 && Field<TextBlock>(window, "_selectionScope").Text.Length == 0,
            "a new filter clears the previous full-result selection");

        var original = Path.Combine(folder, "WpfRename-keep-this-long-filename-before-1128 (1).txt");
        var renamed = Path.Combine(folder, "WpfRename-finished.txt");
        File.WriteAllText(original, "owned rename sample");
        await store.ScanSourceAsync(source.Id);
        var renameGroup = store.CreateFileGroup("重命名回归组");
        store.AddToFileGroup(renameGroup.Id, [original]);
        store.SetTags(original, "rename-tag");
        store.SetFavorite([original], true);
        check((bool)Call(window, "SelectTreeScope", childFolder.Tag.GetType().GetProperty("Scope")!.GetValue(childFolder.Tag)!)!,
            "rename fixture can be reached through its physical folder scope");
        await Search("WpfRename");
        var renameRow = FindRow(original);
        await WaitFor(() => list.ItemContainerGenerator.ContainerFromItem(renameRow) is ListViewItem, "long filename tile is realized");
        var tileLabel = Visuals<TextBlock>((ListViewItem)list.ItemContainerGenerator.ContainerFromItem(renameRow)!)
            .First(label => Equals(label.Tag, "tile-file-name"));
        check(tileLabel.Text.Contains('…') && tileLabel.Text.EndsWith("1128 (1).txt"),
            "highlighted long filename keeps the middle ellipsis and suffix");
        check(tileLabel.ToolTip is string tooltip && tooltip.Contains(Path.GetFileName(original)), "tile tooltip shows the full filename");
        var meta = (string)renameRow.GetType().GetProperty("TileMeta")!.GetValue(renameRow)!;
        check(meta.Contains("文档") && !meta.Contains("验收主来源"), "directory tile summarizes type and size without repeating its source");
        var pathMenu = Field<ScrollViewer>(window, "_breadcrumbScroll").ContextMenu;
        check(pathMenu?.Items.OfType<MenuItem>().Any(entry => Equals(entry.Header, "复制当前目录路径")) == true &&
            Equals(Call(window, "DestinationFor", Field<object>(window, "_scope")), folder), "breadcrumb offers the real folder path");

        list.SelectedItem = renameRow;
        var context = new ContextMenu();
        Call(window, "PopulateFileMenu", context, Selected());
        check(context.Items.OfType<MenuItem>().Any(entry => Equals(entry.Header, "重命名…") && entry.IsEnabled && entry.InputGestureText == "F2") &&
            Visuals<Button>(detail).Any(button => AutomationProperties.GetName(button) == "重命名…" && button.IsEnabled),
            "file menu and inspector expose the same rename action");
        Call(window, "OpenSecondaryWindow", Field<object>(window, "_scope"));
        var secondary = Field<List<MainWindow>>(window, "_secondaryWindows").Single();
        try
        {
            Field<TextBox>(secondary, "_query").Text = "WpfRename";
            var secondaryList = Field<ListView>(secondary, "_results");
            await WaitFor(() => secondaryList.Items.Count == 1 && Item(secondaryList.Items[0]).FullPath == original,
                "second window browses the rename fixture");
            secondaryList.SelectedIndex = 0;
            Exception? renameError = null;
            bool dialogHandled = false;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            timer.Tick += (_, _) =>
            {
                var dialog = window.OwnedWindows.Cast<Window>().FirstOrDefault(owned => owned.Title == "重命名文件");
                if (dialog == null) return;
                timer.Stop();
                try
                {
                    var input = Visuals<TextBox>(dialog).Single();
                    var ok = Visuals<Button>(dialog).Single(button => button.IsDefault);
                    var grant = Visuals<CheckBox>(dialog).Single();
                    check(input.Text == Path.GetFileName(original) && input.SelectedText == Path.GetFileNameWithoutExtension(original),
                        "F2 rename selects the filename stem");
                    input.Text = Path.GetFileName(renamed);
                    check(!ok.IsEnabled, "rename requires explicit permission for the read-only source");
                    grant.IsChecked = true;
                    check(ok.IsEnabled, "granting file-write permission enables rename");
                    dialogHandled = true;
                    Click(ok);
                }
                catch (Exception ex) { renameError = ex; dialog.DialogResult = false; }
            };
            timer.Start();
            try
            {
                list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(list), 0, Key.F2)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                await WaitFor(() => dialogHandled || renameError != null, "F2 opens and drives the native rename dialog");
                if (renameError != null) throw renameError;
                await WaitFor(() => Selected() is [var file] && file.FullPath == renamed && secondaryList.SelectedItem is { } selected &&
                    Item(selected).FullPath == renamed, "both windows keep the renamed file selected");
            }
            finally { timer.Stop(); }
        }
        finally { secondary.Close(); }
        check(File.Exists(renamed) && !File.Exists(original) && Selected()[0] is { Favorite: true, Tags: "rename-tag" } &&
            store.GetGroupMemberships().Any(member => member.GroupId == renameGroup.Id && member.FullPath == renamed),
            "UI rename preserves scan indexing, tag, favorite and group membership at the new path");

        await VerifyMenus(window, list, pathMenu!, check, Layout);

        const string unbrokenName = "V063NoSpaces_alpha_beta_suffix_123.txt";
        var nested = Path.Combine(folder, "nested");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, unbrokenName), "owned marquee/navigation sample");
        var emptyLayerChild = Directory.CreateDirectory(Path.Combine(primary, "empty-layer", "branch"));
        File.WriteAllText(Path.Combine(emptyLayerChild.FullName, "V063Layer-only.txt"), "owned subfolder fixture");
        await store.ScanSourceAsync(source.Id);
        Call(window, "RebuildTree");
        var fileScope = Field<object>(window, "_scope");
        var nestedScope = Activator.CreateInstance(fileScope.GetType(),
            ["nested", null, source.Id, Path.Combine("selected-folder", "nested"), null, null, null])!;
        check((bool)Call(window, "SelectTreeScope", nestedScope)!, "nested scope is reachable in the source tree");
        await Search("V063NoSpaces");
        TextBlock NameLabel() => Visuals<TextBlock>((ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(0)!)
            .Single(text => Equals(text.Tag, "tile-file-name"));
        Border DriveBadge() => Visuals<Border>((ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(0)!)
            .Single(border => border.Child is TextBlock text &&
                text.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path.Path == "DriveBadge");
        var abbreviatedName = NameLabel().Text;
        check(abbreviatedName.Contains('…') && abbreviatedName.EndsWith("_123.txt") && abbreviatedName.Length <= 36 &&
            NameLabel().ActualHeight is > 16 and <= 32.5 && NameLabel().TextWrapping == TextWrapping.Wrap,
            "unbroken filename over36 visual units wraps with middle ellipsis and complete suffix");
        await Search("");
        check(list.Items.Count == 1 && NameLabel().Text == abbreviatedName &&
            NameLabel().GetBindingExpression(TextBlock.TextProperty) != null && DriveBadge().Visibility == Visibility.Collapsed,
            "clearing a highlight restores the filename binding and keeps the drive badge hidden inside a source");

        object? ScopeValue(string property)
        {
            var scope = Field<object>(window, "_scope");
            return scope.GetType().GetProperty(property)!.GetValue(scope);
        }
        KeyEventArgs Backspace(UIElement origin)
        {
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(origin), 0, Key.Back)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            origin.RaiseEvent(key);
            return key;
        }
        Backspace(query);
        check(Equals(ScopeValue("Folder"), Path.Combine("selected-folder", "nested")), "Backspace in the search field leaves the current folder alone");
        check(Backspace(list).Handled && Equals(ScopeValue("Folder"), "selected-folder"), "Backspace outside editors navigates to the parent folder");
        check(Backspace(list).Handled && Equals(ScopeValue("SourceId"), source.Id) && ScopeValue("Folder") == null,
            "Backspace from a top-level folder navigates to its source");
        check(Backspace(list).Handled && Equals(ScopeValue("NodeId"), category.Id), "Backspace from a source navigates to its category");
        check(Backspace(list).Handled && ScopeValue("NodeId") == null && ScopeValue("SourceId") == null,
            "Backspace from the top-level category reaches all files");
        MouseButtonEventArgs SideButton(MouseButton button)
        {
            var mouse = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, button) { RoutedEvent = Mouse.PreviewMouseDownEvent };
            window.RaiseEvent(mouse);
            return mouse;
        }
        check(SideButton(MouseButton.XButton1).Handled && Equals(ScopeValue("NodeId"), category.Id), "first side button goes back in history");
        check(SideButton(MouseButton.XButton2).Handled && ScopeValue("NodeId") == null, "second side button goes forward in history");
        await Search("V063NoSpaces");
        check(DriveBadge().Visibility == Visibility.Visible, "all-library cards still show the drive badge");

        await VerifyFolderBrowsing(window, store, list, store.GetSources().Single(item => item.Id == source.Id),
            check, Search, WaitFor, render);
        await VerifyMarquee(window, list, store.GetSources().Single(item => item.Id == source.Id), total,
            check, Layout, Search, WaitFor);

        foreach (var theme in new[] { "light", "gray", "dark" })
        {
            Call(window, "SetTheme", theme);
            await Layout();
            foreach (int dpi in new[] { 96, 144, 192 })
                SaveIconAtlas(output, theme, dpi, check);
        }
        Call(window, "SetTheme", "light");
    }

    private static async Task VerifyFolderBrowsing(MainWindow window, LibraryStore store, ListView list, SourceRoot source,
        Action<bool, string> check, Func<string, bool, Task> search, Func<Func<bool>, string, Task> waitFor, Func<string, Task> render)
    {
        var include = Field<CheckBox>(window, "_includeSubfolders");
        var tree = Field<TreeView>(window, "_tree");
        var panel = Field<WrapPanel>(window, "_subfolderPanel");
        var scroll = Field<ScrollViewer>(window, "_subfolderScroll");
        var scopeType = Field<object>(window, "_scope").GetType();
        object Scope(string title, string? id = null, SavedSearch? saved = null) => Activator.CreateInstance(scopeType,
            [title, saved?.Request.NodeId, id, saved?.Request.FolderRelativePath, saved, saved?.Request.GroupId, null])!;
        SearchRequest Current() => (SearchRequest)Call(window, "Request")!;
        bool Idle() => Field<CancellationTokenSource?>(window, "_searchCancel") == null;
        Button Card(string title) => Visuals<Button>(panel).Single(button => AutomationProperties.GetName(button) == title);
        bool OpenCard(string title)
        {
            var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Control.PreviewMouseDoubleClickEvent };
            Card(title).RaiseEvent(click);
            return click.Handled;
        }

        check((bool)Call(window, "SelectTreeScope", Scope(source.Name, source.Id))!, "hierarchical browse fixture opens the source root");
        await search("", false);
        check(include.IsEnabled && include.IsChecked == true && Current().IncludeSubfolders &&
            Field<int>(window, "_total") == source.FileCount && scroll.IsVisible && scroll.MaxHeight == 68 &&
            Card("selected-folder") is { AllowDrop: true, ContextMenu.Items.Count: > 0 },
            "source opens in flat mode and renders actionable child folders above the files");

        var rootFiles = Directory.GetFiles(source.RootPath).Length;
        include.IsChecked = false;
        await waitFor(() => Idle() && Field<int>(window, "_total") == rootFiles,
            "turning off include subfolders searches only the direct source-root files");
        check(list.Items.Cast<object>().All(row => !Item(row).RelativePath.Contains(Path.DirectorySeparatorChar)) &&
            Field<TextBlock>(window, "_scopeHint").Text.Contains("仅当前层", StringComparison.Ordinal),
            "current layer excludes grandchildren and describes the active scope");
        await render("v063-layered-source.png");

        var savedRoot = store.SaveSearch("来源根层级验收", Current());
        Call(window, "RebuildTree");
        check((bool)Call(window, "SelectTreeScope", Scope(savedRoot.Name, source.Id, savedRoot))!,
            "layered smart list saved at the source root is selectable");
        await search("", false);
        check(include.IsEnabled && include.IsChecked == false && Current().FolderRelativePath == null &&
            scroll.IsVisible && Field<int>(window, "_total") == rootFiles,
            "reopening a source-root smart list restores its toggle, direct results and folder cards");
        check((bool)Call(window, "SelectTreeScope", Scope(source.Name, source.Id))!, "physical source remains reachable from its smart list");
        await search("", false);

        check(OpenCard("selected-folder") && Current().FolderRelativePath == "selected-folder", "double-clicking a folder card enters that folder");
        await waitFor(() => Idle() && scroll.IsVisible && Visuals<Button>(panel).Any(button => AutomationProperties.GetName(button) == "nested"),
            "child navigation refreshes the strip to the next layer");
        check(tree.SelectedItem is TreeViewItem { IsSelected: true, Tag: { } tag } &&
            tag.GetType().GetProperty("Model")!.GetValue(tag) is SourceFolder { RelativePath: "selected-folder" } &&
            !Current().IncludeSubfolders && list.Items.Cast<object>().All(row => !Item(row).RelativePath.Contains($"nested{Path.DirectorySeparatorChar}")),
            "folder-card navigation selects and expands the matching tree path and keeps current-layer mode");

        var nestedCard = Card("nested");
        var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(nestedCard), 0, Key.Enter)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        nestedCard.RaiseEvent(enter);
        check(enter.Handled && Current().FolderRelativePath == Path.Combine("selected-folder", "nested"), "Enter on a folder card enters its directory");
        await (Task)Call(window, "NavigateHistory", true)!;
        check(Current().FolderRelativePath == "selected-folder" && !Current().IncludeSubfolders,
            "going back from a folder card restores the parent and its current-layer setting");
        check((bool)Call(window, "NavigateParentScope")! && Current().FolderRelativePath == null,
            "the Alt+Up parent action returns to the source root");
        await waitFor(() => Idle() && scroll.IsVisible && Visuals<Button>(panel).Any(button => AutomationProperties.GetName(button) == "empty-layer"),
            "returning to the source restores its direct folder cards");

        check(OpenCard("empty-layer"), "empty current-layer fixture opens from its card");
        await waitFor(() => Idle() && list.Items.Count == 0 && scroll.IsVisible && Visuals<Button>(panel).Any(button => AutomationProperties.GetName(button) == "branch"),
            "empty current layer keeps the remaining child folder card visible");
        check(Field<StackPanel>(window, "_welcome").Children.OfType<TextBlock>().Any(block => block.Text.Contains("双击上方子文件夹", StringComparison.Ordinal)),
            "empty-layer hint explains opening a child folder or switching back to flat view");
        await render("v063-layered-empty.png");
        var saved = store.SaveSearch("层级浏览验收", Current());
        include.IsChecked = true;
        await waitFor(() => Idle() && list.Items.Count == 1, "re-enabling the switch includes the nested file");
        check(scroll.IsVisible, "flat browsing still shows direct subfolder navigation when the query is blank");
        await search("V063Layer", false);
        check(!scroll.IsVisible && list.Items.Count == 1, "keywords hide folder cards without hiding matched files");
        Call(window, "RebuildTree");
        check((bool)Call(window, "SelectTreeScope", Scope(saved.Name, source.Id, saved))!, "layered smart list is selectable from the tree");
        await search("", false);
        check(include.IsChecked == false && !Current().IncludeSubfolders && list.Items.Count == 0 && scroll.IsVisible,
            "reopening the smart list restores its saved current-layer filter and available folders");
        check((bool)Call(window, "SelectTreeScope", Scope("全部文件"))!, "all files is reachable after the saved scoped search");
        include.IsChecked = true;
        await search("", false);
        check(!include.IsEnabled && !scroll.IsVisible, "all-library browsing disables the directory toggle and hides folder cards");
    }

    private static async Task VerifyMenus(MainWindow window, ListView list, ContextMenu pathMenu, Action<bool, string> check, Func<Task> layout)
    {
        check(window.UseLayoutRounding && window.SnapsToDevicePixels && TextOptions.GetTextRenderingMode(window) == TextRenderingMode.ClearType &&
            TextOptions.GetTextFormattingMode(window) == (VisualTreeHelper.GetDpi(window).DpiScaleX <= 1.5
                ? TextFormattingMode.Display : TextFormattingMode.Ideal), "window uses DPI-appropriate pixel-aligned text rendering");
        var source = Field<ComboBox>(window, "_source");
        var textBox = Field<TextBox>(window, "_extension");
        var textBoxEnabled = textBox.IsEnabled;
        var comboPopup = (Popup)source.Template.FindName("PART_Popup", source);
        var comboScroll = Visuals<ScrollViewer>(comboPopup.Child).Single();
        check(comboScroll.VerticalScrollBarVisibility == ScrollBarVisibility.Auto && comboScroll.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled,
            "source dropdown scrolls vertically only when its items overflow");
        try
        {
            textBox.IsEnabled = false;
            textBox.ApplyTemplate();
            check(!source.IsEnabled && ((UIElement)source.Template.FindName("ComboSurface", source)).Opacity == .55 &&
                ((UIElement)textBox.Template.FindName("InputSurface", textBox)).Opacity == .55,
                "disabled combo and text input visibly dim their template content");
        }
        finally { textBox.IsEnabled = textBoxEnabled; }

        var origin = new Point(window.Left, window.Top);
        var opacity = window.Opacity;
        var width = window.Width;
        var styles = Application.Current.Resources;
        var menuStyle = (Style)styles[typeof(ContextMenu)];
        var invisibleMenu = new Style(typeof(ContextMenu), menuStyle);
        invisibleMenu.Setters.Add(new Setter(UIElement.OpacityProperty, 0d));
        styles[typeof(ContextMenu)] = invisibleMenu;
        ContextMenu? actions = null;
        try
        {
            // Move the transparent test HWND to a real work area so screen-edge adjustment is included.
            window.Opacity = 0;
            window.Left = SystemParameters.WorkArea.Left + 15;
            window.Top = SystemParameters.WorkArea.Top + 15;
            window.Width = window.MinWidth;
            await layout();
            pathMenu.PlacementTarget = Field<ScrollViewer>(window, "_breadcrumbScroll");
            pathMenu.IsOpen = true;
            await layout();
            var pathScroll = Visuals<ScrollViewer>(pathMenu).Single();
            check(pathMenu.Items.Count == 1 && pathScroll.VerticalScrollBarVisibility == ScrollBarVisibility.Auto &&
                pathScroll.ComputedVerticalScrollBarVisibility == Visibility.Collapsed,
                "one-entry breadcrumb menu has no disabled vertical scrollbar");
            pathMenu.IsOpen = false;
            var button = Visuals<Button>(window).Single(control => AutomationProperties.GetName(control) == "操作");
            foreach (var (target, widthLabel) in new (FrameworkElement Target, string Label)[]
            {
                (button, "minimum right anchor"),
                (list, "minimum left anchor"),
                (button, "regular right anchor"),
                (list, "regular left anchor")
            })
            {
                if (widthLabel.StartsWith("regular", StringComparison.Ordinal)) window.Width = width;
                await layout();
                if (ReferenceEquals(target, button)) Click(button);
                else Call(window, "ShowResultActions", target);
                await layout();
                actions = PresentationSource.CurrentSources.OfType<PresentationSource>().SelectMany(presentation =>
                    presentation.RootVisual is { } root ? Visuals<ContextMenu>(root) : [])
                    .Single(menu => menu.IsOpen && ReferenceEquals(menu.PlacementTarget, target));
                var scroll = Visuals<ScrollViewer>(actions).Single();
                var inspector = Field<FrameworkElement>(window, "_inspectorPanel");
                var popupLeft = actions.PointToScreen(new Point()).X;
                var popupRight = actions.PointToScreen(new Point(actions.ActualWidth, 0)).X;
                var resultLeft = list.PointToScreen(new Point()).X;
                var resultRight = list.PointToScreen(new Point(list.ActualWidth, 0)).X;
                var inspectorLeft = inspector.PointToScreen(new Point()).X;
                check(scroll.VerticalScrollBarVisibility == ScrollBarVisibility.Auto &&
                    scroll.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled,
                    $"{widthLabel} result action menu only scrolls vertically when needed");
                check(actions.ActualWidth is >= 210 and <= 340 && popupLeft >= resultLeft - 1 &&
                    popupRight <= resultRight + 1 && popupRight < inspectorLeft,
                    $"{widthLabel} result action menu fits within 210–340 DIP and stays inside results " +
                    $"({actions.ActualWidth:F1} DIP, {popupLeft:F1}–{popupRight:F1}, results {resultLeft:F1}–{resultRight:F1}, inspector {inspectorLeft:F1})");
                actions.IsOpen = false;
                actions = null;
            }
        }
        finally
        {
            if (actions != null) actions.IsOpen = false;
            pathMenu.IsOpen = false;
            styles[typeof(ContextMenu)] = menuStyle;
            window.Left = origin.X;
            window.Top = origin.Y;
            window.Width = width;
            window.Opacity = opacity;
            await layout();
        }
    }

    private static async Task VerifyMarquee(MainWindow window, ListView list, SourceRoot source, int total, Action<bool, string> check,
        Func<Task> layout, Func<string, bool, Task> search, Func<Func<bool>, string, Task> waitFor)
    {
        var dragOut = new List<IReadOnlyList<FileItem>>();
        var timer = Field<DispatcherTimer>(window, "_marqueeScroll");
        Func<ScrollContentPresenter, bool> capture = _ => true;
        Action<IReadOnlyList<FileItem>> drag = dragOut.Add;
        var detail = Field<StackPanel>(window, "_detail");
        ScrollViewer Viewer() => Visuals<ScrollViewer>(list).First();
        ScrollContentPresenter Viewport()
        {
            var viewer = Viewer();
            return (ScrollContentPresenter)viewer.Template.FindName("PART_ScrollContentPresenter", viewer);
        }
        ListViewItem Container(int index) => (ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(index)!;
        Point At(int index, double x, double y) => Container(index).TranslatePoint(new Point(x, y), Viewport());
        void Arm(Point position, ModifierKeys modifiers = ModifierKeys.None)
        {
            var viewport = Viewport();
            Call(window, "ArmResultPointer", (DependencyObject)viewport.InputHitTest(position)!,
                viewport.TranslatePoint(position, list), modifiers);
        }
        bool Move(Point position)
        {
            var result = (bool)Call(window, "MoveResultPointer", position, capture, drag)!;
            // The smoke drives the same timer action deterministically without moving the user's pointer.
            timer.Stop();
            return result;
        }
        void Finish() => Call(window, "FinishResultPointer");
        IReadOnlyList<FileItem> Selected() => (IReadOnlyList<FileItem>)Call(window, "SelectedFiles")!;
        bool SelectedIs(params int[] indices)
        {
            var expected = indices.Select(index => list.Items[index]).ToHashSet();
            return expected.SetEquals(list.SelectedItems.Cast<object>()) &&
                Selected().Select(item => item.FullPath).SequenceEqual(indices.Select(index => Item(list.Items[index]).FullPath));
        }
        async Task ScrollTo(double y)
        {
            Viewer().ScrollToVerticalOffset(y);
            await layout();
        }

        Call(window, "SetViewMode", "large");
        await search("WpfNatural", false);
        await ScrollTo(0);
        var tilePanel = Visuals<VirtualizingTilePanel>(list).Single();
        var columns = tilePanel.Children.OfType<ListViewItem>().Count(tile => tile.TranslatePoint(new Point(), Viewport()).Y < 5);
        var twoTiles = At(1, 40, 75);
        var gap = new Point(1, 1);
        list.SelectedIndex = 2;
        var oldDetail = detail.Children[0];
        Arm(gap);
        check(!Move(new Point(2, 2)) && list.SelectedIndex == 2, "moving within the drag threshold retains the previous selection");
        check(Move(twoTiles) && SelectedIs(0, 1) && ReferenceEquals(detail.Children[0], oldDetail) &&
            Field<TextBlock>(window, "_selectionScope").Text.StartsWith("已选 2 项", StringComparison.Ordinal),
            "grid gap drag replaces the selection and updates the count before refreshing details");
        Finish();
        check(!ReferenceEquals(detail.Children[0], oldDetail), "marquee completion refreshes the inspector");

        var nextGap = new Point(At(1, 0, 0).X - 1, 1);
        Arm(nextGap, ModifierKeys.Control);
        check(Move(At(2, 40, 75)) && SelectedIs(0, 2), "Ctrl marquee toggles the intersection and adds new tiles");
        check(Move(twoTiles) && SelectedIs(0), "shrinking Ctrl marquee recomputes from the mouse-down selection");
        Finish();
        Arm(nextGap, ModifierKeys.Shift);
        check(Move(At(2, 40, 75)) && SelectedIs(0, 1, 2), "Shift marquee adds tiles to the mouse-down selection");
        Finish();

        Arm(gap);
        check(Move(twoTiles), "grid marquee starts before scrolling");
        var offset = Viewer().VerticalOffset;
        Call(window, "AutoScrollMarquee", new Point(twoTiles.X, Viewport().ActualHeight - 1));
        await layout();
        check(Viewer().VerticalOffset > offset, "grid marquee scrolls at the bottom edge without a mouse move");
        await ScrollTo(tilePanel.TileHeight * 6);
        check(Move(At(columns * 7 + 1, 40, 60)) && list.ItemContainerGenerator.ContainerFromIndex(0) == null &&
            SelectedIs(Enumerable.Range(0, 8).SelectMany(row => new[] { row * columns, row * columns + 1 }).ToArray()),
            "grid marquee selects the exact logical cells across scroll and recycled containers");
        Finish();
        check(dragOut.Count == 0, "grid marquee never routes to external file dragging");

        await ScrollTo(0);
        list.UnselectAll();
        var icon = At(0, 40, 40);
        Arm(icon);
        check(Move(icon + new Vector(16, 0)) && dragOut is [var exported] &&
            exported.Select(file => file.FullPath).SequenceEqual([Item(list.Items[0]).FullPath]),
            "dragging an unselected thumbnail retains single-file export");
        list.SelectedItems.Add(list.Items[0]);
        list.SelectedItems.Add(list.Items[1]);
        Arm(At(1, 40, 142));
        list.SelectedItem = list.Items[1]; // WPF's default plain mouse-down selection before the drag threshold.
        check(Move(At(1, 54, 142)) && dragOut.Count == 2 &&
            dragOut[1].Select(file => file.FullPath).SequenceEqual(Enumerable.Range(0, 2).Select(index => Item(list.Items[index]).FullPath)) &&
            SelectedIs(0, 1), "dragging selected tile content restores and exports the full pre-press selection");

        Call(window, "SetViewMode", "list");
        await search("WpfScoped", false);
        await ScrollTo(0);
        var last = Container(list.Items.Count - 1);
        var blank = last.TranslatePoint(new Point(30, last.ActualHeight + 6), Viewport());
        Arm(blank);
        check(Move(At(0, 30, 10)) && SelectedIs(0, 1, 2), "detailed-list whitespace supports an upward marquee");
        Finish();

        await search("WpfNatural", false);
        var rowHeight = Container(0).ActualHeight;
        await ScrollTo(rowHeight * 10);
        var first = At(12, 45, 10);
        Arm(first);
        check(!Move(first + new Vector(0, 7)) && Move(At(13, 45, 12)) && SelectedIs(12, 13),
            "unselected list content starts marquee only after eight DIP and includes the starting row");
        offset = Viewer().VerticalOffset;
        Call(window, "AutoScrollMarquee", new Point(first.X, Viewport().ActualHeight - 1));
        await layout();
        check(Viewer().VerticalOffset > offset, "list marquee scrolls at the bottom edge using pixel offsets");
        await ScrollTo(rowHeight * 70);
        check(Move(At(75, 45, 12)) && list.ItemContainerGenerator.ContainerFromIndex(12) == null &&
            SelectedIs(Enumerable.Range(12, 64).ToArray()), "list marquee retains every exact row across a nonzero start offset and recycling");
        var tree = Field<TreeView>(window, "_tree");
        var treeRoot = tree.Items[0];
        var location = Field<object>(window, "_presentedLocation");
        var marquee = Field<object>(window, "_marquee");
        offset = Viewer().VerticalOffset;
        window.NotifyBackgroundScan(new ScanReport(source.Id, 0, 0, 0, source.FileCount, source.Status, []));
        await layout();
        check(ReferenceEquals(treeRoot, tree.Items[0]) && ReferenceEquals(location, Field<object>(window, "_presentedLocation")) &&
            ReferenceEquals(marquee, Field<object>(window, "_marquee")) && Viewer().VerticalOffset == offset &&
            SelectedIs(Enumerable.Range(12, 64).ToArray()), "unchanged background scan preserves tree, search, scroll and active marquee");
        Finish();
        check(dragOut.Count == 2, "list marquee never routes to external file dragging");

        window.NotifyBackgroundScan(new ScanReport(source.Id, 0, 0, 0, source.FileCount, source.Status, []) { VideoMetadataChanged = true });
        await waitFor(() => !ReferenceEquals(location, Field<object>(window, "_presentedLocation")),
            "a metadata-only background change still refreshes the results");
        check(ReferenceEquals(treeRoot, tree.Items[0]) && Viewer().VerticalOffset == offset,
            "metadata-only refresh keeps the tree and result viewport when the rows are unchanged");

        Call(window, "SelectAllResults");
        await waitFor(() => Selected().Count == total, "select-all includes the full results before Ctrl marquee");
        var excluded = new[] { Item(list.Items[75]).FullPath, Item(list.Items[76]).FullPath };
        Arm(At(75, 40, 10), ModifierKeys.Control);
        check(Move(At(76, 40, 12)) && Selected().Count == total - 2,
            "Ctrl marquee deselects only the two hit rows from the full result set");
        Finish();
        await search("WpfNatural", false);
        check(Selected().Count == total - 2 && Selected().All(file => !excluded.Contains(file.FullPath)) &&
            list.SelectedItems.Count == list.Items.Count - 2 &&
            !Field<TextBlock>(window, "_selectionScope").Text.Contains("全部", StringComparison.Ordinal),
            "refresh preserves the selected subset and does not label it select-all");
        list.UnselectAll();
    }

    private static T Field<T>(MainWindow window, string name) =>
        (T)typeof(MainWindow).GetField(name, InstanceMembers)!.GetValue(window)!;

    private static void SetField(MainWindow window, string name, object value) =>
        typeof(MainWindow).GetField(name, InstanceMembers)!.SetValue(window, value);

    private static object? Call(MainWindow window, string name, params object[] args) =>
        typeof(MainWindow).GetMethods(InstanceMembers).Single(method => method.Name == name &&
            method.GetParameters().Length == args.Length).Invoke(window, args);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static IEnumerable<TreeViewItem> Walk(TreeViewItem item)
    {
        yield return item;
        foreach (var child in item.Items.OfType<TreeViewItem>())
            foreach (var descendant in Walk(child))
                yield return descendant;
    }

    private static FileItem Item(object row) => (FileItem)row.GetType().GetProperty("Item")!.GetValue(row)!;

    private static ImageSource? Thumbnail(object row) => (ImageSource?)row.GetType().GetProperty("Thumbnail")!.GetValue(row);

    private static bool IsRealThumbnail(object row) =>
        (bool)row.GetType().GetProperty("HasRealThumbnail")!.GetValue(row)! && Thumbnail(row) is BitmapSource;

    private static Expander? PreviewSection(StackPanel detail, string header) =>
        detail.Children.OfType<StackPanel>().SelectMany(panel => panel.Children.OfType<Expander>())
            .SingleOrDefault(section => Equals(section.Header, header));

    private static TextBox? PreviewBox(Expander expander) =>
        ((StackPanel)expander.Content).Children.OfType<TextBox>().SingleOrDefault();

    private static Image ThumbnailImage(ListView list, object row) =>
        Visuals<Image>((ListViewItem)list.ItemContainerGenerator.ContainerFromItem(row))
            .Single(image => ReferenceEquals(image.Source, Thumbnail(row)));

    private static bool IsThumbnailClipped(Image image)
    {
        var viewport = VisualTreeHelper.GetParent(image) as FrameworkElement;
        return image.ClipToBounds || VisualTreeHelper.GetClip(image) != null ||
            viewport is { ClipToBounds: true } || (viewport != null && VisualTreeHelper.GetClip(viewport) != null);
    }

    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Visuals<T>(VisualTreeHelper.GetChild(root, index)))
                yield return child;
    }

    private static void WritePng(string path, byte[] pixels)
    {
        var image = BitmapSource.Create(320, 64, 96, 96, PixelFormats.Rgb24, null, pixels, 320 * 3);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var encoded = new MemoryStream();
        encoder.Save(encoded);
        var png = encoded.ToArray();
        using var file = File.Create(path);
        const int afterIhdr = 33;
        file.Write(png.AsSpan(0, afterIhdr));
        var payload = Encoding.Latin1.GetBytes("parameters\0" + PngPrompt);
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, payload.Length);
        file.Write(number);
        file.Write("tEXt"u8);
        file.Write(payload);
        // CRC32 of the tEXt chunk type and the fixed synthetic parameters payload.
        BinaryPrimitives.WriteUInt32BigEndian(number, 0x7fccaa9d);
        file.Write(number);
        file.Write(png.AsSpan(afterIhdr));
    }

    private static async Task WriteWebPAsync(string path, Action<bool, string> check)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        foreach (string argument in new[] { "-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i",
            "testsrc2=size=96x32:rate=1", "-frames:v", "1", "-threads", "1", "-c:v", "libwebp", path })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException("Timed out generating the synthetic WebP fixture.");
        }
        check(process.ExitCode == 0 && File.Exists(path), "packaged FFmpeg generates a WebP fixture " + await stderr);
    }

    private static void SaveIconAtlas(string output, string theme, int dpi, Action<bool, string> check)
    {
        var names = UiIcons.Names.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        const int columns = 6;
        const int cellWidth = 112;
        const int cellHeight = 58;
        int width = columns * cellWidth;
        int height = ((names.Length + columns - 1) / columns) * cellHeight;
        double scale = dpi / 96d;
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(UiTheme.Surface, null, new Rect(0, 0, width, height));
            for (int index = 0; index < names.Length; index++)
            {
                double x = index % columns * cellWidth;
                double y = index / columns * cellHeight;
                drawing.DrawRectangle(null, new Pen(UiTheme.Border, 1), new Rect(x + 1, y + 1, cellWidth - 2, cellHeight - 2));
                drawing.DrawImage(UiIcons.Source(names[index], UiTheme.Ink), new Rect(x + 44, y + 7, 24, 24));
                var label = new FormattedText(names[index], CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 10, UiTheme.Muted, scale);
                drawing.DrawText(label, new Point(x + (cellWidth - label.Width) / 2, y + 36));
            }
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale), dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        int stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        bool HasInk(int index)
        {
            var background = UiTheme.Surface.Color;
            int left = (int)((index % columns * cellWidth + 44) * scale);
            int top = (int)((index / columns * cellHeight + 7) * scale);
            int size = (int)(24 * scale);
            for (int y = top; y < top + size; y++)
                for (int x = left; x < left + size; x++)
                {
                    int offset = y * stride + x * 4;
                    if (pixels[offset + 3] == 255 && (Math.Abs(pixels[offset] - background.B) > 8 ||
                        Math.Abs(pixels[offset + 1] - background.G) > 8 || Math.Abs(pixels[offset + 2] - background.R) > 8))
                        return true;
                }
            return false;
        }
        check(names.Length > 0 && Enumerable.Range(0, names.Length).All(HasInk), $"all {names.Length} {theme} icon glyphs render at {dpi} DPI");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(output, $"file-management-icons-{theme}-{dpi}.png"));
        encoder.Save(file);
    }
}
