using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using FileLibrary.Core;

namespace FileLibrary.UI;

internal sealed partial class AiAssistantWindow
{
    private readonly bool _privacyMode;
    private readonly ObservableCollection<AiReviewRow> _reviewRows = new();
    private readonly Dictionary<int, AiReviewRow> _rowByOrdinal = new();
    private readonly Dictionary<int, int> _rowIndexes = new();
    private readonly Button _cancel = ActionButton("取消");
    private readonly Button _resume = ActionButton("继续任务");
    private readonly Button _retry = ActionButton("重试失败项");
    private readonly Button _delete = ActionButton("删除任务…");
    private readonly ComboBox _jobs = new() { Width = 300, DisplayMemberPath = nameof(JobChoice.Label) };
    private readonly TextBlock _emptyHint = Label("");
    private readonly Image _emptyArtwork = UiIcons.Badge("queue-empty", 60);
    private readonly ProgressBar _progress = new() { Height = 5, Minimum = 0, Margin = new Thickness(0, 5, 0, 7) };
    private ICollectionView? _reviewView;
    private string? _jobId;
    private IReadOnlyDictionary<string,string> _groupNames = new Dictionary<string,string>();
    private bool _loadingJob;
    private bool _preparing;
    private bool _deleting;
    private bool _updatingReviewSelection;
    private string _filter = "全部";
    private sealed class JobChoice(string id, string label) : INotifyPropertyChanged
    {
        public string Id { get; } = id;
        private string text = label;
        public string Label { get => text; set { if (text == value) return; text = value; PropertyChanged?.Invoke(this, new(nameof(Label))); } }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
    private static string JobLabel(AiJobSummary job) => $"{job.CreatedUtc.ToLocalTime():MM-dd HH:mm} · {job.Total:N0} 项 · " +
        (job.Status == "Running" ? "运行中" : job.Status == "Paused" ? "已暂停" : "分析结束");

