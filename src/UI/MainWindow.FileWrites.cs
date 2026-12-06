using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using FileLibrary.Core;

namespace FileLibrary.UI;

public sealed partial class MainWindow
{
    private readonly List<FileItem> _dropBasket = [];
    private bool _recycleInProgress;
    private readonly TextBlock _basketLabel = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    private FrameworkElement? _dropBasketBar;
    private IReadOnlyList<FileWriteItem>? _cutFiles;
    private IReadOnlyList<FileItem>? _activeLibraryDrag;
    private const string LocalDrag = "AggregateFileLibrary.Selection";
    private const string LocalCut = "AggregateFileLibrary.Cut";

    private async Task RenameSelected(FileItem file)
    {
        try
        {
            var item = (await Task.Run(() => _store.PrepareRecycleBatch([file]))).Single();
            if (!IsLoaded || AskRename(file, item.Sources) is not { } rename) return;
            var result = await _store.RenameFileAsync(item, rename.Name, rename.ApprovedSources);
            if (result is { Status: FileWriteStatus.Succeeded, NewPath: { } newPath })
            {
                var main = _main ?? this;
                foreach (var window in main._secondaryWindows.Prepend(main)) window.TrackRenamedFile(file.FullPath, newPath);
                await RefreshAfterFileEdit();
                _status.Text = $"已重命名为 {Path.GetFileName(newPath)}";
            }
            else
            {
                if (result.Status == FileWriteStatus.Unconfirmed) await RefreshAfterFileEdit();
                ShowWriteResults(this, [result], "已重命名");
            }
        }
        catch (Exception ex) { if (IsLoaded) Error(ex); }
        finally { RestoreResultFocus(); }
    }

    private void RestoreResultFocus()
    {
        if (IsLoaded && IsActive && !_results.IsKeyboardFocusWithin &&
            !IsEditingNavigationInput(Keyboard.FocusedElement as DependencyObject) && !_tree.IsKeyboardFocusWithin)
            _results.Focus();
    }

