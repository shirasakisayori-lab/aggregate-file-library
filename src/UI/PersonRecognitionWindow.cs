using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FileLibrary.Core;

namespace FileLibrary.UI;

internal sealed class PersonRecognitionWindow : Window
{
    private sealed record ResultRow(PersonOccurrence Item, int? UnnamedNumber)
    {
        public int Category => Item.Match == PersonMatch.Suggested ? 3 :
            Item.ClusterId == null ? 4 : Item.ClusterName.Length == 0 ? 2 : 1;
        public string DisplayName => Item.ClusterName.Length != 0 ? Item.ClusterName :
            UnnamedNumber is { } number ? $"未命名 #{number}" : "未归组";
        public string Heading => Item.Match == PersonMatch.Suggested ? $"{DisplayName} · 疑似匹配" : DisplayName;
        public string FileDisplay => Item.FrameSeconds is { } seconds
            ? $"{Item.File.Name}  ·  {TimeSpan.FromSeconds(seconds):g}" : Item.File.Name;
    }

    private sealed class LatestProgress : IProgress<PersonScanProgress>
    {
        private PersonScanProgress? _latest;
        public PersonScanProgress? Read() => Volatile.Read(ref _latest);
        public void Report(PersonScanProgress value) => Volatile.Write(ref _latest, value);
    }

    private readonly LibraryStore _store;
    private PersonSelection? _initialSelection;
    private readonly Func<Task> _onApplied;
    private readonly long _privacyRevision;
    private readonly ComboBox _domain = new() { ItemsSource = new[] { "真人", "二次元角色" }, SelectedIndex = 0, MinWidth = 116 };
    private readonly CheckBox _recursive = new() { Content = "包含子目录" };
    private readonly CheckBox _remember = new() { Content = "记住此目录" };
    private readonly Button _start = Action("开始识别", primary: true);
    private readonly Button _cancel = Action("取消操作");
    private readonly Expander _modelHelp = new() { Header = "模型安装" };
    private readonly TextBox _modelPath = new() { IsReadOnly = true };
    private readonly TextBlock _modelFiles = Text("");
    private readonly ComboBox _resultKind = new()
    {
        ItemsSource = new[] { "全部结果", "已命名", "未命名", "疑似匹配", "未归组" }, SelectedIndex = 0, MinWidth = 104
    };
    private readonly ComboBox _quality = new()
    {
        ItemsSource = new[] { "全部画面", "最佳特写", "疑似模糊" }, SelectedIndex = 0, MinWidth = 104
    };
    private readonly TextBlock _counts = Text("", muted: true);
    private readonly TextBlock _status = Text("", muted: true, wrap: true);
    private readonly ProgressBar _progress = new() { Height = 4, Visibility = Visibility.Collapsed };
    private readonly ListBox _results = new() { SelectionMode = SelectionMode.Single };
    private readonly Image _emptyArtwork = UiIcons.Badge("person-empty", 58);
    private readonly ScrollViewer _detailsScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly StackPanel _details = new();
    private readonly Image _crop = new() { Height = 140, MaxWidth = 245, Stretch = Stretch.Uniform };
    private readonly TextBlock _metadata = Text("", wrap: true);
    private readonly TextBlock _parameters = Text("", muted: true, wrap: true);
    private readonly Expander _parameterDetails = new() { Header = "生成参数", Visibility = Visibility.Collapsed };
    private readonly TextBlock _selectionHint = Text("选择一条结果查看头像和画面质量。", muted: true, wrap: true);
    private readonly TextBox _name = new();
    private readonly Button _saveName = Action("保存名称");
    private readonly Button _confirm = Action("确认匹配");
    private readonly Button _ignore = Action("忽略");
    private readonly Button _tag = Action("应用标签");
    private readonly Button _group = Action("加入同名分组");
    private IReadOnlyList<ResultRow> _rows = [];
    private CancellationTokenSource? _read, _preview, _work;
    private int _modeVersion;
    private bool _loaded, _closed, _syncOptions;

