using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using FileLibrary.Core;

namespace FileLibrary.UI;

public sealed partial class MainWindow
{
    private readonly ComboBox _direction = new();
    private readonly ToggleButton _advancedFilters = new() { Content = "更多筛选" };
    private readonly TextBlock _selectionScope = new();
    private Button _backToTop = null!;
    private bool _sortFollowsQuery = true;
    private bool _settingSort;
    private bool _selectingRows;
    private bool _selectAllWhenReady;
    private bool HasFullResultSelection => _total > 0 && _rows.Count == _total && _results.SelectedItems.Count == _total;
    private CancellationTokenSource? _detailCancel;
    private IReadOnlyList<string>? _commonTags;
    private readonly ExternalPreview _externalPreview = new();

    private void SetSort(int index, bool descending)
    {
        _settingSort = true;
        try
        {
            _sort.SelectedIndex = index;
            _direction.SelectedIndex = descending ? 1 : 0;
            _direction.IsEnabled = index > 0;
        }
        finally { _settingSort = false; }
    }

    private void SortByColumn(int index)
    {
        _sortFollowsQuery = false;
        bool descending = _sort.SelectedIndex == index ? _direction.SelectedIndex != 1 : SortDefaultsDescending(index);
        SetSort(index, descending);
        DebounceSearch();
    }

    private void UpdateFilterSummary()
    {
        int count = string.IsNullOrWhiteSpace(_extension.Text) ? 0 : 1;
        if (TreeSourceId == null && _source.SelectedItem is SourceChoice { Id: not null, Locked: false }) count++;
        if (_online.IsChecked == true) count++;
        if (!string.IsNullOrWhiteSpace(_tagFilter.Text)) count++;
        if (_untaggedOnly.IsChecked == true) count++;
        if (_kind.SelectedIndex == 3)
            count += new[] { _duration, _resolution, _watch }.Count(filter => filter.SelectedIndex > 0);
        _advancedFilters.Content = count > 0 ? $"更多筛选（{count}）" : "更多筛选";
    }

    private void ClearFilters()
    {
        _kind.SelectedIndex = 0;
        _extension.Clear();
        _tagFilter.Clear();
        _untaggedOnly.IsChecked = false;
        if (TreeSourceId == null) _source.SelectedIndex = 0;
        _online.IsChecked = _favorites.IsChecked = false;
        _duration.SelectedIndex = _resolution.SelectedIndex = _watch.SelectedIndex = 0;
        DebounceSearch();
    }