    private (string Name, string[] ApprovedSources)? AskRename(FileItem file, IReadOnlyList<FileWriteSource> sources)
    {
        var window = FormDialog("重命名文件", 460);
        var panel = new StackPanel();
        panel.Children.Add(FormLabel("文件名"));
        var input = new TextBox { Text = file.Name, Margin = new Thickness(0, 8, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(input, "文件名");
        panel.Children.Add(input);
        if (sources.Any(source => source.IsFolderSync))
        {
            var note = FormLabel("此来源由 FolderSync 同步，文件名变更可能同步到其他设备。", 12);
            note.Margin = new Thickness(0, 10, 0, 0);
            panel.Children.Add(note);
        }
        var pending = sources.Where(source => !source.AllowRecycle).ToArray();
        var grant = new CheckBox
        {
            Content = FormLabel("同时允许以下来源进行文件写入与重命名：" + string.Join("、", pending.Select(source => source.Name))),
            Margin = new Thickness(0, 10, 0, 0)
        };
        if (pending.Length > 0) panel.Children.Add(grant);
        var ok = FormContent(window, panel, "确定");
        void Validate() => ok.IsEnabled = !string.IsNullOrWhiteSpace(input.Text) && input.Text != file.Name &&
            (pending.Length == 0 || grant.IsChecked == true);
        input.TextChanged += (_, _) => Validate();
        grant.Checked += (_, _) => Validate();
        grant.Unchecked += (_, _) => Validate();
        Validate();
        window.Loaded += (_, _) =>
        {
            if (ShowActivated) input.Focus();
            var stemLength = Path.GetFileNameWithoutExtension(file.Name).Length;
            input.Select(0, stemLength > 0 ? stemLength : file.Name.Length);
        };
        if (window.ShowDialog() != true) return null;
        if (!string.Equals(Path.GetExtension(input.Text), Path.GetExtension(file.Name), StringComparison.OrdinalIgnoreCase) &&
            MessageBox.Show(this, "扩展名已更改，文件可能需要用其他程序打开。仍要重命名吗？", "确认更改扩展名",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return null;
        return (input.Text, pending.Select(source => source.Id).ToArray());
    }

    private FrameworkElement BuildDropBasket()
    {
        var row = new WrapPanel { Margin = new Thickness(10, 4, 10, 4) };
        row.Children.Add(_basketLabel);
        foreach (var action in new[]
        {
            Button("移动到当前目录", () => _ = TransferSelected(_dropBasket.ToArray(), true, DestinationFor(_scope), true)),
            Button("复制到当前目录", () => _ = TransferSelected(_dropBasket.ToArray(), false, DestinationFor(_scope), true)),
            Button("加入分组…", () => _ = AddBasketToGroup()),
            Button("AI 批量贴标…", () => OpenAiWindow(_dropBasket.ToArray(), AiSuggestionMode.TagsAndGroup)),
            Button("移到回收站…", () => _ = RecycleWithConfirmation(this, _dropBasket.ToArray(), false)),
            Button("清空", () => { _dropBasket.Clear(); UpdateDropBasket(); })
        })
        {
            action.Margin = UiTheme.ToolbarItemMargin;
            row.Children.Add(action);
        }
        _dropBasketBar = Pane(row, new Thickness(0), new Thickness(0, 1, 0, 0));
        _dropBasketBar.Visibility = Visibility.Collapsed;
        return _dropBasketBar;
    }

    private void AddToBasket(IReadOnlyList<FileItem> files)
    {
        var known = _dropBasket.Select(f => f.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _dropBasket.AddRange(files.Where(file => known.Add(file.FullPath)));
        UpdateDropBasket();
    }

    private void UpdateDropBasket()
    {
        _basketLabel.Text = $"临时中转区（已暂存 {_dropBasket.Count:N0} 项）";
        if (_dropBasketBar is not null) _dropBasketBar.Visibility = _dropBasket.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ConsumeBasket(IEnumerable<string> paths)
    {
        var done = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _dropBasket.RemoveAll(f => done.Contains(f.FullPath));
        UpdateDropBasket();
    }

    private async Task AddBasketToGroup()
    {
        var groups = _store.GetFileGroups(_privacyMode);
        if (groups.Count == 0) { _status.Text = "请先在左侧新建分组。"; return; }
        string? choice = AskChoice("将暂存文件加入分组", groups.Select(g => g.Name).ToArray());
        if (choice is null) return;
        var files = _dropBasket.Select(f => f.FullPath).ToArray();
        var id = groups.Single(g => g.Name == choice).Id;
        var toastGeneration = _privacyGeneration;
        int added = 0;
        if (await MutateOrganizationAsync(() => added = _store.AddToFileGroup(id, files), $"已整理 {files.Length:N0} 个暂存文件。"))
        {
            ConsumeBasket(files);
            if (added > 0) ShowOperationToast(toastGeneration, $"已加入分组 · {added:N0} 项");
        }
    }

    private async Task<IReadOnlyList<FileWriteResult>?> RecycleWithConfirmation(Window owner, IReadOnlyList<FileItem> files, bool allResults)
    {
        if (files.Count == 0 || _recycleInProgress) return null;
        _recycleInProgress = true;
        var toastGeneration = _privacyGeneration;
        const string checking = "正在核对所选文件…";
        var previousStatus = _status.Text;
        _status.Text = checking;
        try
        {
            var items = await Task.Run(() => _store.PrepareRecycleBatch(files));
            if (_status.Text == checking) _status.Text = previousStatus;
            if (!owner.IsLoaded) return null;
            var sources = items.SelectMany(i => i.Sources).DistinctBy(s => s.Id).ToArray();
            var pending = sources.Where(s => !s.AllowRecycle).ToArray();
            var dialog = FormDialog("移到回收站", 580);
            dialog.Owner = owner;
            var body = new StackPanel();
            body.Children.Add(FormLabel($"已选{(allResults ? "全部" : "")} {files.Count:N0} 项，共 {items.Count:N0} 个文件", 15));
            var list = new TextBlock { Text = string.Join("\n", items.Take(8).Select(i => Path.GetFileName(i.File.Path))) +
                (items.Count > 8 ? $"\n另有 {items.Count - 8:N0} 个文件" : ""), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
            body.Children.Add(list);
            body.Children.Add(FormLabel("关联来源　" + string.Join("、", sources.Select(s => s.Name)), 12, true));
            if (sources.Any(s => s.IsFolderSync)) body.Children.Add(FormLabel("部分来源由 FolderSync 同步，删除可能同步到其他设备。", 12));
            var grant = new CheckBox { Content = FormLabel("同时允许以下来源移到回收站与写入\n" +
                string.Join("、", pending.Select(s => s.Name))), Margin = new Thickness(0, 10, 0, 0) };
            if (pending.Length > 0) body.Children.Add(grant);
            var submit = FormContent(dialog, body, "移到回收站");
            submit.IsEnabled = pending.Length == 0;
            submit.IsDefault = true;
            grant.Checked += (_, _) => submit.IsEnabled = true;
            grant.Unchecked += (_, _) => submit.IsEnabled = false;
            dialog.Loaded += (_, _) =>
            {
                if (ShowActivated) (pending.Length == 0 ? (Control)submit : grant).Focus();
            };
            if (dialog.ShowDialog() != true) return null;
            var results = await _store.RecycleFilesAsync(items, grant.IsChecked == true ? pending.Select(s => s.Id).ToArray() : null);
            ConsumeBasket(results.Where(r => r.Status == FileWriteStatus.Succeeded).Select(r => r.Path));
            await RefreshAfterFileEdit();
            ShowWriteResults(owner, results, "已移到回收站");
            int recycled = results.Count(result => result.Status == FileWriteStatus.Succeeded);
            if (recycled > 0) ShowOperationToast(toastGeneration, $"已移至回收站 · {recycled:N0} 项");
            return results;
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, ex.Message, "移到回收站未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        finally
        {
            _recycleInProgress = false;
            if (_status.Text == checking) _status.Text = previousStatus;
            if (ReferenceEquals(owner, this)) RestoreResultFocus();
        }
    }

    private void ShowWriteResults(Window owner, IReadOnlyList<FileWriteResult> results, string success)
    {
        int ok = results.Count(r => r.Status == FileWriteStatus.Succeeded);
        int pending = results.Count(r => r.Status == FileWriteStatus.Unconfirmed);
        var failures = results.Where(r => r.Status != FileWriteStatus.Succeeded).ToArray();
        _status.Text = $"{success} {ok:N0} 项，跳过 {failures.Length - pending:N0} 项，待核对 {pending:N0} 项。";
        if (failures.Length == 0 || !owner.IsLoaded) return;
        var summary = string.Join("\n", failures.Take(10).Select(r => $"{Path.GetFileName(r.Path)}　{r.Message}" +
            (r.NewPath is null ? "" : $"　{r.NewPath}")));
        if (failures.Length > 10) summary += $"\n另有 {failures.Length - 10:N0} 项。";
        MessageBox.Show(owner, _status.Text + "\n\n" + summary, "文件操作结果", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private string? DestinationFor(Scope scope)
    {
        if (scope.SourceId is null || scope.Saved is not null) return null;
        var root = _store.GetSources().FirstOrDefault(s => s.Id == scope.SourceId)?.RootPath;
        return root is null || scope.Folder is null ? root : Path.Combine(root, scope.Folder);
    }

    private async Task TransferSelected(IReadOnlyList<FileItem> files, bool move, string? destination, bool fromBasket = false)
    {
        if (destination is null) { _status.Text = "请先在左侧选择目标来源文件夹。"; return; }
        if (files.Count == 0) return;
        try
        {
            var items = await Task.Run(() => _store.PrepareRecycleBatch(files));
            await TransferPrepared(items, destination, move, fromBasket);
        }
        catch (Exception ex) { Error(ex); }
    }

    private async Task TransferPrepared(IReadOnlyList<FileWriteItem> items, string destination, bool move, bool fromBasket = false)
    {
        bool linked = move && items.Any(i => i.Sources.Any(s => s.IsFolderSync));
        if (MessageBox.Show(this, $"{(move ? "移动" : "复制")} {items.Count:N0} 个文件到此文件夹？\n{destination}" +
            (linked ? "\nFolderSync 可能将文件位置变化同步到其他设备。" : ""),
            move ? "移动文件" : "复制文件", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var results = await _store.MoveOrCopyFilesAsync(items, destination, move);
        var done = results.Where(r => r.Status == FileWriteStatus.Succeeded).Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (fromBasket || move) ConsumeBasket(done);
        if (move && (_main ?? this)._cutFiles is { } cut)
            (_main ?? this)._cutFiles = cut.Where(i => !done.Contains(i.File.Path)).ToArray();
        await RefreshAfterFileEdit();
        ShowWriteResults(this, results, move ? "已移动" : "已复制");
    }

    private void ChooseDestination(IReadOnlyList<FileItem> files, bool move)
    {
        var picker = new OpenFolderDialog { Title = move ? "移动到文件夹" : "复制到文件夹" };
        if (DestinationFor(_scope) is { } folder && Directory.Exists(folder)) picker.InitialDirectory = folder;
        if (picker.ShowDialog(this) == true) _ = TransferSelected(files, move, picker.FolderName);
    }

    private async Task CutSelection(IReadOnlyList<FileItem> files)
    {
        if (files.Count == 0) return;
        try
        {
            var items = await Task.Run(() => _store.PrepareRecycleBatch(files));
            var data = new DataObject();
            data.SetText("");
            data.SetData(LocalCut, (_main ?? this)._cutToken);
            Clipboard.SetDataObject(data);
            (_main ?? this)._cutFiles = items;
            _status.Text = $"已剪切标记 {items.Count:N0} 项，选择目标目录后粘贴。";
        }
        catch (Exception ex) { Error(ex); }
    }

    private readonly string _cutToken = Guid.NewGuid().ToString("N");

    private async Task PasteFiles()
    {
        var destination = DestinationFor(_scope);
        if (destination is null) { _status.Text = "请先在左侧选择目标来源文件夹。"; return; }
        var root = _main ?? this;
        try
        {
            if (Clipboard.GetData(LocalCut) is string token && token == root._cutToken && root._cutFiles is { Count: > 0 } cut)
                await TransferPrepared(cut, destination, true);
            else if (Clipboard.ContainsFileDropList())
            {
                var paths = Clipboard.GetFileDropList().Cast<string>().ToArray();
                var items = await Task.Run(() => _store.PrepareExternalFiles(paths));
                await TransferPrepared(items, destination, false);
            }
            else _status.Text = "剪贴板中没有文件。";
        }
        catch (Exception ex) { Error(ex); }
    }

    private string? AskTagWithSuggestions(int count)
    {
        var window = FormDialog("添加标签", 540);
        var body = new StackPanel();
        body.Children.Add(FormLabel($"{count:N0} 个文件。多个标签用逗号分隔。"));
        var field = new ComboBox { IsEditable = true, IsTextSearchEnabled = false, StaysOpenOnEdit = true, Margin = new Thickness(0, 7, 0, 8) };
        System.Windows.Automation.AutomationProperties.SetName(field, "标签");
        FormatSingleLine(field);
        body.Children.Add(field);
        var words = _store.GetCommonTags(24, _privacyMode).Concat(new AiVocabularyStore(_store.DataDirectory).Load().Dimensions.SelectMany(d => d.Terms))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var common = new WrapPanel();
        foreach (string word in words.Take(36))
        {
            var chip = Button(word, () =>
            {
                var tags = LibraryStore.SplitTags(field.Text).ToList();
                int index = tags.FindIndex(t => string.Equals(t, word, StringComparison.OrdinalIgnoreCase));
                if (index < 0) tags.Add(word);
                else tags.RemoveAt(index);
                field.Text = string.Join(", ", tags);
                field.IsDropDownOpen = false;
            });
            chip.Margin = new Thickness(0, 0, 5, 5);
            common.Children.Add(chip);
        }
        body.Children.Add(common);
        var ok = FormContent(window, body, "添加标签");
        ok.IsEnabled = false;
        window.Loaded += (_, _) =>
        {
            if (field.Template.FindName("PART_EditableTextBox", field) is not TextBox text) return;
            bool picking = false;
            string prefix = "";
            text.TextChanged += (_, _) =>
            {
                ok.IsEnabled = LibraryStore.SplitTags(text.Text).Count > 0;
                if (picking || field.SelectedItem is not null) return;
                int split = text.Text.LastIndexOfAny([',', '，', ';', '；']);
                prefix = text.Text[..(split + 1)];
                var tail = text.Text[(split + 1)..].Trim();
                var matches = tail.Length == 0 ? [] : words.Where(s => s.Contains(tail, StringComparison.CurrentCultureIgnoreCase)).Take(8).ToArray();
                field.ItemsSource = matches;
                field.IsDropDownOpen = matches.Length > 0 && text.IsKeyboardFocusWithin;
            };
            field.SelectionChanged += (_, _) =>
            {
                if (field.SelectedItem is not string value) return;
                picking = true;
                field.SelectedItem = null;
                field.Text = prefix.Length > 0 ? prefix + " " + value : value;
                text.CaretIndex = field.Text.Length;
                field.IsDropDownOpen = false;
                picking = false;
            };
            if (ShowActivated) text.Focus();
        };
        return window.ShowDialog() == true ? field.Text.Trim() : null;
    }

    private async void AddTagsWithSuggestions(IReadOnlyList<FileItem> files)
    {
        if (files.Count == 0) return;
        var toastGeneration = _privacyGeneration;
        try
        {
            var result = AskTagWithSuggestions(files.Count);
            if (result is null) return;
            using var cancel = new CancellationTokenSource();
            var progress = FormDialog("添加标签", 380);
            var text = FormLabel($"正在处理 {files.Count:N0} 个文件…");
            var cancelButton = Button("取消", cancel.Cancel);
            cancelButton.Margin = new Thickness(0, 14, 0, 0);
            cancelButton.HorizontalAlignment = HorizontalAlignment.Right;
            var body = new StackPanel { Margin = new Thickness(18), Children = { text, cancelButton } };
            progress.Content = body;
            progress.Closing += (_, _) => cancel.Cancel();
            progress.Show();
            try { await _store.AddBatchTagsAsync(files.Select(f => f.FullPath), LibraryStore.SplitTags(result), cancel.Token); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { _status.Text = "已取消添加标签。"; return; }
            finally { if (progress.IsLoaded) progress.Close(); }
            _commonTags = null;
            await RefreshAfterFileEdit();
            _status.Text = $"已为 {files.Count:N0} 项添加标签。";
            ShowOperationToast(toastGeneration, $"已添加标签 · {files.Count:N0} 项");
        }
        catch (Exception ex) { Error(ex); }
    }

    private async Task FolderAction(Scope scope, string? kind, Action<IReadOnlyList<FileItem>> action)
    {
        bool privacyMode = _privacyMode;
        long revision = _store.PrivacyRevision;
        long generation = _privacyGeneration;
        try
        {
            var files = await Task.Run(() => _store.GetAllResults(new SearchRequest(SourceId: scope.SourceId,
                FolderRelativePath: scope.Folder, Kind: kind, OnlineOnly: true, PrivacyMode: privacyMode)));
            if (!IsLoaded || privacyMode != _privacyMode || revision != _store.PrivacyRevision || generation != _privacyGeneration) return;
            if (files.Count == 0) { _status.Text = "当前文件夹没有符合条件的文件。"; return; }
            action(files);
        }
        catch (Exception ex) { Error(ex); }
    }

    private void OpenSimilarWindow(IReadOnlyList<FileItem> files)
    {
        var images = files.Where(f => f.Kind == "image").ToArray();
        if (images.Length == 0) { _status.Text = "请选择图片。"; return; }
        new SimilarImageWindow(this, images, _thumbs, RecycleWithConfirmation) { ShowActivated = ShowActivated }.ShowDialog();
    }

    private async void OpenAiWindow(IReadOnlyList<FileItem> files, AiSuggestionMode mode)
    {
        var dialog = new AiAssistantWindow(this, _store, _thumbs, _preferences.AiConnection, files, mode, privacyMode: _privacyMode) { ShowActivated = ShowActivated };
        dialog.ShowDialog();
        _commonTags = null;
        await RefreshAfterFileEdit();
    }

    private void AddFolderCommands(ContextMenu menu, Scope scope)
    {
        Menu(menu, "在新窗口中打开", () => OpenSecondaryWindow(scope));
        if (scope.Folder is not null)
            Menu(menu, "从索引排除…", () => _ = ExcludeFolderFromIndexAsync(scope));
        AddFileAction(menu, "新建文件夹…", () => _ = CreateSourceFolder(scope), gesture: "Ctrl+Shift+N");
        Menu(menu, "识别此文件夹中的人物/角色…", () => OpenPersonFolder(scope));
        Menu(menu, "清除此文件夹的人物/角色识别记录", () => _ = ClearPersonFolder(scope));
        Menu(menu, "为此文件夹下所有文件添加标签…", () => _ = FolderAction(scope, null, AddTagsWithSuggestions));
        Menu(menu, "查找相似与连拍图片…", () => _ = FolderAction(scope, "image", OpenSimilarWindow));
        Menu(menu, "AI 批量建议标签与分类…", () => _ = FolderAction(scope, null, files => OpenAiWindow(files, AiSuggestionMode.TagsAndGroup)));
        Menu(menu, "AI 批量重命名建议…", () => _ = FolderAction(scope, null, files => OpenAiWindow(files, AiSuggestionMode.Rename)));
    }

    private string? DropFolder(object source)
    {
        for (var visual = source as DependencyObject; visual is not null; visual = ParentOf(visual))
            if (visual is TreeViewItem tree)
                return tree.Tag is TreeTag { Scope: { } scope, Model: SourceRoot or SourceFolder } ? DestinationFor(scope) : null;
        return null;
    }
}