    internal PersonRecognitionWindow(LibraryStore store, PersonSelection selection, string scopeLabel, Func<Task> onApplied)
    {
        _store = store;
        _initialSelection = selection;
        _onApplied = onApplied;
        _privacyRevision = store.PrivacyRevision;
        Title = "人物与角色识别";
        Width = 880;
        Height = 660;
        MinWidth = 680;
        MinHeight = 500;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        UiTheme.Install(this);
        Content = BuildLayout(scopeLabel);
        _recursive.Visibility = _remember.Visibility = selection is PersonFolder ? Visibility.Visible : Visibility.Collapsed;
        _recursive.IsChecked = selection is PersonFolder { IncludeSubfolders: true };
        _remember.ToolTip = "保存本次目录范围，之后仍需手动开始识别。取消勾选会保留上次记录。";
        UpdateModelHelp();
        UpdateControls();
        Loaded += async (_, _) =>
        {
            if (_loaded) return;
            _loaded = true;
            await ReadResultsAsync(readOptions: true);
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _work?.Cancel();
            ClearResults();
            _status.Text = "";
            _modelPath.Clear();
            _initialSelection = null;
            DataContext = null;
            Content = null;
        };
        _domain.SelectionChanged += async (_, _) =>
        {
            if (!_loaded || _closed) return;
            _modeVersion++;
            _work?.Cancel();
            _progress.Visibility = Visibility.Collapsed;
            ClearResults();
            UpdateModelHelp();
            await ReadResultsAsync(readOptions: true);
        };
        _recursive.Checked += OnRecursiveChanged;
        _recursive.Unchecked += OnRecursiveChanged;
        _quality.SelectionChanged += async (_, _) =>
        {
            if (_loaded && !_closed) await ReadResultsAsync();
        };
        _resultKind.SelectionChanged += (_, _) => { if (_loaded && !_closed) ShowRows(); };
        _results.SelectionChanged += async (_, _) => await ShowDetailsAsync();
        _start.Click += async (_, _) => await ScanAsync();
        _cancel.Click += (_, _) =>
        {
            _work?.Cancel();
            _status.Text = "正在停止…";
            UpdateControls();
        };
        _name.TextChanged += (_, _) => UpdateControls();
        _name.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter || !_saveName.IsEnabled) return;
            e.Handled = true;
            await ReviewAsync(_name.Text.Trim());
        };
        _saveName.Click += async (_, _) => await ReviewAsync(_name.Text.Trim());
        _confirm.Click += async (_, _) => await ReviewAsync();
        _ignore.Click += async (_, _) => await ReviewAsync(ignore: true);
        _tag.Click += async (_, _) => await ApplyAsync(asGroup: false);
        _group.Click += async (_, _) => await ApplyAsync(asGroup: true);
    }

    private RecognitionDomain Domain => _domain.SelectedIndex == 1 ? RecognitionDomain.AnimeCharacter : RecognitionDomain.RealPerson;
    private PersonSelection Selection => _initialSelection is PersonFolder folder
        ? folder with { IncludeSubfolders = _recursive.IsChecked == true } : _initialSelection!;
    private ResultRow? SelectedRow => _results.SelectedItem as ResultRow;
    private bool IsCurrent(RecognitionDomain domain) => !_closed && Domain == domain && _store.PrivacyRevision == _privacyRevision;

    private UIElement BuildLayout(string scopeLabel)
    {
        var root = new Grid { Margin = new Thickness(16, 12, 16, 12) };
        root.SetResourceReference(Panel.BackgroundProperty, UiTheme.CanvasTextureKey);
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new());
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var scope = Text(scopeLabel);
        scope.FontWeight = FontWeights.SemiBold;
        scope.FontSize = 16;
        scope.TextTrimming = TextTrimming.CharacterEllipsis;
        scope.ToolTip = scopeLabel;
        header.Children.Add(scope);
        var controls = Toolbar(_domain, _recursive, _remember, _start, _cancel);
        controls.Margin = new Thickness(0, 7, 0, 0);
        header.Children.Add(controls);
        var model = new StackPanel { Margin = new Thickness(12, 4, 0, 6) };
        UiTheme.FormatControl(_modelPath);
        model.Children.Add(_modelFiles);
        model.Children.Add(_modelPath);
        model.Children.Add(Text("下载地址和版本见发布包 tools/models/模型说明.md，或源码 docs/V080_RECOGNITION.md。", muted: true, wrap: true));
        _modelHelp.Content = model;
        header.Children.Add(_modelHelp);
        root.Children.Add(header);
        System.Windows.Automation.AutomationProperties.SetName(_domain, "识别模式");
        System.Windows.Automation.AutomationProperties.SetName(_modelPath, "本地模型目录");
        System.Windows.Automation.AutomationProperties.SetName(_resultKind, "结果分类");
        System.Windows.Automation.AutomationProperties.SetName(_quality, "画面质量");
        System.Windows.Automation.AutomationProperties.SetName(_results, "识别结果");
        System.Windows.Automation.AutomationProperties.SetName(_name, "人物或角色名称");

        var body = new Grid();
        body.ColumnDefinitions.Add(new() { MinWidth = 220 });
        body.ColumnDefinitions.Add(new() { Width = new GridLength(302), MinWidth = 260 });
        Grid.SetRow(body, 1);
        var left = new DockPanel { Margin = new Thickness(0, 0, 10, 0) };
        var filters = Toolbar(_resultKind, _quality);
        DockPanel.SetDock(filters, Dock.Top);
        left.Children.Add(filters);
        _counts.Margin = new Thickness(0, 0, 0, 5);
        DockPanel.SetDock(_counts, Dock.Top);
        left.Children.Add(_counts);
        _results.BorderBrush = UiTheme.Border;
        _results.Background = UiTheme.Surface;
        _results.Foreground = UiTheme.Ink;
        _results.ItemTemplate = ResultTemplate();
        VirtualizingPanel.SetIsVirtualizing(_results, true);
        VirtualizingPanel.SetVirtualizationMode(_results, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(_results, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(_results, ScrollBarVisibility.Disabled);
        _emptyArtwork.HorizontalAlignment = HorizontalAlignment.Center;
        _emptyArtwork.VerticalAlignment = VerticalAlignment.Center;
        _emptyArtwork.IsHitTestVisible = false;
        _emptyArtwork.Visibility = Visibility.Collapsed;
        left.Children.Add(new Grid { ClipToBounds = true, Children = { _results, _emptyArtwork } });
        body.Children.Add(left);

        _name.ToolTip = "保存名称会更新此人物或角色分组的名称。";
        _tag.ToolTip = _group.ToolTip = "只处理当前范围内该人物或角色的高置信度文件。";
        _parameterDetails.Content = _parameters;
        var editor = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(_saveName, Dock.Right);
        editor.Children.Add(_saveName);
        UiTheme.FormatControl(_name);
        editor.Children.Add(_name);
        _details.Children.Add(_crop);
        _details.Children.Add(_metadata);
        _details.Children.Add(_parameterDetails);
        _details.Children.Add(editor);
        _details.Children.Add(Toolbar(_confirm, _ignore));
        _details.Children.Add(Toolbar(_tag, _group));
        _details.Children.Add(Text("批量修改可在“AI 操作历史与撤销”中撤销。", muted: true, wrap: true));
        _detailsScroll.Content = new StackPanel { Margin = new Thickness(10, 7, 7, 8), Children = { _selectionHint, _details } };
        var inspector = new Border { BorderBrush = UiTheme.Border, BorderThickness = new Thickness(1), Child = _detailsScroll };
        Grid.SetColumn(inspector, 1);
        body.Children.Add(inspector);
        root.Children.Add(body);

        var status = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var close = Action("关闭");
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        status.Children.Add(close);
        _status.Margin = new Thickness(0, 4, 8, 0);
        status.Children.Add(new StackPanel { Children = { _progress, _status } });
        Grid.SetRow(status, 2);
        root.Children.Add(status);
        return root;
    }

    private static DataTemplate ResultTemplate()
    {
        var stack = new FrameworkElementFactory(typeof(StackPanel));
        stack.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 3, 4, 3));
        var title = new FrameworkElementFactory(typeof(TextBlock));
        title.SetBinding(TextBlock.TextProperty, new Binding(nameof(ResultRow.Heading)));
        title.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        var file = new FrameworkElementFactory(typeof(TextBlock));
        file.SetBinding(TextBlock.TextProperty, new Binding(nameof(ResultRow.FileDisplay)));
        file.SetValue(TextBlock.ForegroundProperty, UiTheme.Muted);
        foreach (var text in new[] { title, file })
        {
            text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            stack.AppendChild(text);
        }
        return new DataTemplate(typeof(ResultRow)) { VisualTree = stack };
    }

    private static TextBlock Text(string value, bool muted = false, bool wrap = false) => new()
    {
        Text = value, Foreground = muted ? UiTheme.Muted : UiTheme.Ink, FontSize = 13,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center
    };

    private static Button Action(string label, bool primary = false)
    {
        var button = new Button
        {
            Content = label, Background = primary ? UiTheme.Accent : UiTheme.Surface,
            Foreground = primary ? UiTheme.OnAccent : UiTheme.Ink,
            BorderBrush = primary ? UiTheme.Accent : UiTheme.Border, BorderThickness = new Thickness(1)
        };
        UiTheme.FormatControl(button);
        return button;
    }

    private static WrapPanel Toolbar(params Control[] controls)
    {
        var toolbar = new WrapPanel();
        foreach (var control in controls)
        {
            UiTheme.FormatControl(control, inWrapRow: true);
            toolbar.Children.Add(control);
        }
        return toolbar;
    }

    private void UpdateModelHelp()
    {
        _modelPath.Text = OnnxPersonRecognition.LocalModelDirectory(Domain, _store.DataDirectory);
        _modelFiles.Text = Domain == RecognitionDomain.RealPerson
            ? "将 det_10g.onnx 和 w600k_r50.onnx 放入同一目录。"
            : "将 head_detect_v2.0_s.onnx 和 ccip-caformer-24-randaug-pruned.onnx 放入同一目录。";
        _modelFiles.TextWrapping = TextWrapping.Wrap;
    }

    private void UpdateControls()
    {
        var item = SelectedRow?.Item;
        bool idle = !_closed && _work == null && _read == null;
        _start.IsEnabled = _loaded && idle;
        _cancel.IsEnabled = !_closed && _work is { IsCancellationRequested: false };
        _recursive.IsEnabled = _loaded && idle;
        _remember.IsEnabled = _loaded && idle;
        _quality.IsEnabled = _loaded && _read == null;
        _details.Visibility = item == null ? Visibility.Collapsed : Visibility.Visible;
        _selectionHint.Visibility = item == null ? Visibility.Visible : Visibility.Collapsed;
        _confirm.IsEnabled = idle && item is { Match: PersonMatch.Suggested };
        _name.IsEnabled = idle && item is { Match: not PersonMatch.Suggested };
        _saveName.IsEnabled = _name.IsEnabled && !string.IsNullOrWhiteSpace(_name.Text) && _name.Text.Trim() != item?.ClusterName;
        _ignore.IsEnabled = idle && item != null;
        _tag.IsEnabled = _group.IsEnabled = idle && item is { Match: PersonMatch.High, ClusterId: not null, ClusterName.Length: > 0 };
    }

    private async void OnRecursiveChanged(object sender, RoutedEventArgs e)
    {
        if (_loaded && !_closed && !_syncOptions) await ReadResultsAsync();
    }

    private void ClearResults()
    {
        _read?.Cancel();
        _read = null;
        ClearPreview();
        _results.ItemsSource = null;
        _emptyArtwork.Visibility = Visibility.Collapsed;
        _rows = [];
        _counts.Text = "";
    }

    private void ClearPreview()
    {
        _preview?.Cancel();
        _preview = null;
        _crop.Source = null;
        _crop.Visibility = Visibility.Collapsed;
        _metadata.Text = "";
        _name.Clear();
        _parameters.Text = "";
        _parameterDetails.Visibility = Visibility.Collapsed;
        _parameterDetails.IsExpanded = false;
    }

    private async Task ReadResultsAsync(bool readOptions = false, string? selectId = null, string? message = null)
    {
        if (_closed) return;
        selectId ??= SelectedRow?.Item.Id;
        ClearResults();
        var domain = Domain;
        var selection = Selection;
        var initialSelection = _initialSelection!;
        var quality = (PersonQualityFilter)_quality.SelectedIndex;
        using var work = new CancellationTokenSource();
        _read = work;
        var token = work.Token;
        _status.Text = message ?? "正在读取已有结果…";
        UpdateControls();
        try
        {
            var result = await Task.Run(() =>
            {
                var remembered = readOptions && initialSelection is PersonFolder folder ? _store.GetRememberedPersonFolder(folder, domain) : null;
                var scope = remembered ?? (readOptions ? initialSelection : selection);
                token.ThrowIfCancellationRequested();
                var unnamed = new Dictionary<string, int>();
                return (remembered, rows: _store.GetPersonOccurrences(scope, domain, quality, token)
                    .Select(item =>
                    {
                        if (item.ClusterId is not { } cluster || item.ClusterName.Length != 0) return new ResultRow(item, null);
                        if (!unnamed.TryGetValue(cluster, out int number))
                            unnamed.Add(cluster, number = unnamed.Count + 1);
                        return new ResultRow(item, number);
                    }).ToArray());
            }, token);
            if (token.IsCancellationRequested || !IsCurrent(domain)) return;
            if (readOptions)
            {
                _syncOptions = true;
                try
                {
                    _recursive.IsChecked = (result.remembered ?? _initialSelection as PersonFolder)?.IncludeSubfolders == true;
                    _remember.IsChecked = result.remembered != null;
                }
                finally { _syncOptions = false; }
            }
            _rows = result.rows;
            ShowRows(selectId);
            _status.Text = message ?? (_rows.Count == 0 ? "此范围暂无符合筛选的识别结果。" : "");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && IsCurrent(domain)) _status.Text = $"读取识别结果失败。{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_read, work)) _read = null;
            if (!_closed) UpdateControls();
        }
    }

    private void ShowRows(string? selectId = null)
    {
        selectId ??= SelectedRow?.Item.Id;
        var category = _resultKind.SelectedIndex;
        var visible = category == 0 ? _rows : _rows.Where(row => row.Category == category).ToArray();
        _results.ItemsSource = visible;
        _emptyArtwork.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _counts.Text = $"显示 {visible.Count:N0} 条 · 疑似匹配 {_rows.Count(row => row.Category == 3):N0} 条";
        if (selectId != null && visible.FirstOrDefault(row => row.Item.Id == selectId) is { } selected)
        {
            _results.SelectedItem = selected;
            _results.ScrollIntoView(selected);
        }
    }

    private async Task ShowDetailsAsync()
    {
        ClearPreview();
        UpdateControls();
        if (_closed || SelectedRow is not { } row) return;
        var item = row.Item;
        var domain = Domain;
        var scope = Selection;
        _name.Text = item.ClusterName;
        _metadata.Text = $"{row.FileDisplay}\n{row.Heading}\n清晰度 {item.Sharpness:P0} · 正面度 {item.PoseSymmetry:P0} · 画面占比 {item.AreaRatio:P0}";
        _detailsScroll.ScrollToTop();
        using var work = new CancellationTokenSource();
        _preview = work;
        var token = work.Token;
        try
        {
            var image = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                if (_store.ReadPersonCrop(scope, domain, item.Id) is not { Length: > 0 } bytes) return null;
                using var stream = new MemoryStream(bytes, writable: false);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 280;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }, token);
            if (token.IsCancellationRequested || !IsCurrent(domain)) return;
            _crop.Source = image;
            _crop.Visibility = image != null ? Visibility.Visible : Visibility.Collapsed;
            if (domain == RecognitionDomain.AnimeCharacter && item.File.Kind == "image")
            {
                var preview = await FilePreview.ReadAsync(item.File, token);
                if (token.IsCancellationRequested || !IsCurrent(domain) || string.IsNullOrWhiteSpace(preview.Parameters)) return;
                _parameters.Text = preview.Parameters;
                _parameterDetails.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileFormatException or
            Microsoft.Data.Sqlite.SqliteException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            if (!token.IsCancellationRequested && IsCurrent(domain)) _metadata.Text += "\n无法读取此头像或预览。";
        }
        finally { if (ReferenceEquals(_preview, work)) _preview = null; }
    }

    private async Task ScanAsync()
    {
        if (_closed || _work != null || _read != null) return;
        var domain = Domain;
        var selection = Selection;
        bool remember = selection is PersonFolder && _remember.IsChecked == true;
        var progress = new LatestProgress();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) =>
        {
            if (!IsCurrent(domain) || _work is not { IsCancellationRequested: false } || progress.Read() is not { } current) return;
            _progress.IsIndeterminate = false;
            _progress.Maximum = Math.Max(1, current.Total);
            _progress.Value = current.Done;
            _status.Text = current.FileName.Length == 0 ? "正在整理识别结果…" : $"识别 {current.Done:N0} / {current.Total:N0} · {current.FileName}";
        };
        _progress.Value = 0;
        _progress.IsIndeterminate = true;
        _progress.Visibility = Visibility.Visible;
        timer.Start();
        try
        {
            await RunWorkAsync("正在载入本地模型…", async token =>
            {
                using var engine = OnnxPersonRecognition.Open(domain, _store.DataDirectory, _store.VideoTools, token);
                var report = await _store.RunPersonScanAsync(selection, engine, remember, progress, token).ConfigureAwait(false);
                return $"共 {report.Total:N0} 个文件 · 新识别 {report.Processed:N0} · 复用 {report.Reused:N0} · 未检测到 {report.NoFace:N0} · 失败 {report.Failed:N0}";
            });
        }
        finally
        {
            timer.Stop();
            _progress.Visibility = Visibility.Collapsed;
        }
    }

    private async Task ReviewAsync(string? name = null, bool ignore = false)
    {
        if (SelectedRow is not { } row) return;
        var domain = Domain;
        var scope = Selection;
        await RunWorkAsync("正在更新识别结果…", async token =>
        {
            await _store.ReviewPersonOccurrenceAsync(scope, domain, row.Item.Id, name, ignore, token).ConfigureAwait(false);
            return ignore ? "已忽略这条结果。" : name != null ? "已保存名称。" : "已确认匹配。";
        }, row.Item.Id);
    }

    private async Task ApplyAsync(bool asGroup)
    {
        if (SelectedRow?.Item is not { ClusterId: { } clusterId } item) return;
        var domain = Domain;
        var scope = Selection;
        var action = asGroup ? "加入同名分组" : "添加标签";
        if (MessageBox.Show(this, $"为当前范围内“{item.ClusterName}”的高置信度文件{action}？\n可在“AI 操作历史与撤销”中撤销。",
                action, MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await RunWorkAsync("正在更新资料库…", async token =>
        {
            var batch = await _store.ApplyPersonClusterAsync(scope, domain, clusterId, asGroup, token).ConfigureAwait(false);
            return batch == null ? "没有需要更新的文件。" : $"已更新 {batch.ItemCount:N0} 个文件。可在“AI 操作历史与撤销”中撤销。";
        }, item.Id, refreshLibrary: true);
    }

    private async Task RunWorkAsync(string pending, Func<CancellationToken, Task<string>> run, string? selectId = null, bool refreshLibrary = false)
    {
        if (_closed || _work != null || _read != null) return;
        var domain = Domain;
        var modeVersion = _modeVersion;
        using var work = new CancellationTokenSource();
        _work = work;
        var token = work.Token;
        string message;
        _status.Text = pending;
        UpdateControls();
        try
        {
            message = await Task.Run(() => run(token), token);
            if (refreshLibrary && !token.IsCancellationRequested && IsCurrent(domain) && modeVersion == _modeVersion)
                await _onApplied();
        }
        catch (OperationCanceledException)
        {
            message = "操作已停止，已保存的结果仍可查看。";
        }
        catch (FileNotFoundException ex)
        {
            message = ex.Message;
            if (!token.IsCancellationRequested && IsCurrent(domain) && modeVersion == _modeVersion) _modelHelp.IsExpanded = true;
        }
        catch (Exception ex) { message = $"操作未完成。{ex.Message}"; }
        finally { _work = null; }
        if (_closed) return;
        if (IsCurrent(domain) && modeVersion == _modeVersion) await ReadResultsAsync(selectId: selectId, message: message);
        else UpdateControls();
    }
}
