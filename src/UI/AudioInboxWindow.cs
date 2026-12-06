using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using FileLibrary.Core;

namespace FileLibrary.UI;

internal sealed class AudioInboxWindow : Window
{
    private readonly LibraryStore store;
    private readonly Action<string> requestScan;
    private readonly Action changed;
    private readonly ComboBox sources = new() { Width = 250, VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox sync = new() { Content = "FolderSync 落地目录", VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox history = new() { Content = "显示已处理和已忽略", VerticalAlignment = VerticalAlignment.Center };
    private readonly ListView list = new() { SelectionMode = SelectionMode.Extended };
    private readonly TextBlock sourceStatus = new() { Foreground = UiTheme.Muted, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock queueStatus = new() { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock selectionStatus = new() { Foreground = UiTheme.Muted, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock empty = new() { Foreground = UiTheme.Muted, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
    private readonly StackPanel emptyState = new() { HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly TextBlock feedback = new() { Foreground = UiTheme.Muted, TextWrapping = TextWrapping.Wrap };
    private readonly Button toggleSource, saveMode, pause, confirm, complete, ignore, reopen, playlist;
    private IReadOnlyList<SourceRow> sourceRows = [];
    private IReadOnlyList<InboxRow> rows = [];
    private bool refreshing, paused;
    private Point dragOrigin;
    private IReadOnlyList<long>? dragIds;

    private readonly bool privacyMode;
    public AudioInboxWindow(Window owner, LibraryStore store, Action<string> requestScan, Action changed, bool privacyMode = false)
    {
        this.store = store;
        this.privacyMode = privacyMode;
        this.requestScan = requestScan;
        this.changed = changed;
        Owner = owner;
        ShowInTaskbar = false;
        ShowActivated = owner.ShowActivated;
        WindowStartupLocation = ShowActivated ? WindowStartupLocation.CenterOwner : WindowStartupLocation.Manual;
        if (!ShowActivated) { Left = owner.Left + 40; Top = owner.Top + 40; }
        Title = "音频待整理";
        Width = 880;
        Height = 540;
        MinWidth = 660;
        MinHeight = 400;
        Background = UiTheme.Canvas;
        Foreground = UiTheme.Ink;
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        UiTheme.Install(this);

        var body = new DockPanel();
        var canvas = new Border { Padding = new Thickness(16), Child = body };
        canvas.SetResourceReference(Border.BackgroundProperty, UiTheme.CanvasTextureKey);
        Content = canvas;
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(header);
        var headerActions = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(headerActions, Dock.Right);
        header.Children.Add(headerActions);
        UiTheme.FormatControl(history);
        headerActions.Children.Add(history);
        pause = AddButton(headerActions, "暂停收取", TogglePause);
        header.Children.Add(queueStatus);

        var setup = new Expander { Header = "检测来源", Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(setup, Dock.Top);
        body.Children.Add(setup);
        var setupBody = new StackPanel { Margin = new Thickness(0, 7, 0, 0) };
        setup.Content = setupBody;
        var sourceActions = new WrapPanel();
        setupBody.Children.Add(sourceActions);
        AutomationProperties.SetName(sources, "检测来源");
        UiTheme.FormatControl(sources, inWrapRow: true);
        sources.DisplayMemberPath = nameof(SourceRow.Label);
        sourceActions.Children.Add(sources);
        UiTheme.FormatControl(sync, inWrapRow: true);
        sync.ToolTip = "落地目录中的新音频需手动确认同步完成。";
        sourceActions.Children.Add(sync);
        toggleSource = AddButton(sourceActions, "启用", ToggleSource);
        saveMode = AddButton(sourceActions, "保存模式", SaveMode);
        sourceStatus.Margin = new Thickness(0, 6, 0, 0);
        setupBody.Children.Add(sourceStatus);

        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        body.Children.Add(footer);
        var actionRow = new WrapPanel();
        footer.Children.Add(actionRow);
        selectionStatus.Margin = UiTheme.ToolbarItemMargin;
        actionRow.Children.Add(selectionStatus);
        playlist = AddButton(actionRow, "整理播放列表…", ShowPlaylist);
        playlist.Background = UiTheme.Accent;
        playlist.Foreground = UiTheme.OnAccent;
        playlist.BorderBrush = UiTheme.Accent;
        AddButton(actionRow, "foobar2000 投递…", ShowFoobarDelivery);
        confirm = AddButton(actionRow, "确认可用", () => Act(AudioInboxAction.Confirm));
        complete = AddButton(actionRow, "标记已处理", () => Act(AudioInboxAction.Complete));
        ignore = AddButton(actionRow, "忽略", () => Act(AudioInboxAction.Ignore));
        reopen = AddButton(actionRow, "重新加入", () => Act(AudioInboxAction.Reopen));
        feedback.Margin = new Thickness(0, 6, 0, 0);
        feedback.Visibility = Visibility.Collapsed;
        footer.Children.Add(feedback);

        var listArea = new Grid { ClipToBounds = true };
        body.Children.Add(listArea);
        listArea.Children.Add(list);
        emptyState.Children.Add(UiIcons.Badge("audio-empty", 58));
        emptyState.Children.Add(empty);
        listArea.Children.Add(emptyState);
        AutomationProperties.SetName(list, "音频队列");
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        var view = new GridView();
        view.Columns.Add(Column("文件名", nameof(InboxRow.Name), 212, nameof(InboxRow.Path)));
        view.Columns.Add(Column("来源", nameof(InboxRow.Source), 116));
        view.Columns.Add(Column("状态", nameof(InboxRow.State), 115, nameof(InboxRow.StatusDetails)));
        view.Columns.Add(Column("大小", nameof(InboxRow.Size), 75));
        view.Columns.Add(Column("完整路径", nameof(InboxRow.Path), 250, nameof(InboxRow.Path)));
        list.View = view;

        sources.SelectionChanged += (_, _) => { if (!refreshing) UpdateSource(resetMode: true); };
        sync.Checked += (_, _) => { if (!refreshing) UpdateSource(resetMode: false); };
        sync.Unchecked += (_, _) => { if (!refreshing) UpdateSource(resetMode: false); };
        list.SelectionChanged += (_, _) => { if (!refreshing) UpdateSelection(); };
        history.Checked += (_, _) => Refresh();
        history.Unchecked += (_, _) => Refresh();
        list.PreviewMouseLeftButtonDown += (_, e) =>
        {
            dragIds = null;
            if (e.OriginalSource is not DependencyObject origin ||
                ItemsControl.ContainerFromElement(list, origin) is not ListViewItem { DataContext: InboxRow row } item ||
                !CanDeliver(row.Entry)) return;
            dragOrigin = e.GetPosition(list);
            dragIds = item.IsSelected ? Selected().Where(CanDeliver).Select(entry => entry.Id).ToArray() : [row.Entry.Id];
        };
        list.PreviewMouseLeftButtonUp += (_, _) => dragIds = null;
        list.PreviewMouseMove += StartDrag;

        Refresh();
        setup.IsExpanded = !sourceRows.Any(row => row.Rule.IsEnabled);
    }

    public void Refresh() => Run("刷新音频队列", () =>
    {
        var updatedSources = store.GetAudioInboxSources().Where(source => store.GetVisibleSources(privacyMode).Any(visible => visible.Id == source.Source.Id)).Select(source => new SourceRow(source)).ToArray();
        var updatedRows = store.GetAudioInboxEntries(history.IsChecked == true, privacyMode).Select(entry => new InboxRow(entry)).ToArray();
        paused = store.AudioInboxPaused;
        refreshing = true;
        try
        {
            if (!sourceRows.SequenceEqual(updatedSources))
            {
                var selectedRule = (sources.SelectedItem as SourceRow)?.Rule;
                sourceRows = updatedSources;
                sources.ItemsSource = sourceRows;
                sources.SelectedItem = sourceRows.FirstOrDefault(row => row.Rule.Source.Id == selectedRule?.Source.Id)
                    ?? sourceRows.FirstOrDefault(row => row.Rule.IsEnabled) ?? sourceRows.FirstOrDefault();
                var newRule = (sources.SelectedItem as SourceRow)?.Rule;
                if (selectedRule?.Source.Id != newRule?.Source.Id || selectedRule?.IsFolderSync != newRule?.IsFolderSync)
                    sync.IsChecked = newRule?.IsFolderSync ?? false;
            }
            if (!rows.SequenceEqual(updatedRows))
            {
                var selected = Selected().Select(entry => entry.Id).ToHashSet();
                rows = updatedRows;
                list.ItemsSource = rows;
                foreach (var row in rows)
                    if (selected.Contains(row.Entry.Id)) list.SelectedItems.Add(row);
            }
        }
        finally { refreshing = false; }

        int waiting = rows.Count(row => row.Entry.State == AudioInboxState.Waiting);
        int review = rows.Count(row => row.Entry.State == AudioInboxState.NeedsReview);
        int ready = rows.Count(row => CanDeliver(row.Entry));
        int unavailable = rows.Count(row => row.Entry is { State: AudioInboxState.Ready, Available: false });
        var counts = $"等待 {waiting:N0}，待确认 {review:N0}，可用 {ready:N0}";
        if (unavailable != 0) counts += $"，不可用 {unavailable:N0}";
        queueStatus.Text = $"待整理 {waiting + review + ready + unavailable:N0} 项（{counts}）";
        pause.Content = paused ? "继续收取" : "暂停收取";
        emptyState.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        empty.Text = paused ? "检测已暂停，暂无队列条目。" : !sourceRows.Any(row => row.Rule.IsEnabled)
            ? "请先在「检测来源」启用一个来源。" : history.IsChecked == true ? "暂无队列记录。" : "暂无待整理音频。";
        UpdateSource(resetMode: false);
        UpdateSelection();
    });

    private void UpdateSource(bool resetMode)
    {
        var rule = (sources.SelectedItem as SourceRow)?.Rule;
        if (resetMode)
        {
            refreshing = true;
            try { sync.IsChecked = rule?.IsFolderSync ?? false; }
            finally { refreshing = false; }
        }
        sources.ToolTip = rule?.Source.RootPath;
        sync.IsEnabled = toggleSource.IsEnabled = rule is not null;
        toggleSource.Content = rule?.IsEnabled == true ? "停用" : "启用";
        saveMode.IsEnabled = rule?.IsEnabled == true && rule.IsFolderSync != (sync.IsChecked == true);
        sourceStatus.Text = rule switch
        {
            null => "没有可选来源。请先在文件库添加来源。",
            { IsEnabled: false } => "未启用。首次完整扫描会记录现有音频，后续新增文件才进入队列。",
            { HasBaseline: true } => paused ? "首次扫描已完成，检测已暂停。" : "首次扫描已完成，正在检测新增音频。",
            _ => paused ? "已暂停，恢复后等待首次完整扫描。" : "等待首次完整扫描，现有音频不会进入队列。"
        };
    }

    private void ToggleSource() => Run("更改检测来源", () =>
    {
        if (sources.SelectedItem is not SourceRow { Rule: var rule }) return;
        bool enabled = !rule.IsEnabled;
        store.SetAudioInboxSource(rule.Source.Id, enabled, enabled ? sync.IsChecked == true : rule.IsFolderSync);
        if (!enabled) sync.IsChecked = rule.IsFolderSync;
        Refresh();
        changed();
        if (enabled) requestScan(rule.Source.Id);
    });

    private void SaveMode() => Run("保存检测模式", () =>
    {
        if (sources.SelectedItem is not SourceRow { Rule: { IsEnabled: true } rule }) return;
        store.SetAudioInboxSource(rule.Source.Id, true, sync.IsChecked == true);
        Refresh();
        changed();
        Say("已保存检测模式。");
    });

    private void TogglePause() => Run(paused ? "继续收取" : "暂停收取", () =>
    {
        var resume = paused;
        store.SetAudioInboxPaused(!resume);
        Refresh();
        changed();
        if (resume)
            foreach (var row in sourceRows.Where(row => row.Rule.IsEnabled))
                requestScan(row.Rule.Source.Id);
    });

    private IReadOnlyList<AudioInboxEntry> Selected() => list.SelectedItems.Cast<InboxRow>().Select(row => row.Entry).ToArray();
    private static bool CanDeliver(AudioInboxEntry entry) => entry is { State: AudioInboxState.Ready, Available: true };
    private static bool IsPending(AudioInboxEntry entry) => entry.State is AudioInboxState.Waiting or AudioInboxState.NeedsReview or AudioInboxState.Ready;
    private static bool CanAct(AudioInboxEntry entry, AudioInboxAction action) => action switch
    {
        AudioInboxAction.Confirm => entry is { State: AudioInboxState.NeedsReview, Available: true },
        AudioInboxAction.Reopen => entry.State is AudioInboxState.Processed or AudioInboxState.Ignored,
        _ => IsPending(entry)
    };

    private void UpdateSelection()
    {
        var selected = Selected();
        int ready = selected.Count(CanDeliver);
        selectionStatus.Text = $"已选 {selected.Count:N0} 项，可用 {ready:N0} 项";
        playlist.IsEnabled = ready != 0;
        confirm.IsEnabled = selected.Any(entry => CanAct(entry, AudioInboxAction.Confirm));
        complete.IsEnabled = ignore.IsEnabled = selected.Any(IsPending);
        reopen.IsEnabled = selected.Any(entry => CanAct(entry, AudioInboxAction.Reopen));
    }

    private void Act(AudioInboxAction action) => Run("更新选中的音频", () =>
    {
        var selected = Selected();
        int count = store.ActOnAudioInbox(selected.Where(entry => CanAct(entry, action)).Select(entry => entry.Id), action);
        Refresh();
        if (count != 0) changed();
        var result = action switch
        {
            AudioInboxAction.Confirm => "已确认",
            AudioInboxAction.Complete => "已标记为处理完成",
            AudioInboxAction.Ignore => "已忽略",
            _ => "已重新加入"
        };
        Say(count == 0 ? "所选条目当前无法执行此操作。" :
            $"{result} {count:N0} 项。" + (count < selected.Count ? $"另有 {selected.Count - count:N0} 项未更新。" : ""));
    });

    private void ShowPlaylist() => Run("整理播放列表", () =>
    {
        var selected = Selected();
        var files = store.GetAudioInboxFiles(selected.Where(CanDeliver).Select(entry => entry.Id), privacyMode);
        if (files.Count == 0) { Say("所选音频当前不可用。"); return; }
        if (files.Count < selected.Count) Say($"另有 {selected.Count - files.Count:N0} 项未加入播放列表。");
        var window = new PlaylistWindow(this, store, files, "音频待整理", Say, DeliverFoobar)
        {
            ShowActivated = ShowActivated,
            WindowStartupLocation = ShowActivated ? WindowStartupLocation.CenterOwner : WindowStartupLocation.Manual
        };
        if (!ShowActivated) { window.Left = Left + 40; window.Top = Top + 40; }
        window.Show();
    });

    private void ShowFoobarDelivery()
    {
        var window = new FoobarDeliveryWindow(this, store, privacyMode)
        {
            ShowActivated = ShowActivated,
            WindowStartupLocation = ShowActivated ? WindowStartupLocation.CenterOwner : WindowStartupLocation.Manual
        };
        if (!ShowActivated) { window.Left = Left + 40; window.Top = Top + 40; }
        window.Show();
    }

    private async Task<string> DeliverFoobar(IReadOnlyList<long> inboxIds)
    {
        try
        {
            if (await Task.Run(store.GetFoobarConnection) is null)
            {
                return "请先在「foobar2000 投递」中选择连接文件。";
            }
            var receipt = await Task.Run(() => store.QueueFoobarDelivery(inboxIds, privacyMode));
            return receipt.State switch
            {
                FoobarDeliveryState.Pending => $"已发送 {receipt.Count:N0} 项，等待回执。可在「foobar2000 投递」查看这批记录。",
                FoobarDeliveryState.Uncertain => "这批发送状态待核对，请查看投递记录及播放器中的「待分类」。",
                _ => $"未追加：{receipt.Detail}"
            };
        }
        catch (Exception ex) { return $"发送失败：{ex.Message}"; }
    }

    private void StartDrag(object sender, MouseEventArgs e)
    {
        if (dragIds is not { Count: > 0 } ids || e.LeftButton != MouseButtonState.Pressed) return;
        var point = e.GetPosition(list);
        if (Math.Abs(point.X - dragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - dragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        dragIds = null;
        Say("");
        Run("拖出音频", () =>
        {
            var files = store.GetAudioInboxFiles(ids, privacyMode);
            if (files.Count == 0) { Say("所选音频当前不可用。"); return; }
            if (files.Count < ids.Count) Say($"另有 {ids.Count - files.Count:N0} 项当前不可用。");
            DragDrop.DoDragDrop(list, MainWindow.FileDrop(files.Select(file => file.FullPath)), DragDropEffects.Copy);
        });
    }

    private void Run(string operation, Action action)
    {
        try { action(); }
        catch (Exception ex) { Say($"{operation}失败：{ex.Message}"); }
    }

    private void Say(string message)
    {
        feedback.Text = message;
        feedback.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private Button AddButton(Panel group, string label, Action action)
    {
        var button = new Button { Content = label };
        UiTheme.FormatControl(button, inWrapRow: group is WrapPanel);
        button.Click += (_, _) => { Say(""); action(); };
        group.Children.Add(button);
        return button;
    }

    private static GridViewColumn Column(string label, string property, double width, string? tooltip = null)
    {
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        text.SetBinding(TextBlock.TextProperty, new Binding(property));
        if (tooltip is not null) text.SetBinding(ToolTipProperty, new Binding(tooltip));
        return new GridViewColumn { Header = label, Width = width, CellTemplate = new DataTemplate { VisualTree = text } };
    }

    private sealed record SourceRow(AudioInboxSource Rule)
    {
        public string Label => Rule.Source.Name + (Rule.IsEnabled ? "（已启用）" : "");
    }

    private sealed record InboxRow(AudioInboxEntry Entry)
    {
        public string Name => Entry.Name;
        public string Source => Entry.SourceName;
        public string Path => Entry.FullPath;
        public string Size => Entry.Size switch
        {
            < 1024 => $"{Entry.Size:N0} B",
            < 1024 * 1024 => $"{Entry.Size / 1024d:N1} KB",
            < 1024L * 1024 * 1024 => $"{Entry.Size / (1024d * 1024):N1} MB",
            _ => $"{Entry.Size / (1024d * 1024 * 1024):N1} GB"
        };
        public string State => (Entry.State switch
        {
            AudioInboxState.Waiting => "等待检查",
            AudioInboxState.NeedsReview => "待确认",
            AudioInboxState.Ready => "就绪",
            AudioInboxState.Processed => "已处理",
            AudioInboxState.Ignored => "已忽略",
            _ => "现有文件"
        }) + (Entry.Available ? "" : " · 不可用");
        public string StatusDetails => string.IsNullOrWhiteSpace(Entry.Note) ? State : $"{State}：{Entry.Note}";
    }
}
