using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using FileLibrary.Core;

namespace FileLibrary.UI;

public sealed partial class MainWindow
{
    private const string ExclusionHint = "此目录及其子目录会从资料库的所有覆盖来源中排除。文件保留在磁盘。";

    private async Task ExcludeFolderFromIndexAsync(Scope scope)
    {
        if (scope.Folder is not { } folder || scope.SourceId is not { } sourceId ||
            _navigationSources.FirstOrDefault(source => source.Id == sourceId) is not { } source) return;

        var dialog = FormDialog("从索引排除", 480);
        var body = new StackPanel();
        body.Children.Add(FormLabel(Path.Combine(source.RootPath, folder)));
        var message = FormLabel(ExclusionHint, muted: true);
        message.Margin = new Thickness(0, 8, 0, 0);
        body.Children.Add(message);
        FormContent(dialog, body, "从索引排除");
        if (dialog.ShowDialog() != true) return;
        var toastGeneration = _privacyGeneration;
        try
        {
            var removed = await AddIndexExclusionAsync(sourceId, folder, CancellationToken.None);
            if (IsLoaded) _status.Text = $"目录已从索引排除 · 移除 {removed:N0} 条索引关联。文件保留在磁盘。";
            ShowOperationToast(toastGeneration, "目录已从索引排除");
        }
        catch (Exception ex) { if (IsLoaded) Error(ex); }
    }

    private async Task<int> AddIndexExclusionAsync(string sourceId, string folder, CancellationToken token)
    {
        var removed = await Task.Run(() => _store.AddIndexExclusion(sourceId, folder, token), token);
        await RefreshIndexRuleViewsAsync(hiding: true);
        return removed;
    }

    private async Task RefreshIndexRuleViewsAsync(bool hiding)
    {
        var main = _main ?? this;
        if (hiding) _thumbs.PurgeMemory();
        var sources = _store.GetSources().ToDictionary(source => source.Id);
        bool Excluded(Scope scope) => scope.SourceId is { } id && sources.TryGetValue(id, out var source) &&
            _store.IsIndexPathExcluded(scope.Folder is { } folder ? Path.Combine(source.RootPath, folder) : source.RootPath);

        foreach (var window in main._secondaryWindows.Prepend(main).ToArray())
        {
            window._searchCancel?.Cancel();
            window._detailCancel?.Cancel();
            if (hiding)
            {
                if (window._dropBasket.RemoveAll(file => _store.IsIndexPathExcluded(file.FullPath)) > 0)
                    window.UpdateDropBasket();
                if (window._cutFiles is { } cut)
                    window._cutFiles = cut.Where(item => !_store.IsIndexPathExcluded(item.File.Path)).ToArray();
                if (window._activeLibraryDrag is { } drag)
                    window._activeLibraryDrag = drag.Where(file => !_store.IsIndexPathExcluded(file.FullPath)).ToArray();
            }
            window.CloseTileHoverPreview();
            window.ClearSubfolderCards();
            window._backHistory.RemoveAll(location => Excluded(location.Scope));
            window._forwardHistory.RemoveAll(location => Excluded(location.Scope));
            if (window._pendingHistoryRestore is { } history && Excluded(history.Scope)) window._pendingHistoryRestore = null;
            window.UpdateHistoryButtons();
            if (window._scope.Folder is not null && Excluded(window._scope) &&
                window._scope.SourceId is { } id && sources.TryGetValue(id, out var source))
                window._scope = new(source.Name, null, source.Id, null);
        }
        await RefreshAfterFileEdit(preserveStatus: true);
    }