    private void InstallQueueReview(DockPanel body)
    {
        var rowItemMargin = new Thickness(0, 0, 6, 4);
        var jobs = new WrapPanel { Margin = new Thickness(0, 0, 0, 7) };
        DockPanel.SetDock(jobs, Dock.Top); body.Children.Add(jobs);
        AutomationProperties.SetName(jobs, "AI 任务操作");
        AutomationProperties.SetName(_jobs, "AI 任务");
        UiTheme.FormatControl(_jobs);
        foreach (var control in new Control[] { _jobs, _resume, _retry, _delete })
        {
            control.Margin = rowItemMargin;
            jobs.Children.Add(control);
        }
        ToolTipService.SetShowOnDisabled(_delete, true);
        _jobs.SelectionChanged += (_, _) =>
        {
            if (_loadingJob || _jobs.SelectedItem is not JobChoice choice) return;
            _jobId = choice.Id; LoadJob();
        };
        _resume.Click += (_, _) => StartRunner();
        _retry.Click += (_, _) =>
        {
            try
            {
                if (_jobId is null) return;
                _store.RetryFailedAiJobItems(_jobId, _privacyMode); LoadJob(); StartRunner();
            }
            catch (Exception ex) { _status.Text = ex.Message; }
        };
        _delete.Click += async (_, _) =>
        {
            if (!_delete.IsEnabled || _jobs.SelectedItem is not JobChoice choice) return;
            var message = $"删除所选任务及其建议？\n{choice.Label}\n\n已应用的修改和撤销历史会保留。";
            if (MessageBox.Show(this, message, "删除 AI 任务", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes)
                await DeleteJobAsync(choice.Id);
        };
        var filters = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
        DockPanel.SetDock(filters, Dock.Top); body.Children.Add(filters);
        AutomationProperties.SetName(filters, "AI 结果筛选");
        foreach (var label in new[] { "全部", "高置信度（可直接应用）", "需人工核对", "失败项" })
        {
            var button = ActionButton(label);
            button.Margin = rowItemMargin;
            if (label.EndsWith('）')) button.Padding = new Thickness(11, 2, 6, 2);
            button.Click += (_, _) => { _filter = label; _reviewView?.Refresh(); };
            filters.Children.Add(button);
        }
        var select = ActionButton("全选高置信度项"); var clear = ActionButton("全不选");
        select.Margin = clear.Margin = rowItemMargin;
        select.Click += (_, _) => SetReviewSelection(true);
        clear.Click += (_, _) => SetReviewSelection(false);
        filters.Children.Add(select); filters.Children.Add(clear);
        DockPanel.SetDock(_progress, Dock.Top); body.Children.Add(_progress);
        DockPanel.SetDock(_emptyHint, Dock.Top); body.Children.Add(_emptyHint);
        VirtualizingPanel.SetIsVirtualizing(_results, true);
        VirtualizingPanel.SetVirtualizationMode(_results, VirtualizationMode.Recycling);
        VirtualizingPanel.SetCacheLengthUnit(_results, VirtualizationCacheLengthUnit.Page);
        VirtualizingPanel.SetCacheLength(_results, new VirtualizationCacheLength(1, 1));
        ScrollViewer.SetCanContentScroll(_results, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(_results, ScrollBarVisibility.Disabled);
        _results.ItemsSource = _reviewRows;
        _reviewView = CollectionViewSource.GetDefaultView(_reviewRows);
        _reviewView.Filter = value => value is AiReviewRow row && (_filter switch
        {
            "高置信度（可直接应用）" => row.CanSelect && !row.Item.NeedsReview,
            "需人工核对" => row.Item.State == "Completed" && row.Item.NeedsReview,
            "失败项" => row.Item.State == "Failed", _ => true
        });
        var panel = new FrameworkElementFactory(typeof(StackPanel));
        panel.SetValue(FrameworkElement.MarginProperty, new Thickness(7));
        var check = new FrameworkElementFactory(typeof(CheckBox));
        check.SetBinding(ContentControl.ContentProperty, new Binding(nameof(AiReviewRow.FileName)));
        check.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding(nameof(AiReviewRow.Selected)) { Mode = BindingMode.TwoWay });
        check.SetBinding(IsEnabledProperty, new Binding(nameof(AiReviewRow.CanSelect)));
        panel.AppendChild(check);
        foreach (var property in new[] { nameof(AiReviewRow.ContextText), nameof(AiReviewRow.ProposalText), nameof(AiReviewRow.StatusText) })
        {
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding(property));
            text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
            text.SetValue(TextBlock.FontSizeProperty, 12d);
            text.SetValue(FrameworkElement.MarginProperty, new Thickness(20, 3, 0, 0));
            panel.AppendChild(text);
        }
        _results.ItemTemplate = new DataTemplate(typeof(AiReviewRow)) { VisualTree = panel };
        _emptyArtwork.HorizontalAlignment = HorizontalAlignment.Center;
        _emptyArtwork.VerticalAlignment = VerticalAlignment.Center;
        _emptyArtwork.IsHitTestVisible = false;
        _emptyArtwork.Visibility = Visibility.Collapsed;
        body.Children.Add(new Grid { ClipToBounds = true, Children = { _results, _emptyArtwork } });
    }

    private void SetReviewSelection(bool highConfidence)
    {
        _updatingReviewSelection = true;
        try { foreach (var row in _reviewRows) row.Selected = highConfidence && row.CanSelect && !row.Item.NeedsReview; }
        finally { _updatingReviewSelection = false; UpdateApply(); }
    }

    private void ReloadJobs()
    {
        var previousId = _jobId;
        var requestedId = previousId ?? (!_deleting && _store.AiJobs.ActivePrivacyMode == _privacyMode ? _store.AiJobs.ActiveJobId : null);
        _loadingJob = true;
        try
        {
            _jobs.ItemsSource = _store.GetAiJobs(_privacyMode).Select(job => new JobChoice(job.Id,
                JobLabel(job))).ToArray();
            _jobs.SelectedItem = _jobs.Items.Cast<JobChoice>().FirstOrDefault(choice => choice.Id == requestedId);
            _jobId = (_jobs.SelectedItem as JobChoice)?.Id;
        }
        finally { _loadingJob = false; }
        if (previousId is null && _jobId is not null) LoadJob();
        else if (previousId is not null && _jobId is null) ClearResults("任务已从当前列表移除。");
        else UpdateButtons();
    }