    private void AttachResultActions()
    {
        _results.SelectionChanged += async (_, _) =>
        {
            if (_selectingRows) return;
            _selectAllWhenReady = false;
            if (_rows.Count < _total && _pendingHistoryRestore?.Request == _presentedLocation?.Request) _pendingHistoryRestore = null;
            UpdateSelectionScope();
            ShowDetails();
            if (_externalPreview.IsActive && _results.IsKeyboardFocusWithin &&
                _results.SelectedItem is FileRow row) await _externalPreview.SwitchAsync(row.Item);
        };
        _results.MouseDoubleClick += (_, e) =>
        {
            if (ResultContainer(e.OriginalSource) != null) OpenSelected();
        };
        _results.PreviewKeyDown += OnResultsKeyDown;
        _results.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (ResultContainer(e.OriginalSource) is not { DataContext: FileRow row } item) return;
            if (!item.IsSelected) _results.SelectedItem = row;
            item.Focus();
        };
        _results.ContextMenu = new ContextMenu();
        _results.ContextMenuOpening += (_, e) =>
        {
            var items = SelectedFiles();
            if (items.Count == 0 || (e.CursorLeft >= 0 && ResultContainer(e.OriginalSource) == null))
            {
                _results.ContextMenu.Items.Clear();
                if (_scopeMode.SelectedIndex == 1 && TreeSourceId != null && UnavailableScopeLabel == null)
                {
                    var scope = _scope;
                    AddFileAction(_results.ContextMenu, "新建文件夹…", () => _ = CreateSourceFolder(scope), gesture: "Ctrl+Shift+N");
                }
                else e.Handled = true;
                return;
            }
            PopulateFileMenu(_results.ContextMenu, items);
        };
        AttachResultPointer();
    }

    private void DragResultFiles(IReadOnlyList<FileItem> items)
    {
        var paths = items.Where(IsReadable).Select(item => item.FullPath).ToArray();
        if (paths.Length == 0) { _status.Text = "所选文件当前不可用。"; return; }
        if (paths.Length < items.Count) _status.Text = $"拖出 {paths.Length:N0} 项，另有 {items.Count - paths.Length:N0} 项不可用。";
        var data = FileDrop(paths);
        data.SetData(LocalDrag, (_main ?? this)._cutToken);
        var main = _main ?? this;
        var readable = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        main._activeLibraryDrag = items.Where(file => readable.Contains(file.FullPath)).ToArray();
        try { DragDrop.DoDragDrop(_results, data, DragDropEffects.Copy); }
        finally { main._activeLibraryDrag = null; }
    }

    private async void OnResultsKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.A)
        {
            SelectAllResults();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            OpenSelected();
            e.Handled = true;
        }
        else if (e.Key == Key.F2 && Keyboard.Modifiers == ModifierKeys.None && SelectedFiles() is [var file] &&
            file.Status is "Online" or "Partial")
        {
            e.Handled = true;
            await RenameSelected(file);
        }
        else if (e.Key == Key.C && Keyboard.Modifiers is ModifierKeys.Control or (ModifierKeys.Control | ModifierKeys.Shift))
        {
            e.Handled = true;
            var items = SelectedFiles();
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) CopyPaths(items);
            else await CopyFilesAsync(items);
        }
        else if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            await PreviewFocusedAsync();
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.T or Key.X or Key.V)
        {
            e.Handled = true;
            if (e.Key == Key.T) AddTagsWithSuggestions(SelectedFiles());
            else if (e.Key == Key.X) await CutSelection(SelectedFiles());
            else await PasteFiles();
        }
        else if (Keyboard.Modifiers == ModifierKeys.None && e.Key is Key.F or Key.B or Key.Delete)
        {
            if (e.Key == Key.Delete && IsEditingNavigationInput(e.OriginalSource as DependencyObject)) return;
            e.Handled = true;
            var files = SelectedFiles();
            if (files.Count == 0) return;
            if (e.Key == Key.F) SetFavorite(files, !files.All(f => f.Favorite));
            else if (e.Key == Key.B) AddToBasket(files);
            else await RecycleWithConfirmation(this, files, HasFullResultSelection);
        }
        else if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && _externalPreview.IsActive)
        {
            e.Handled = true;
            await _externalPreview.CloseAsync();
        }
    }

    private ListViewItem? ResultContainer(object source) => source is DependencyObject element
        ? ItemsControl.ContainerFromElement(_results, element) as ListViewItem : null;

    private IReadOnlyList<FileItem> SelectedFiles()
    {
        if (_results.SelectedItems.Count == 0) return [];
        if (_results.SelectedItems.Count == 1) return [((FileRow)_results.SelectedItems[0]!).Item];
        if (HasFullResultSelection) return _rows.Select(row => row.Item).ToArray();
        var selected = _results.SelectedItems.OfType<FileRow>().ToHashSet();
        return _rows.Where(selected.Contains).Select(row => row.Item).ToArray();
    }

    private void UpdateSelectionScope()
    {
        int selected = _results.SelectedItems.Count;
        _selectionScope.Text = selected == 0 ? "" : HasFullResultSelection
            ? $"已选全部 {selected:N0} 项" : $"已选 {selected:N0} 项";
    }

    private void SelectAllResults()
    {
        if (_presentedLocation?.Request != Request()) return;
        if (_rows.Count < _total)
        {
            if (_searchCancel is not { IsCancellationRequested: false }) return;
            _results.UnselectAll();
            _pendingHistoryRestore = null;
            _selectAllWhenReady = true;
            return;
        }
        _results.SelectAll();
    }

    private void ShowResultActions(FrameworkElement target)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = target,
            Placement = PlacementMode.Custom,
            MinWidth = 210,
            MaxWidth = 340,
            CustomPopupPlacementCallback = (popup, anchor, _) =>
            {
                double left = target.TranslatePoint(new Point(), _results).X;
                double x = left + popup.Width <= _results.ActualWidth
                    ? 0 : Math.Max(-left, anchor.Width - popup.Width);
                return
                [
                    new(new Point(x, anchor.Height + 2), PopupPrimaryAxis.None),
                    new(new Point(x, -popup.Height - 2), PopupPrimaryAxis.None)
                ];
            }
        };
        var items = SelectedFiles();
        if (items.Count > 0)
        {
            PopulateFileMenu(menu, items);
            menu.Items.Add(new Separator());
        }
        AddFileAction(menu, $"选择全部筛选结果（{_total:N0} 项）", SelectAllResults, _total > 0);
        AddFileAction(menu, "整理全部筛选音视频…", () => OpenPlaylistAsync(null), _total > 0);
        AddFileAction(menu, "AI 操作历史与撤销…", () => OpenAiWindow([], AiSuggestionMode.TagsAndGroup), icon: "ai");
        if (items.Count == 0) AddFileAction(menu, "粘贴到当前目录", () => _ = PasteFiles(), DestinationFor(_scope) is not null, "Ctrl+V");
        menu.IsOpen = true;
    }

    private void PopulateFileMenu(ContextMenu menu, IReadOnlyList<FileItem> items)
    {
        menu.Items.Clear();
        var single = items.Count == 1 ? items[0] : null;
        bool canOpen = single is { Status: "Online" or "Partial" };
        AddFileAction(menu, "打开", OpenSelected, canOpen, "Enter", "open");
        AddFileAction(menu, "打开方式…", () => ShowOpenWith(single!), canOpen);
        AddFileAction(menu, "在资源管理器中定位", LocateSelected, canOpen, icon: "locate");
        AddFileAction(menu, "属性", () => ShowFileProperties(single!), canOpen);
        AddFileAction(menu, "重命名…", () => _ = RenameSelected(single!), canOpen, "F2");
        menu.Items.Add(new Separator());
        AddFileAction(menu, "复制文件", () => _ = CopyFilesAsync(items), items.Any(f => f.Status is "Online" or "Partial"), "Ctrl+C", "copy");
        AddFileAction(menu, "复制完整路径", () => CopyPaths(items), true, "Ctrl+Shift+C");
        AddFileAction(menu, "移动到文件夹…", () => ChooseDestination(items, true), true, "Ctrl+X");
        AddFileAction(menu, "复制到文件夹…", () => ChooseDestination(items, false));
        AddFileAction(menu, "粘贴到当前目录", () => _ = PasteFiles(), DestinationFor(_scope) is not null, "Ctrl+V");
        AddFileAction(menu, "加入临时中转区", () => AddToBasket(items), true, "B");
        AddFileAction(menu, "移到回收站…", () => _ = RecycleWithConfirmation(this, items, HasFullResultSelection), true, "Del");
        menu.Items.Add(new Separator());
        AddFileAction(menu, "收藏", () => SetFavorite(items, true), items.Any(f => !f.Favorite), icon: "favorite");
        AddFileAction(menu, "取消收藏", () => SetFavorite(items, false), items.Any(f => f.Favorite));
        AddFileAction(menu, "添加标签…", () => AddTagsWithSuggestions(items), gesture: "Ctrl+T", icon: "tag");
        AddFileAction(menu, "移除标签…", () => AskTag(items, true), items.Any(f => !string.IsNullOrWhiteSpace(f.Tags)));
        AddGroupFileActions(menu, items);
        menu.Items.Add(new Separator());
        AddFileAction(menu, "整理所选音视频…", () => OpenPlaylistAsync(items), items.Any(f => f.Kind is "audio" or "video"));
        AddFileAction(menu, "加入音频待整理…", () => AddExistingAudio(items), items.Any(f => f.Kind == "audio"));
        AddFileAction(menu, "查找相似与连拍图片…", () => OpenSimilarWindow(items), items.Any(f => f.Kind == "image"));
        AddFileAction(menu, "识别所选文件中的人物/角色…", () => OpenPersonFiles(items), items.Any(f => f.Kind is "image" or "video"));
        AddFileAction(menu, "AI 批量建议标签与分类…", () => OpenAiWindow(items, AiSuggestionMode.TagsAndGroup), icon: "ai");
        AddFileAction(menu, "AI 批量重命名建议…", () => OpenAiWindow(items, AiSuggestionMode.Rename));
    }

    private static void AddFileAction(ContextMenu menu, string title, Action action, bool enabled = true, string gesture = "", string? icon = null)
    {
        var item = new MenuItem { Header = title, IsEnabled = enabled, InputGestureText = gesture };
        if (icon != null) item.Icon = icon == "ai" ? UiIcons.Badge(icon, 18) : UiIcons.View(icon, Muted, 15);
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private async void OpenPlaylistAsync(IReadOnlyList<FileItem>? selected)
    {
        try
        {
            var request = Request();
            var files = selected?.Where(file => file.Kind is "audio" or "video").ToArray()
                ?? await Task.Run(() => _store.GetAllResults(request, mediaOnly: true).ToArray());
            if (!IsLoaded) return;
            if (files.Length == 0) { _status.Text = "当前范围没有音视频。"; return; }
            var window = new PlaylistWindow(this, _store, files, selected == null ? "全部筛选结果" : "所选项目", message => _status.Text = message);
            window.ShowDialog();
        }
        catch (Exception ex) { Error(ex); }
    }

    private static bool IsReadable(FileItem file)
    {
        if (file.Status is not ("Online" or "Partial")) return false;
        try
        {
            SafePath.EnsureNoReparsePoints(file.FullPath);
            using var handle = File.OpenHandle(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return !handle.IsInvalid;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    internal static DataObject FileDrop(IEnumerable<string> paths)
    {
        var files = new StringCollection();
        files.AddRange(paths.ToArray());
        var data = new DataObject();
        data.SetFileDropList(files);
        data.SetData("Preferred DropEffect", new MemoryStream([1, 0, 0, 0]));
        return data;
    }

    private async Task CopyFilesAsync(IReadOnlyList<FileItem> items)
    {
        try
        {
            var paths = await Task.Run(() => items.Where(IsReadable).Select(file => file.FullPath).ToArray());
            if (paths.Length == 0) { _status.Text = "没有可复制的文件。"; return; }
            Clipboard.SetDataObject(FileDrop(paths), true);
            _status.Text = paths.Length == items.Count ? $"已复制 {paths.Length:N0} 项。"
                : $"已复制 {paths.Length:N0} 项，另有 {items.Count - paths.Length:N0} 项不可用。";
        }
        catch (Exception ex) { Error(ex); }
    }

    private void CopyPaths(IReadOnlyList<FileItem> items)
    {
        if (items.Count == 0) return;
        CopyText(string.Join(Environment.NewLine, items.Select(file => file.FullPath)), $"已复制 {items.Count:N0} 条路径。");
    }

    private void CopyText(string value, string status)
    {
        try { Clipboard.SetText(value); _status.Text = status; }
        catch (ExternalException ex) { Error(ex); }
    }

    private async void SetFavorite(IReadOnlyList<FileItem> items, bool favorite)
    {
        var toastGeneration = _privacyGeneration;
        try
        {
            await Task.Run(() => _store.SetFavorite(items.Select(f => f.FullPath), favorite));
            if (IsLoaded) await RefreshAfterFileEdit();
            ShowOperationToast(toastGeneration, favorite ? $"★ 已收藏 {items.Count:N0} 项" : $"已取消收藏 {items.Count:N0} 项");
        }
        catch (Exception ex) { Error(ex); }
    }

    private void AskTag(IReadOnlyList<FileItem> items, bool remove)
    {
        var tag = AskText(remove ? "移除标签" : "添加标签", $"标签（{items.Count:N0} 项）", "");
        if (tag != null) EditTag(items, tag, remove);
    }

    private async void EditTag(IReadOnlyList<FileItem> items, string tag, bool remove)
    {
        var toastGeneration = _privacyGeneration;
        try
        {
            await Task.Run(() => _store.EditTags(items.Select(f => f.FullPath), tag, remove));
            _commonTags = null;
            if (IsLoaded) await RefreshAfterFileEdit();
            ShowOperationToast(toastGeneration, remove ? "已移除标签" : "已添加标签");
        }
        catch (Exception ex) { Error(ex); }
    }

    private static DependencyObject? ParentOf(DependencyObject item) => item switch
    {
        Visual or System.Windows.Media.Media3D.Visual3D => VisualTreeHelper.GetParent(item),
        FrameworkContentElement content => content.Parent,
        _ => LogicalTreeHelper.GetParent(item)
    };

    private static string SizeLabel(decimal bytes) => bytes switch
    {
        < 1024 => $"{bytes:N0} B",
        < 1048576 => $"{bytes / 1024:0.#} KB",
        < 1073741824 => $"{bytes / 1048576:0.#} MB",
        _ => $"{bytes / 1073741824:0.#} GB"
    };

    private async Task ShowPreviewContentAsync(FileRow row, StackPanel panel, CancellationToken cancellationToken)
    {
        FilePreview preview;
        try
        {
            preview = row.Preview ?? await FilePreview.ReadAsync(row.Item, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            row.Preview = preview;
        }
        catch (OperationCanceledException) { return; }
        if (preview.PixelWidth is int width && preview.PixelHeight is int height)
            panel.Children.Add(Text($"{width:N0} × {height:N0} 像素", 12, Muted));
        if (preview.TextStatus != PreviewStatus.Unsupported)
        {
            var content = new StackPanel { Margin = new Thickness(0, 5, 0, 4) };
            if (preview.TextStatus == PreviewStatus.Ready)
            {
                content.Children.Add(PreviewTextBox(preview.Text ?? ""));
                if (preview.Truncated) content.Children.Add(Text("仅显示文件开头 16 KiB。", 12, Muted));
                if (!string.IsNullOrEmpty(preview.Text))
                    content.Children.Add(Button("复制预览", () => CopyText(preview.Text, "已复制文本预览。")));
            }
            else content.Children.Add(Text(preview.TextStatus == PreviewStatus.Unavailable ? "文件当前不可用。" : "无法识别文本编码。", 12, Muted));
            panel.Children.Add(new Expander { Header = "文本预览", Content = content, Margin = new Thickness(0, 9, 0, 0) });
        }
        if (preview.ParameterStatus != PreviewStatus.Unsupported)
        {
            var content = new StackPanel { Margin = new Thickness(0, 5, 0, 4) };
            if (preview.Parameters is { } parameters)
            {
                content.Children.Add(PreviewTextBox(parameters));
                content.Children.Add(Button("复制参数", () => CopyText(parameters, "已复制生成参数。")));
            }
            else content.Children.Add(Text(preview.ParameterStatus switch
            {
                PreviewStatus.Unavailable => "文件当前不可用。",
                PreviewStatus.Invalid => "无法读取生成参数。",
                _ => "没有识别到生成参数。"
            }, 12, Muted));
            panel.Children.Add(new Expander { Header = "生成参数", Content = content, Margin = new Thickness(0, 9, 0, 0) });
        }
    }

    private static TextBox PreviewTextBox(string value) => new()
    {
        Text = value,
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MaxHeight = 230,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Margin = new Thickness(0, 0, 0, 6)
    };

    private void ShowTags(FileItem file)
    {
        var label = Text("本地标签", 12, Muted);
        label.Margin = new Thickness(0, 12, 0, 4);
        _detailTags.Children.Add(label);
        var row = new WrapPanel();
        var current = LibraryStore.SplitTags(file.Tags);
        foreach (var tag in current)
        {
            var chip = Button(tag, () =>
            {
                _query.Text = "\"" + tag.Replace("\"", "") + "\"";
                _query.Focus();
            }, icon: "tag");
            var menu = new ContextMenu();
            Menu(menu, "移除此标签", () => EditTag([file], tag, true));
            chip.ContextMenu = menu;
            chip.ToolTip = "查找此标签。右键可移除。";
            Add(row, chip);
        }
        Add(row, Button("添加标签…", () => AddTagsWithSuggestions([file]), icon: "tag"));
        _detailTags.Children.Add(row);
        _commonTags ??= _store.GetCommonTags(privacyMode: _privacyMode);
        var suggestions = _commonTags.Except(current, StringComparer.OrdinalIgnoreCase).Take(5).ToArray();
        if (suggestions.Length == 0) return;
        _detailTags.Children.Add(Text("常用标签", 12, Muted));
        var common = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
        foreach (var tag in suggestions)
            Add(common, Button(tag, () => EditTag([file], tag, false)));
        _detailTags.Children.Add(common);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject element)
    {
        if (element is ScrollViewer scroll) return scroll;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(element, i)) is { } child) return child;
        return null;
    }

    private static (string?, string?, string?, string?, string?) ScopeKey(Scope scope) => (scope.NodeId, scope.SourceId, scope.Folder, scope.Saved?.Id, scope.GroupId);

    private static bool IsParentFolder(Scope candidate, Scope target) =>
        target.Folder != null && target.SourceId == candidate.SourceId && candidate.Saved == null &&
        (candidate.Folder == null || target.Folder.StartsWith(candidate.Folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<TreeViewItem> EnumerateTree(ItemCollection items)
    {
        foreach (var item in items.OfType<TreeViewItem>())
        {
            yield return item;
            foreach (var child in EnumerateTree(item.Items)) yield return child;
        }
    }

    private static StackPanel TreeLabel(string icon, string label)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
        var glyph = UiIcons.View(icon, Muted);
        glyph.Margin = new Thickness(0, 0, 5, 0);
        panel.Children.Add(glyph);
        panel.Children.Add(Text(label));
        return panel;
    }

    private void AddFolderPlaceholder(TreeViewItem item, SourceRoot source, string? folder)
    {
        var placeholder = new TreeViewItem { IsEnabled = false };
        item.Items.Add(placeholder);
        item.Expanded += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, item) || !item.Items.Contains(placeholder)) return;
            item.Items.Remove(placeholder);
            foreach (var child in _store.GetSourceFolders(source.Id, folder, _privacyMode, _preferences.HideDotfiles))
            {
                var scope = new Scope(child.Name, null, source.Id, child.RelativePath);
                var node = Tree(TreeLabel("folder", child.Name), scope, child);
                item.Items.Add(node);
                if (child.HasChildren) AddFolderPlaceholder(node, source, child.RelativePath);
            }
        };
    }

    private static LibraryNode? DropCategory(object source)
    {
        for (var item = source as DependencyObject; item != null; item = ParentOf(item))
            if (item is TreeViewItem tree) return (tree.Tag as TreeTag)?.Model as LibraryNode;
        return null;
    }

    private void OnTreeDragOver(object sender, DragEventArgs e)
    {
        if (LocalDragFiles(e) != null && DropFolder(e.OriginalSource) is not null)
            e.Effects = e.AllowedEffects & DragDropEffects.Copy;
        else
            e.Effects = DropCategory(e.OriginalSource) != null && e.Data.GetDataPresent(DataFormats.FileDrop)
                ? e.AllowedEffects & DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private IReadOnlyList<FileItem>? LocalDragFiles(DragEventArgs e)
    {
        var main = _main ?? this;
        return main._activeLibraryDrag is { } files && e.Data.GetData(LocalDrag) is string token && token == main._cutToken
            ? files : null;
    }

    private void OnTreeDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (LocalDragFiles(e) is { } files && DropFolder(e.OriginalSource) is { } target)
        {
            bool move = !e.KeyStates.HasFlag(DragDropKeyStates.ControlKey);
            e.Effects = e.AllowedEffects & DragDropEffects.Copy;
            if (e.Effects != DragDropEffects.None) _ = TransferSelected(files, move, target);
            return;
        }
        if (DropCategory(e.OriginalSource) is not { } node || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        if (paths is [var path] && Directory.Exists(path))
        {
            AddSource(node.Id, droppedPath: path);
            e.Effects = e.AllowedEffects & DragDropEffects.Copy;
        }
        else _status.Text = "请一次拖入一个文件夹。";
    }

    private async Task PreviewFocusedAsync()
    {
        var row = ResultContainer(Keyboard.FocusedElement)?.DataContext as FileRow ?? _results.SelectedItem as FileRow;
        if (row == null || row.Item.Status is not ("Online" or "Partial")) return;
        if (await _externalPreview.ToggleAsync(row.Item)) return;
        SetInspectorVisible(true, false);
        ShowDetails();
    }

    private async void LocateSelected()
    {
        if (SelectedFiles() is not [var file]) return;
        try
        {
            await Task.Run(() =>
            {
                if (!IsReadable(file)) throw new FileNotFoundException("文件当前不可用，请检查来源磁盘。", file.FullPath);
                int initialized = CoInitializeEx(0, 0);
                Marshal.ThrowExceptionForHR(initialized);
                try
                {
                    Marshal.ThrowExceptionForHR(SHParseDisplayName(file.FullPath, 0, out var item, 0, 0));
                    try { Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(item, 0, 0, 0)); }
                    finally { Marshal.FreeCoTaskMem(item); }
                }
                finally { CoUninitialize(); }
            });
        }
        catch (Exception ex) { Error(ex); }
    }

    private void ShowOpenWith(FileItem file)
    {
        try
        {
            if (!IsReadable(file)) throw new IOException("文件当前不可用。");
            var info = new OpenAsInfo { File = file.FullPath, Flags = 4 };
            int result = SHOpenWithDialog(new WindowInteropHelper(this).Handle, in info);
            if (result < 0 && result != unchecked((int)0x800704C7)) Marshal.ThrowExceptionForHR(result);
        }
        catch (Exception ex) { Error(ex); }
    }

    private void ShowFileProperties(FileItem file)
    {
        try
        {
            if (!IsReadable(file)) throw new IOException("文件当前不可用。");
            if (!SHObjectProperties(new WindowInteropHelper(this).Handle, 2, file.FullPath, null))
                throw new IOException("Windows 无法显示此文件的属性。");
        }
        catch (Exception ex) { Error(ex); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenAsInfo
    {
        public string File;
        public string? Class;
        public int Flags;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenWithDialog(nint owner, in OpenAsInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHObjectProperties(nint owner, int type, string path, string? page);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint apartment);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string path, nint bindContext, out nint item, uint attributes, nint resultAttributes);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(nint item, uint count, nint items, uint flags);
}
