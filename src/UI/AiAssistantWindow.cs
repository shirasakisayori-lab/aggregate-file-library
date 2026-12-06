using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FileLibrary.Core;

namespace FileLibrary.UI;

internal sealed partial class AiAssistantWindow : Window
{
    private const string NoFilesMessage = "当前未选择文件。可在‘操作历史与撤销’页撤销过往批次，或关闭窗口后先选择文件。";

    private readonly LibraryStore _store;
    private readonly ThumbnailCache _thumbnails;
    private readonly AiConnectionSettings _connection;
    private readonly IReadOnlyList<FileItem> _files;
    private readonly Func<IAiSuggestionService>? _createService;
    private readonly AiVocabularyStore _vocabularyStore;
    private readonly ComboBox _mode = new() { Width = 150 };
    private readonly CheckBox _visual = new() { Content = "发送缩略图", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _terms = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 92 };
    private readonly TextBox _prompt = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 58, MaxLength = 4000 };
    private readonly ListView _results = new();
    private readonly StackPanel _history = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Foreground = UiTheme.Muted, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _generate = ActionButton("生成建议");
    private readonly Button _apply = new() { Content = "应用已选建议", MinHeight = 28, Background = UiTheme.Accent, Foreground = UiTheme.OnAccent, BorderBrush = UiTheme.Accent };
    private CancellationTokenSource? _work;
    private int _generation;
    private bool _selectionChanged;
    private bool _applying;

    internal AiAssistantWindow(Window owner, LibraryStore store, ThumbnailCache thumbnails,
        AiConnectionSettings connection, IReadOnlyList<FileItem> files, AiSuggestionMode mode,
        Func<IAiSuggestionService>? createService = null, bool privacyMode = false)
    {
        _store = store;
        _thumbnails = thumbnails;
        _connection = connection;
        _files = files;
        _createService = createService;
        _privacyMode = privacyMode;
        UiTheme.Install(this);
        _vocabularyStore = new AiVocabularyStore(store.DataDirectory);
        Owner = owner;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Title = "AI 整理建议";
        Width = 980;
        Height = 690;
        MinWidth = 670;
        MinHeight = 430;
        MaxHeight = SystemParameters.WorkArea.Height;
        Background = UiTheme.Canvas;
        Foreground = UiTheme.Ink;
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        SourceInitialized += (_, _) => FitWorkArea();
        DpiChanged += (_, _) => FitWorkArea();
        void FitWorkArea()
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var area = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(this);
            MaxWidth = Math.Max(1, area.Width / dpi.DpiScaleX - 24);
            MaxHeight = Math.Max(1, area.Height / dpi.DpiScaleY - 24);
            MinWidth = Math.Min(600, MaxWidth);
            MinHeight = Math.Min(360, MaxHeight);
            Width = Math.Min(Width, MaxWidth);
            Height = Math.Min(Height, MaxHeight);
        }

        var layout = new DockPanel { LastChildFill = true, Margin = new Thickness(16) };
        layout.SetResourceReference(Panel.BackgroundProperty, UiTheme.CanvasTextureKey);
        Content = layout;
        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(actions, Dock.Right);
        footer.Children.Add(actions);
        UiTheme.FormatControl(_apply);
        _apply.BorderBrush = UiTheme.Accent;
        _apply.BorderThickness = new Thickness(1);
        _apply.Click += async (_, _) => await ApplyAsync();
        actions.Children.Add(_apply);
        _status.Margin = UiTheme.InlineItemMargin;
        footer.Children.Add(_status);

        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(toolbar, Dock.Top);
        layout.Children.Add(toolbar);
        var controls = new WrapPanel();
        toolbar.Children.Add(controls);
        _mode.Items.Add(new ComboBoxItem { Content = "标签与分组", Tag = AiSuggestionMode.TagsAndGroup });
        _mode.Items.Add(new ComboBoxItem { Content = "重命名", Tag = AiSuggestionMode.Rename });
        _mode.SelectedIndex = mode == AiSuggestionMode.Rename ? 1 : 0;
        _mode.SelectionChanged += (_, _) => { if (!_loadingJob) { _jobId = null; ClearResults("模式已切换，生成建议以继续。"); } };
        AutomationProperties.SetName(_mode, "建议类型");
        foreach (var control in new Control[] { _mode, _visual, _generate, _cancel })
            UiTheme.FormatControl(control, inWrapRow: true);
        controls.Children.Add(_mode);
        _visual.IsEnabled = connection.Options.Visual;
        _visual.ToolTip = "在设置中允许视觉建议后可选。";
        controls.Children.Add(_visual);
        _generate.Click += async (_, _) => await GenerateAsync();
        controls.Children.Add(_generate);
        var cancel = _cancel;
        cancel.Click += (_, _) => CancelWork();
        controls.Children.Add(cancel);

        var tabs = new TabControl();
        layout.Children.Add(tabs);
        var reviewTab = new TabItem { Header = "审核建议" };
        var historyTab = new TabItem { Header = "操作历史与撤销" };
        tabs.Items.Add(reviewTab);
        tabs.Items.Add(historyTab);
        if (files.Count == 0) tabs.SelectedItem = historyTab;
        var reviewBody = new DockPanel { LastChildFill = true, Margin = new Thickness(4, 10, 8, 4) };
        reviewTab.Content = reviewBody;
        var setup = new Expander { Header = "词表与提示词", Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(setup, Dock.Top);
        reviewBody.Children.Add(setup);
        var settings = new StackPanel { Margin = new Thickness(0, 8, 0, 2) };
        setup.Content = new ScrollViewer { Content = settings, MaxHeight = 260,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        settings.Children.Add(Label("候选词（每行：维度：词语，词语）"));
        settings.Children.Add(_terms);
        settings.Children.Add(Label("补充提示词"));
        settings.Children.Add(_prompt);
        var vocabularyActions = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
        settings.Children.Add(vocabularyActions);
        var preset = new ComboBox
        {
            ItemsSource = AiVocabularyStore.Presets.Keys, SelectedItem = "综合默认", Width = 154
        };
        UiTheme.FormatControl(preset, inWrapRow: true);
        AutomationProperties.SetName(preset, "词表预设");
        vocabularyActions.Children.Add(preset);
        var load = ActionButton("载入预设");
        UiTheme.FormatControl(load, inWrapRow: true);
        load.Click += (_, _) =>
        {
            if (preset.SelectedItem is not string name) return;
            _jobId = null;
            ShowTerms(AiVocabularyStore.Presets[name]);
            ClearResults(_connection.Options.Enabled ? "生成建议后逐项审核。" : "请先在设置中启用 AI 建议。");
            _status.Text = $"已载入「{name}」，尚未保存。";
        };
        vocabularyActions.Children.Add(load);
        var save = ActionButton("保存词表");
        UiTheme.FormatControl(save, inWrapRow: true);
        save.Click += (_, _) => SaveVocabulary();
        vocabularyActions.Children.Add(save);
        InstallQueueReview(reviewBody);

        var historyScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _history };
        historyTab.Content = historyScroll;
        _store.AiJobs.ProgressChanged += OnJobProgress;
        _store.AiJobs.StateChanged += OnRunnerStateChanged;
        Closed += (_, _) => { if (_preparing) _work?.Cancel(); _store.AiJobs.ProgressChanged -= OnJobProgress; _store.AiJobs.StateChanged -= OnRunnerStateChanged; _generation++; _work?.Dispose(); _work = null; };
        ClearResults(connection.Options.Enabled ? $"已选 {files.Count} 个文件。生成建议后逐项审核。" : "请先在设置中启用 AI 建议。");
        try
        {
            var vocabulary = _vocabularyStore.Load();
            ShowTerms(vocabulary.Dimensions);
            _prompt.Text = vocabulary.Prompt;
            RefreshHistory();
            ReloadJobs();
        }
        catch (Exception ex) { _status.Text = $"读取 AI 设置或历史失败：{ex.Message}"; }
    }

    private static Button ActionButton(string text)
    {
        var button = new Button { Content = text, Background = UiTheme.Surface, BorderBrush = UiTheme.Border, BorderThickness = new Thickness(1) };
        UiTheme.FormatControl(button);
        return button;
    }
    private static TextBlock Label(string text) => new() { Text = text, Foreground = UiTheme.Muted, Margin = new Thickness(0, 5, 0, 4) };
    private static TextBlock Line(string text, bool strong = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Foreground = strong ? UiTheme.Ink : UiTheme.Muted,
        FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(0, 3, 0, 0)
    };
    private AiSuggestionMode SelectedMode => (AiSuggestionMode)((ComboBoxItem)_mode.SelectedItem!).Tag;

    private void ShowTerms(IReadOnlyList<AiVocabularyDimension> dimensions) =>
        _terms.Text = string.Join(Environment.NewLine, dimensions.Select(d => $"{d.Name}：{string.Join("，", d.Terms)}"));

    private AiVocabulary ReadVocabulary()
    {
        var dimensions = new List<AiVocabularyDimension>();
        var supplemental = new List<string>();
        foreach (var line in _terms.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = line.IndexOfAny(['：', ':']);
            if (separator == 0) throw new ArgumentException("词表的冒号前须填写维度名称。");
            var terms = line[(separator + 1)..].Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (separator < 0) supplemental.AddRange(terms);
            else dimensions.Add(new AiVocabularyDimension(line[..separator].Trim(), terms));
        }
        if (supplemental.Count > 0)
        {
            const string dimensionName = "自定义补充";
            var existing = dimensions.FindIndex(d => d.Name == dimensionName);
            if (existing < 0)
                dimensions.Add(new(dimensionName, supplemental.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()));
            else
                dimensions[existing] = new(dimensionName, dimensions[existing].Terms.Concat(supplemental)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        }
        return new AiVocabulary(dimensions, _prompt.Text);
    }

    private void SaveVocabulary()
    {
        try { _vocabularyStore.Save(ReadVocabulary()); _status.Text = "词表已保存。"; }
        catch (Exception ex) { _status.Text = $"保存词表失败：{ex.Message}"; }
    }

    private void RefreshHistory()
    {
        _history.Children.Clear();
        var batches = _store.GetAiBatches(_privacyMode);
        if (batches.Count == 0) { _history.Children.Add(Line("暂无可撤销的 AI 操作。")); return; }
        foreach (var batch in batches)
        {
            var row = new DockPanel { Margin = new Thickness(8), LastChildFill = true };
            var undo = ActionButton("撤销");
            DockPanel.SetDock(undo, Dock.Right);
            row.Children.Add(undo);
            var summary = Line($"{batch.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {(batch.Mode == AiSuggestionMode.Rename ? "重命名" : "标签与分组")} · {batch.ItemCount} 项", true);
            summary.Margin = UiTheme.InlineItemMargin;
            summary.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(summary);
            _history.Children.Add(new Border { Child = row, BorderBrush = UiTheme.Border, BorderThickness = new Thickness(0, 0, 0, 1) });
            undo.Click += async (_, _) =>
            {
                undo.IsEnabled = false;
                try
                {
                    var result = await _store.UndoAiBatchAsync(batch.Id, privacyMode: _privacyMode);
                    ReloadJobs(); LoadJob();
                    _selectionChanged |= batch.Mode == AiSuggestionMode.Rename && result.Restored > 0;
                    ClearResults(_selectionChanged ? "文件名已变化。关闭窗口后重新选择文件。" : "资料库已更新，可重新生成建议。");
                    RefreshHistory();
                    _status.Text = $"已撤销 {result.Restored} 项。" +
                        (result.Conflicts.Count == 0 ? "" : $" {result.Conflicts.Count} 项冲突：{string.Join("；", result.Conflicts)}");
                }
                catch (Exception ex) { _status.Text = $"撤销失败：{ex.Message}"; undo.IsEnabled = true; }
            };
        }
    }
}