    private void LoadJob()
    {
        if (_jobId is null) return;
        var job = _store.GetAiJob(_jobId, _privacyMode);
        if (job is null) { _jobId = null; ClearResults("任务已离开当前空间。"); return; }
        AiJobSnapshot snapshot;
        try { snapshot = _store.GetAiJobSnapshot(job.Id, _privacyMode); }
        catch (ArgumentException) { _jobId = null; ClearResults("任务已离开当前空间。"); return; }
        _loadingJob = true;
        try
        {
            _mode.SelectedIndex = job.Mode == AiSuggestionMode.Rename ? 1 : 0;
            ShowTerms(snapshot.Vocabulary.Dimensions); _prompt.Text = snapshot.Vocabulary.Prompt;
            _visual.IsChecked = snapshot.Options.Visual;
        }
        finally { _loadingJob = false; }
        _reviewRows.Clear(); _rowByOrdinal.Clear(); _rowIndexes.Clear();
        _groupNames = _store.GetFileGroups(_privacyMode).ToDictionary(group => group.Id,group => group.Name);
        foreach (var item in _store.GetAiJobItems(job.Id, _privacyMode)) AddOrUpdate(item);
        ShowProgress(new(job));
    }

    private void AddOrUpdate(AiJobItem item)
    {
        var row = new AiReviewRow(item,_groupNames);
        if (_rowByOrdinal.TryGetValue(item.Ordinal, out var previous))
        {
            if (previous.CanSelect) row.Selected = previous.Selected && row.CanSelect;
            var index = _rowIndexes[item.Ordinal];
            if (index >= 0) _reviewRows[index] = row;
        }
        else { _rowIndexes[item.Ordinal] = _reviewRows.Count; _reviewRows.Add(row); }
        _rowByOrdinal[item.Ordinal] = row;
        row.PropertyChanged += (_, _) => { if (!_updatingReviewSelection) UpdateApply(); };
    }

    private void ClearResults(string message)
    {
        _reviewRows.Clear(); _rowByOrdinal.Clear(); _rowIndexes.Clear();
        if (_jobId is null)
        {
            _jobs.SelectedItem = null;
            _progress.Value = 0;
        }
        _emptyHint.Text = _files.Count == 0 && _jobId is null ? NoFilesMessage : message;
        _emptyHint.Visibility = Visibility.Visible; _status.Text = message;
        UpdateButtons();
    }

    private async Task DeleteJobAsync(string id)
    {
        if (_deleting) return;
        _deleting = true;
        UpdateButtons();
        try
        {
            var removed = await Task.Run(() => _store.DeleteAiJob(id, _privacyMode));
            if (!IsLoaded) return;
            ReloadJobs();
            _status.Text = removed ? "任务已删除。" : "任务当前无法删除。请检查任务是否正在运行。";
        }
        catch (Exception ex) { if (IsLoaded) _status.Text = $"删除任务失败：{ex.Message}"; }
        finally
        {
            _deleting = false;
            if (IsLoaded) UpdateButtons();
        }
    }

    private void CancelWork()
    {
        _generation++; _work?.Cancel();
        if (_store.AiJobs.ActiveJobId == _jobId) _store.AiJobs.Pause();
        ClearResults(_preparing ? "已取消准备文件。" : "任务已暂停，已完成建议保留在本地。");
        if (_jobId is not null) LoadJob();
        UpdateButtons();
    }

    private async Task GenerateAsync()
    {
        if (_applying || _preparing || _deleting || _store.AiJobs.IsRunning || _selectionChanged || _files.Count == 0) return;
        _jobId = null; ClearResults("正在准备文件…");
        if (!ConfirmDisclosure(_connection.Options)) { ClearResults("已取消发送。"); return; }
        var run = new CancellationTokenSource(); _work = run; _preparing = true; int generation = ++_generation;
        UpdateButtons();
        try
        {
            var vocabulary = ReadVocabulary();
            var options = _connection.Options with { Visual = _connection.Options.Visual && _visual.IsChecked == true };
            var mode = SelectedMode;
            var job = await Task.Run(() => _store.CreateAiJob(_files, mode, options, vocabulary,
                _store.GetCommonTags(50, _privacyMode), _privacyMode, run.Token), run.Token);
            if (generation != _generation || !IsLoaded) return;
            _jobId = job.Id; _preparing = false; _work = null; ReloadJobs(); LoadJob(); StartRunner(disclosed: true);
        }
        catch (OperationCanceledException) { if (IsLoaded) ClearResults("已取消准备文件。"); }
        catch (Exception ex) { if (IsLoaded) ClearResults($"建立队列失败：{ex.Message}"); }
        finally { _preparing = false; if (ReferenceEquals(_work, run)) _work = null; run.Dispose(); UpdateButtons(); }
    }