    private void ShowIndexExclusions(SourceRoot source)
    {
        var dialog = FormDialog("索引排除项", 560);
        var body = new StackPanel();
        body.Children.Add(FormLabel(source.RootPath));
        var hint = FormLabel(ExclusionHint, muted: true);
        hint.Margin = new Thickness(0, 6, 0, 12);
        body.Children.Add(hint);
        body.Children.Add(FormLabel("目录路径（相对于此来源或完整路径）"));
        var input = new TextBox { ToolTip = "例如 IgnoredSubfolder", MaxLength = 32760 };
        UiTheme.FormatControl(input);
        System.Windows.Automation.AutomationProperties.SetName(input, "要排除的目录路径");
        var inputRow = new Grid { Margin = new Thickness(0, 4, 0, 10) };
        inputRow.ColumnDefinitions.Add(new ColumnDefinition());
        inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputRow.Children.Add(input);
        var add = Button("从索引排除");
        add.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(add, 1);
        inputRow.Children.Add(add);
        body.Children.Add(inputRow);

        var pathText = new FrameworkElementFactory(typeof(TextBlock));
        pathText.SetBinding(TextBlock.TextProperty, new Binding());
        pathText.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        var rules = new ListBox { MinHeight = 68, MaxHeight = 164, Margin = new Thickness(0, 4, 0, 8),
            Background = Surface, Foreground = Ink, BorderBrush = UiTheme.Border, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = new DataTemplate { VisualTree = pathText } };
        System.Windows.Automation.AutomationProperties.SetName(rules, "排除目录列表");
        ScrollViewer.SetHorizontalScrollBarVisibility(rules, ScrollBarVisibility.Disabled);
        body.Children.Add(rules);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        var restore = Button("恢复并局部扫描");
        var stop = Button("取消扫描");
        actions.Children.Add(restore);
        actions.Children.Add(stop);
        body.Children.Add(actions);
        var status = FormLabel("", muted: true);
        body.Children.Add(status);
        FormContent(dialog, body, "关闭", showCancel: false);
        CancellationTokenSource? operation = null;
        bool closed = false, restoring = false;
        void Available()
        {
            if (closed) return;
            bool busy = operation is not null;
            input.IsEnabled = rules.IsEnabled = !busy;
            add.IsEnabled = !busy && !string.IsNullOrWhiteSpace(input.Text);
            restore.IsEnabled = !busy && rules.SelectedItem is string;
            stop.IsEnabled = busy && restoring;
        }
        void Reload()
        {
            if (closed) return;
            var selected = rules.SelectedItem;
            rules.ItemsSource = _store.GetIndexExclusions(source.Id);
            rules.SelectedItem = selected;
            if (rules.SelectedIndex < 0 && rules.Items.Count > 0) rules.SelectedIndex = 0;
            Available();
        }
        input.TextChanged += (_, _) => Available();
        rules.SelectionChanged += (_, _) => Available();
        dialog.Closed += (_, _) => { closed = true; operation?.Cancel(); };
        stop.Click += (_, _) => operation?.Cancel();
        add.Click += async (_, _) =>
        {
            if (operation is not null || string.IsNullOrWhiteSpace(input.Text)) return;
            using var work = new CancellationTokenSource();
            operation = work;
            Available();
            status.Text = "正在应用排除规则…";
            var toastGeneration = _privacyGeneration;
            try
            {
                var removed = await AddIndexExclusionAsync(source.Id, input.Text, work.Token);
                if (closed) return;
                input.Clear();
                Reload();
                status.Text = $"已保存排除规则 · 移除 {removed:N0} 条索引关联。";
                ShowOperationToast(toastGeneration, "目录已从索引排除");
            }
            catch (OperationCanceledException) { if (!closed) status.Text = "已取消排除。"; }
            catch (Exception ex) { if (!closed) status.Text = ex.Message; }
            finally { operation = null; Available(); }
        };
        restore.Click += async (_, _) =>
        {
            if (operation is not null || rules.SelectedItem is not string path) return;
            using var work = new CancellationTokenSource();
            operation = work;
            restoring = true;
            var privacyMode = _privacyMode;
            var toastGeneration = _privacyGeneration;
            Available();
            bool removed = false;
            status.Text = "正在恢复排除项…";
            try
            {
                removed = await Task.Run(() => _store.RemoveIndexExclusion(source.Id, path, work.Token), work.Token);
                if (!removed) { Reload(); if (!closed) status.Text = "此排除项已变化。"; return; }
                Reload();
                await RefreshIndexRuleViewsAsync(hiding: false);
                if (!closed) status.Text = "排除规则已移除，正在局部扫描…";
                var reports = await _store.ScanRestoredIndexFolderAsync(path, cancellationToken: work.Token, privacyMode: privacyMode);
                await RefreshIndexRuleViewsAsync(hiding: false);
                if (closed) return;
                status.Text = reports.Count == 0 ? "已恢复规则。当前没有可扫描的递归范围，或上级排除仍生效。" :
                    reports.Any(report => report.Status != "Online") ? "规则已恢复。部分目录未完成扫描，可按需刷新来源。" :
                    $"已恢复并局部扫描 · 新增 {reports.Sum(report => report.Added):N0} 条索引关联。";
                ShowOperationToast(toastGeneration, "目录索引规则已恢复");
            }
            catch (OperationCanceledException)
            {
                if (!closed) status.Text = removed ? "规则已恢复，局部扫描已取消。" : "已取消恢复。";
                if (removed) await RefreshIndexRuleViewsAsync(hiding: false);
            }
            catch (Exception ex) { if (!closed) status.Text = ex.Message; }
            finally { restoring = false; operation = null; Available(); }
        };

        Reload();
        status.Text = rules.Items.Count == 0 ? "此来源没有排除项。" : "";
        dialog.ShowDialog();
    }
}