    private bool ConfirmDisclosure(AiServiceOptions options)
    {
        if (options.LocalMode) return true;
        string message = "将向外部 AI 服务发送文件名、父目录名、现有标签、媒体信息及本任务词表和提示词" +
            (options.Visual ? "，并附图片缩略图或视频故事板" : "") + $"。\n服务地址　{options.BaseUrl}\n是否继续？";
        return MessageBox.Show(this, message, "发送文件信息", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private void StartRunner(bool disclosed = false)
    {
        if (_jobId is null || _store.AiJobs.IsRunning) return;
        try
        {
            var snapshot = _store.GetAiJobSnapshot(_jobId, _privacyMode);
            if (!snapshot.Options.LocalMode && (_connection.Options.LocalMode ||
                !string.Equals(snapshot.Options.BaseUrl.TrimEnd('/'), _connection.Options.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("此任务使用的服务地址与当前连接不同，请恢复原连接后继续。");
            if (!disclosed && !ConfirmDisclosure(snapshot.Options)) { ClearResults("已取消发送。"); return; }
            var store = _store; var thumbnails = _thumbnails; var connection = _connection; var factory = _createService;
            _ = store.AiJobs.Start(_jobId, _privacyMode,
                options => factory?.Invoke() ?? new AiSuggestionService(options, connection.ReadApiKey()),
                (target, options, token) => AiEvidenceBuilder.BuildAsync(store, thumbnails, target, options, token));
            UpdateButtons();
        }
        catch (Exception ex) { _status.Text = $"继续任务失败：{ex.Message}"; UpdateButtons(); }
    }

    private void OnJobProgress(AiJobProgress progress)
    {
        if (progress.Job.Id != _jobId || progress.Job.PrivacyMode != _privacyMode || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsLoaded || progress.Job.Id != _jobId) return;
            if (progress.ChangedOrdinal is int ordinal)
                foreach (var item in _store.GetAiJobItems(progress.Job.Id, _privacyMode, ordinal: ordinal)) AddOrUpdate(item);
            ShowProgress(progress);
        }));
    }

    private void OnRunnerStateChanged()
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsLoaded) return;
            // Availability is global; task content remains restricted to this window's fixed privacy scope.
            ReloadJobs();
        }));
    }

    private void ShowProgress(AiJobProgress progress)
    {
        var job = progress.Job;
        foreach (var choice in _jobs.Items.OfType<JobChoice>()) if (choice.Id == job.Id) choice.Label = JobLabel(job);
        _progress.Maximum = Math.Max(1, job.Total); _progress.Value = job.Total - job.Pending;
        _status.Text = $"{(job.Status == "Running" ? "正在逐项分析" : job.Status == "Paused" ? "已暂停" : "分析结束")}：{job.Total - job.Pending:N0} / {job.Total:N0}（已完成 {job.Completed + job.Applied:N0}，失败 {job.Failed:N0}，跳过 {job.Skipped:N0}）";
        if (job.Status == "Running") _status.Text += " · 可暂停或关闭窗口后台运行";
        if (progress.Error is not null) _status.Text += $"；{progress.Error}";
        _emptyHint.Visibility = _reviewRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        bool active = _store.AiJobs.IsRunning;
        bool selectedIsRunning = active && _jobId is not null && _store.AiJobs.ActiveJobId == _jobId;
        bool canEdit = !_applying && !_preparing && !_deleting;
        _emptyArtwork.Visibility = _jobs.Items.Count == 0 && _reviewRows.Count == 0 && !_preparing
            ? Visibility.Visible : Visibility.Collapsed;
        if (!_preparing)
        {
            if (selectedIsRunning) _work ??= new CancellationTokenSource();
            else { _work?.Dispose(); _work = null; }
        }
        _cancel.Content = selectedIsRunning ? "暂停任务" : "取消";
        _cancel.IsEnabled = _work is not null && !_applying && !_deleting;
        _generate.IsEnabled = _connection.Options.Enabled && _files.Count > 0 && canEdit && !_selectionChanged && !active;
        bool canManage = canEdit && !active && _jobId is not null;
        _resume.IsEnabled = canManage && _reviewRows.Any(row => row.Item.State == "Pending");
        _retry.IsEnabled = canManage && _reviewRows.Any(row => row.Item.State == "Failed");
        _jobs.IsEnabled = !_deleting;
        _delete.IsEnabled = canEdit && _jobId is not null && !selectedIsRunning;
        _delete.ToolTip = selectedIsRunning ? "请先暂停此任务。" : null;
        _mode.IsEnabled = !active && canEdit;
        _visual.IsEnabled = _connection.Options.Visual && _mode.IsEnabled;
        UpdateApply();
    }

    private void UpdateApply() => _apply.IsEnabled = !_applying && !_preparing && !_deleting && !_store.AiJobs.IsRunning && _reviewRows.Any(row => row.Selected && row.CanSelect);

    private async Task ApplyAsync()
    {
        if (_applying || _deleting || _jobId is null) return;
        int[] ordinals = _reviewRows.Where(row => row.Selected && row.CanSelect).Select(row => row.Item.Ordinal).ToArray();
        if (ordinals.Length == 0) return;
        if (SelectedMode == AiSuggestionMode.Rename && _reviewRows.Any(row => row.Selected && row.Item.Target.WriteItem.Sources.Any(source => source.IsFolderSync)) &&
            MessageBox.Show(this, "部分来源由 FolderSync 同步。名称变化可能同步到其他设备。要应用已选重命名吗？", "应用重命名", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _applying = true; UpdateButtons();
        try
        {
            var result = await _store.ApplyAiJobItemsAsync(_jobId, ordinals, _privacyMode);
            _selectionChanged |= SelectedMode == AiSuggestionMode.Rename && result.Applied > 0;
            LoadJob(); RefreshHistory();
            _status.Text = $"已应用 {result.Applied:N0} 项，无需变更跳过 {result.Skipped:N0} 项。" +
                (result.Applied > 0 ? "可在操作历史中撤销。" : "") +
                (result.Conflicts.Count == 0 ? "" : $" 冲突：{string.Join("；", result.Conflicts.Take(3))}");
        }
        catch (Exception ex) { _status.Text = $"应用失败：{ex.Message}"; }
        finally { _applying = false; UpdateButtons(); }
    }
}

internal sealed class AiReviewRow : INotifyPropertyChanged
{
    public AiJobItem Item { get; }
    private readonly IReadOnlyDictionary<string,string>? groupNames;
    public bool CanSelect => Item.State == "Completed" && AiSuggestionChanges.HasChanges(Item.Target,Item.Tags,Item.SuggestedGroup,Item.SuggestedName,groupNames)
        && (Item.SuggestedName is not { } name || string.Equals(System.IO.Path.GetExtension(name),Item.Target.File.Extension,StringComparison.OrdinalIgnoreCase));
    private bool selected;
    public bool Selected { get => selected; set { if (selected == value) return; selected = value && CanSelect; PropertyChanged?.Invoke(this, new(nameof(Selected))); } }
    public string FileName => Item.Target.File.Name;
    public string ContextText => $"{Item.Target.File.SourceName} · 当前标签：{(Item.Target.File.Tags.Length == 0 ? "无" : Item.Target.File.Tags)}";
    public string ProposalText => Item.SuggestedName is not null ? $"建议名称：{Item.SuggestedName}" : $"新增标签：{string.Join("、", Item.Tags)}；分组：{Item.SuggestedGroup ?? "无"}";
    public string StatusText => Item.State == "Failed" ? $"失败：{Item.Error}" : $"{(Item.State == "Completed" ? !CanSelect ? "无需应用" : Item.NeedsReview ? "需人工核对" : "可直接应用" : Item.State == "Pending" ? "等待分析" : Item.State == "Applied" ? "已应用" : Item.State == "Skipped" ? "已跳过" : Item.State)} · {Item.Error ?? Item.Reason}";
    public event PropertyChangedEventHandler? PropertyChanged;
    public AiReviewRow(AiJobItem item) : this(item,null) { }
    public AiReviewRow(AiJobItem item,IReadOnlyDictionary<string,string>? groups) { Item = item; groupNames=groups; selected = CanSelect && !item.NeedsReview; }
}
