using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Documents;
using System.Windows.Threading;
using FileLibrary.Core;
using Microsoft.Win32;

namespace FileLibrary.UI;

public sealed partial class MainWindow : Window
{
    private const string ListNameTag = "file-name", TileNameTag = "tile-file-name", TilePreviewTag = "tile-preview";
    private const double ListRowHeight = 40;
    private const int InstantFullLoadLimit = 5000;
    private static Brush Ink => UiTheme.Ink;
    private static Brush Muted => UiTheme.Muted;
    private static Brush Accent => UiTheme.Accent;
    private static Brush Surface => UiTheme.Surface;
    private static Brush CanvasColor => UiTheme.Canvas;
    private readonly LibraryStore _store;
    private readonly bool _demo;
    private readonly TreeView _tree = new();
    private readonly TextBox _query = new();
    private readonly ComboBox _scopeMode = new();
    private readonly ComboBox _kind = new();
    private readonly TextBox _extension = new();
    private readonly ComboBox _source = new();
    private readonly ComboBox _sort = new();
    private readonly CheckBox _online = new();
    private readonly CheckBox _hideDotfiles = new()
    {
        Content = "隐藏点文件 (.*)", VerticalAlignment = VerticalAlignment.Center,
        ToolTip = "隐藏名称以点开头的文件和文件夹"
    };
    private readonly CheckBox _hideDiscStructure = new()
    {
        Content = "隐藏蓝光/DVD碎片 (BDMV)", VerticalAlignment = VerticalAlignment.Center,
        ToolTip = "隐藏 BDMV/CLIPINF、PLAYLIST、BACKUP、CERTIFICATE 等蓝光与 DVD 导航控制碎片文件"
    };
    private readonly ComboBox _duration = new();
    private readonly ComboBox _resolution = new();
    private readonly ComboBox _watch = new();
    private readonly CheckBox _favorites = new() { Content = "仅收藏" };
    private readonly WrapPanel _videoFilters = new();
    private readonly ResultList _results = new() { SelectionMode = SelectionMode.Extended, FocusVisualStyle = null };
    private readonly StackPanel _breadcrumb = new() { Orientation = Orientation.Horizontal };
    private readonly ScrollViewer _breadcrumbScroll = new();
    private readonly Button _back;
    private readonly Button _forward;
    private readonly TextBlock _scopeHint = new();
    private readonly TextBlock _count = new();
    private readonly TextBlock _status = new();
    private readonly StackPanel _detail = new();
    private readonly StackPanel _detailTags = new();
    private readonly StackPanel _welcome = new();
    private readonly UiSettingsStore _settings;
    private UiPreferences _preferences;
    private readonly ComboBox _viewChoice = new();
    private readonly Button _cancelRefresh;
    private ColumnDefinition? _navColumn;
    private ColumnDefinition? _navSplitterColumn;
    private ColumnDefinition? _inspectorColumn;
    private ColumnDefinition? _inspectorSplitterColumn;
    private UIElement? _navPanel;
    private UIElement? _navSplitter;
    private UIElement? _inspectorPanel;
    private UIElement? _inspectorSplitter;
    private readonly BulkObservableCollection<FileRow> _rows = new();
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private long _searchScheduled;
    private string[] _highlightTerms = [];
    private readonly ThumbnailCache _thumbs;
    private CancellationTokenSource? _searchCancel;
    private CancellationTokenSource? _scanCancel;
    private bool _updatingSourceScope;
    private CancellationTokenSource _thumbnailCancel = new();
    private Scope _scope = new("全部文件", null, null, null);
    private int _total;
    private string _activeView = "";
    private bool _loadingTree;
    private bool _changingScopeMode;
    private bool _scopeModeManual;
    private bool _applyingScope;
    private IReadOnlyList<LibraryNode> _navigationNodes = [];
    private IReadOnlyList<SourceRoot> _navigationSources = [];
    private IReadOnlyList<FileGroup> _navigationGroups = [];

    public MainWindow(LibraryStore store, bool demo = false) : this(store, demo, null) { }

    private MainWindow(LibraryStore store, bool demo, MainWindow? main)
    {
        _store = store;
        _demo = demo;
        _main = main;
        _settings = new UiSettingsStore(store.DataDirectory);
        _preferences = _settings.Load();
        _hideDotfiles.IsChecked = _preferences.HideDotfiles;
        _hideDiscStructure.IsChecked = _preferences.HideDiscStructure;
        _back = NavigationButton("后退", "Alt+←", back: true, () => _ = NavigateHistory(back: true));
        _forward = NavigationButton("前进", "Alt+→", back: false, () => _ = NavigateHistory(back: false));
        if (main is null) UiTheme.Apply(_preferences.ThemeId);
        _thumbs = main?._thumbs ?? new ThumbnailCache(store.DataDirectory, store.VideoTools,
            _preferences.ImageCacheMegabytes, _preferences.VideoCacheMegabytes);
        _privacyLock = main?._privacyLock ?? new PrivacyEntryLock(store.DataDirectory);
        _cancelRefresh = Button("取消刷新", () => _scanCancel?.Cancel());
        _cancelRefresh.Visibility = Visibility.Collapsed;
        FormatSingleLine(_cancelRefresh);
        Title = demo ? "聚合文件库 · 演示库" : "聚合文件库";
        Width = 1380;
        Height = 850;
        MinWidth = 1000;
        MinHeight = 640;
        Background = CanvasColor;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 13;
        Foreground = Ink;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UiTheme.Install(this);
        var iconPath = Path.Combine(AppContext.BaseDirectory, "assets", "app-icon.ico");
        if (File.Exists(iconPath))
        {
            var icon = BitmapFrame.Create(new Uri(iconPath), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Icon = icon;
            // Windows 11 can cache a generic taskbar icon while the window is starting.
            ContentRendered += (_, _) => Dispatcher.InvokeAsync(() =>
            {
                Icon = null;
                Icon = icon;
            }, DispatcherPriority.ApplicationIdle);
        }
        Content = BuildLayout();
        InstallPrivacyMode();
        var privacyVisibility = DependencyPropertyDescriptor.FromProperty(VisibilityProperty, typeof(TextBlock));
        privacyVisibility.AddValueChanged(_privacyHeader, OnPrivacyHeaderVisibilityChanged);
        _operationToastTimer.Tick += FadeOperationToast;
        foreach (var mode in new[] { "large", "compact" })
        {
            if (!_rowStyles.ContainsKey(mode)) _rowStyles[mode] = BuildRowStyle(mode);
            if (!_tileTemplates.ContainsKey(mode)) _tileTemplates[mode] = TileTemplate(mode == "large");
        }
        if (!_rowStyles.ContainsKey("list")) _rowStyles["list"] = BuildRowStyle("list");
        _searchDelay.Tick += (_, _) => { _searchDelay.Stop(); _ = SearchAsync(); };
        Loaded += (_, _) =>
        {
            RebuildTree();
            if (_initialWindowScope is { } initial) SelectTreeScope(initial);
            if (ShowActivated) FocusSearchBox();
            _ = SearchAsync();
        };
        PreviewKeyDown += OnNavigationKeyDown;
        KeyDown += OnResultShortcutFallback;
        PreviewMouseDown += OnNavigationMouseDown;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                CloseTileHoverPreview();
                HideOperationToast();
            }
            if (IsLoaded && !IsVisible && _privacyMode) SetPrivacyMode(false);
            if (!IsLoaded || !IsVisible || !_refreshOnShow) return;
            _refreshOnShow = false;
            RebuildTree();
            _ = SearchAsync();
        };
        Deactivated += (_, _) => { _externalPreview.Forget(); CloseTileHoverPreview(); };
        Closed += (_, _) =>
        {
            privacyVisibility.RemoveValueChanged(_privacyHeader, OnPrivacyHeaderVisibilityChanged);
            HideOperationToast();
            _searchDelay.Stop();
            _searchCancel?.Cancel();
            _scanCancel?.Cancel();
            _thumbnailCancel.Cancel();
            _thumbnailCancel.Dispose();
            _detailCancel?.Cancel();
            ClearSubfolderCards();
        };
    }

    public void NotifyBackgroundScan(ScanReport report)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(() => NotifyBackgroundScan(report)));
            return;
        }
        if (!IsLoaded) return;
        RefreshLocalAudioInbox();
        if (!_store.GetVisibleSources(_privacyMode).Any(source => source.Id == report.SourceId)) return;
        bool treeUnchanged = report is { Added: 0, Updated: 0, Removed: 0 } &&
            _navigationSources.Any(source => source.Id == report.SourceId && source.Status == report.Status);
        if (treeUnchanged && !report.VideoMetadataChanged) return;
        if (!IsVisible) { _refreshOnShow = true; return; }
        if (!treeUnchanged)
        {
            var currentStatus = _status.Text;
            RebuildTree();
            _status.Text = _scanCancel != null || _updatingSourceScope ? currentStatus :
                $"后台更新 · {report.Status} · 当前空间 {_store.GetVisibleSources(_privacyMode).FirstOrDefault(source => source.Id == report.SourceId)?.FileCount ?? 0:N0} 个文件";
        }
        _ = SearchAsync();
    }


    private static TextBlock Text(string value, double size = 13, Brush? color = null, FontWeight? weight = null) =>
        new() { Text = value, FontSize = size, Foreground = color ?? Ink, FontWeight = weight ?? FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private static Button Button(string label, Action? click = null, bool primary = false, string? icon = null)
    {
        var b = new Button { Content = label, Background = primary ? UiTheme.Accent : Surface,
            Foreground = primary ? UiTheme.OnAccent : Ink, BorderBrush = primary ? UiTheme.Accent : UiTheme.Border, BorderThickness = new Thickness(1), Cursor = Cursors.Hand };
        FormatSingleLine(b);
        if (icon != null)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var glyph = UiIcons.View(icon, b.Foreground, 15);
            glyph.Margin = new Thickness(0, 0, 5, 0);
            content.Children.Add(glyph);
            content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            b.Content = content;
        }
        System.Windows.Automation.AutomationProperties.SetName(b, label);
        if (click != null) b.Click += (_, _) => click();
        return b;
    }
    private static Border Pane(UIElement child, Thickness padding, Thickness border) => new() { Child = child, Background = Surface, Padding = padding, BorderBrush = UiTheme.Border, BorderThickness = border };
    private static void FormatSingleLine(Control control) => UiTheme.FormatControl(control);

    private static void Add(Panel panel, UIElement item, double? width = null)
    {
        if (item is Control control) UiTheme.FormatControl(control, inWrapRow: panel is WrapPanel);
        if (width.HasValue && item is FrameworkElement element) element.Width = width.Value;
        panel.Children.Add(item);
    }

    private sealed class SearchFilterPanel(ComboBox kind, ComboBox sort) : WrapPanel
    {
        protected override Size ArrangeOverride(Size finalSize)
        {
            double extraWidth = finalSize.Width - InternalChildren.Cast<UIElement>().Sum(child => child.DesiredSize.Width);
            if (extraWidth <= 0) return base.ArrangeOverride(finalSize);

            double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            double kindExtra = Math.Round(extraWidth * scale / 2) / scale;
            double left = 0;
            foreach (UIElement child in InternalChildren)
            {
                if (child.Visibility == Visibility.Collapsed) continue;
                double width = child.DesiredSize.Width;
                if (child == kind) width += kindExtra;
                if (child == sort) width += extraWidth - kindExtra;
                child.Arrange(new Rect(left, 0, width, finalSize.Height));
                left += width;
            }
            return finalSize;
        }
    }

    private UIElement BuildLayout()
    {
        var root = new Grid();
        root.SetResourceReference(Panel.BackgroundProperty, UiTheme.CanvasTextureKey);
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var header = new Grid();
        header.SetResourceReference(Panel.BackgroundProperty, UiTheme.CanvasTextureKey);
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var navigation = new Grid
        {
            Margin = new Thickness(12, 6, 12, 6),
            VerticalAlignment = VerticalAlignment.Center
        };
        navigation.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        navigation.ColumnDefinitions.Add(new ColumnDefinition());
        navigation.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var historyButtons = new StackPanel { Orientation = Orientation.Horizontal };
        historyButtons.Children.Add(_back);
        historyButtons.Children.Add(_forward);
        navigation.Children.Add(historyButtons);
        _breadcrumb.VerticalAlignment = VerticalAlignment.Center;
        _breadcrumbScroll.Content = _breadcrumb;
        _breadcrumbScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
        _breadcrumbScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        _breadcrumbScroll.Focusable = false;
        _breadcrumbScroll.VerticalAlignment = VerticalAlignment.Center;
        _breadcrumbScroll.PreviewMouseWheel += (_, e) =>
        {
            if (_breadcrumbScroll.ScrollableWidth <= 0) return;
            _breadcrumbScroll.ScrollToHorizontalOffset(_breadcrumbScroll.HorizontalOffset - e.Delta);
            e.Handled = true;
        };
        Grid.SetColumn(_breadcrumbScroll, 1);
        navigation.Children.Add(_breadcrumbScroll);
        AttachEditableBreadcrumb(navigation);
        _scopeHint.FontSize = 12;
        _scopeHint.Foreground = Muted;
        _scopeHint.Margin = new Thickness(8, 0, 0, 0);
        _scopeHint.MaxWidth = 175;
        _scopeHint.VerticalAlignment = VerticalAlignment.Center;
        _scopeHint.TextTrimming = TextTrimming.CharacterEllipsis;
        _scopeHint.SetBinding(ToolTipProperty, new Binding(nameof(TextBlock.Text)) { Source = _scopeHint });
        Grid.SetColumn(_scopeHint, 2);
        navigation.Children.Add(_scopeHint);
        header.Children.Add(navigation);

        var headActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 5, 8, 5)
        };
        Add(headActions, Button("导航", () => SetNavigationVisible(!_preferences.NavigationVisible), icon: "navigation"));
        Add(headActions, Button("详情", () => SetInspectorVisible(!_preferences.InspectorVisible), icon: "inspector"));
        Add(headActions, Button("待整理", ShowAudioInbox, icon: "audio"));
        Add(headActions, Button("更多", () => ShowMainMenu(headActions), icon: "more"));
        Add(headActions, Button("设置", ShowSettings, icon: "settings"));
        Grid.SetColumn(headActions, 1);
        header.Children.Add(headActions);
        root.Children.Add(Pane(header, new Thickness(0), new Thickness(0, 0, 0, 1)));

        var body = new Grid { Background = Surface };
        _navColumn = new ColumnDefinition { Width = new GridLength(230), MinWidth = 160 };
        _navSplitterColumn = new ColumnDefinition { Width = new GridLength(4) };
        _inspectorSplitterColumn = new ColumnDefinition { Width = new GridLength(4) };
        _inspectorColumn = new ColumnDefinition { Width = new GridLength(280), MinWidth = 210 };
        body.ColumnDefinitions.Add(_navColumn);
        body.ColumnDefinitions.Add(_navSplitterColumn);
        body.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = 300 });
        body.ColumnDefinitions.Add(_inspectorSplitterColumn);
        body.ColumnDefinitions.Add(_inspectorColumn);
        Grid.SetRow(body, 1); root.Children.Add(body);

        var sidebar = new DockPanel();
        var sidebarHead = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        BuildPrivacyNavigation(sidebarHead);
        BuildOrganizationNavigation(sidebarHead);
        DockPanel.SetDock(sidebarHead, Dock.Top); sidebar.Children.Add(sidebarHead);
        _tree.BorderThickness = new Thickness(0); _tree.Background = Brushes.Transparent; _tree.FontSize = 13; _tree.Tag = true;
        _tree.SelectedItemChanged += (_, _) => SelectScope();
        _tree.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (_scopeMode.SelectedIndex != 0) return;
            for (var target = e.OriginalSource as DependencyObject; target != null && target != _tree; target = ParentOf(target))
            {
                if (target is ToggleButton) break;
                if (target is not TreeViewItem item) continue;
                if (item.IsSelected && item.Tag is TreeTag { Scope: { Saved: null } }) SelectScope();
                break;
            }
        };
        _tree.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
            SelectScope();
            e.Handled = true;
        };
        _tree.AllowDrop = true;
        _tree.PreviewDragOver += OnTreeDragOver;
        _tree.PreviewDrop += OnTreeDrop;
        _tree.PreviewMouseRightButtonDown += (_, e) =>
        {
            for (var target = e.OriginalSource as DependencyObject; target != null; target = ParentOf(target))
            {
                if (target is TreeViewItem item) { item.IsSelected = true; break; }
                if (target == _tree) break;
            }
        };
        sidebar.Children.Add(_tree);
        var navPane = Pane(sidebar, new Thickness(10, 10, 10, 11), new Thickness(0, 0, 1, 0));
        navPane.SetResourceReference(Border.BackgroundProperty, UiTheme.CanvasTextureKey);
        _navPanel = navPane;
        Grid.SetColumn(_navPanel, 0); body.Children.Add(_navPanel);
        _navSplitter = new GridSplitter { Width = 4, HorizontalAlignment = HorizontalAlignment.Stretch, Background = UiTheme.Border, ResizeBehavior = GridResizeBehavior.PreviousAndNext };
        Grid.SetColumn(_navSplitter, 1); body.Children.Add(_navSplitter);

        var center = new Grid();
        center.SetResourceReference(Panel.BackgroundProperty, UiTheme.CanvasTextureKey);
        center.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        center.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        center.RowDefinitions.Add(new RowDefinition());
        center.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        center.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        const double scopeViewWidth = 100, checkActionWidth = 76;
        var searchPanel = new StackPanel { Margin = new Thickness(12, 10, 12, 3) };
        var toolbar = new Grid();
        var gap = new GridLength(UiTheme.InlineItemMargin.Right);
        toolbar.ColumnDefinitions.Add(new ColumnDefinition());
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = gap });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(checkActionWidth) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = gap });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(scopeViewWidth) });
        toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        toolbar.RowDefinitions.Add(new RowDefinition { Height = gap });
        toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _scopeMode.ItemsSource = new[] { "全库搜索", "当前范围" };
        _scopeMode.SelectedIndex = 1; _scopeMode.Width = scopeViewWidth;
        _scopeMode.SelectionChanged += (_, _) =>
        {
            if (!_changingScopeMode && IsLoaded) _scopeModeManual = true;
            if (_applyingScope) return;
            Location? previous = null;
            if (_scopeMode.SelectedIndex == 0 && _scope.UnavailableLabel != null)
            {
                if (_presentedLocation is { } presented && ScopeKey(presented.Scope) == ScopeKey(_scope))
                    previous = CaptureLocation(presented);
                var all = (TreeViewItem)_tree.Items[0];
                _loadingTree = true;
                try
                {
                    all.IsSelected = true;
                    _scope = ((TreeTag)all.Tag).Scope!;
                    RemoveUnavailableTreeItem();
                }
                finally { _loadingTree = false; }
            }
            SetSourceFilter(_source.SelectedItem is SourceChoice { Locked: false } filter &&
                (_scopeMode.SelectedIndex != 0 || !filter.Missing) ? filter.Id : null);
            UpdateScopeHint();
            UpdateBreadcrumb();
            if (previous != null) RememberNavigation(previous, previous);
            DebounceSearch();
        };
        System.Windows.Automation.AutomationProperties.SetName(_includeSubfolders, "含子目录");
        _includeSubfolders.Width = checkActionWidth;
        _includeSubfolders.Checked += OnIncludeSubfoldersChanged;
        _includeSubfolders.Unchecked += OnIncludeSubfoldersChanged;
        var searchBox = new Grid();
        var searchLabel = UiIcons.View("search", Muted);
        searchLabel.Margin = new Thickness(10, 0, 0, 0);
        searchLabel.HorizontalAlignment = HorizontalAlignment.Left;
        searchLabel.IsHitTestVisible = false;
        _query.FontSize = 13; _query.BorderBrush = UiTheme.Border;
        FormatSingleLine(_query);
        _query.Margin = new Thickness(0);
        _query.Padding = new Thickness(30, 2, 10, 2);
        FormatSingleLine(_scopeMode);
        _scopeMode.Margin = new Thickness(0);
        System.Windows.Automation.AutomationProperties.SetName(_query, "搜索文件");
        _query.ToolTip = "搜索文件名、路径、分类、来源、标签与音频信息；多词同时匹配，双引号查短语，-词排除";
        _query.TextChanged += (_, _) =>
        {
            if (_sortFollowsQuery) SetSort(string.IsNullOrWhiteSpace(_query.Text) ? 1 : 0, false);
            if (!_scopeModeManual && _scope.GroupId == null)
            {
                _changingScopeMode = true;
                _scopeMode.SelectedIndex = string.IsNullOrWhiteSpace(_query.Text) ? 1 : 0;
                _changingScopeMode = false;
            }
            DebounceSearch();
        };
        _query.PreviewKeyDown += OnSearchKeyDown;
        searchBox.Children.Add(_query);
        searchBox.Children.Add(searchLabel);
        toolbar.Children.Add(searchBox);
        Grid.SetColumn(_includeSubfolders, 2);
        toolbar.Children.Add(_includeSubfolders);
        Grid.SetColumn(_scopeMode, 4);
        toolbar.Children.Add(_scopeMode);
        var filterLine = new SearchFilterPanel(_kind, _sort);
        System.Windows.Automation.AutomationProperties.SetName(filterLine, "文件筛选");
        _kind.ItemsSource = new[] { "全部类型", "图片", "音频", "视频", "文档", "其他" }; _kind.SelectedIndex = 0; _kind.MinWidth = 98; _kind.SelectionChanged += (_, _) =>
        {
            _videoFilters.Visibility = _kind.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
            if (_applyingScope || _loadingTree) return;
            SubmitSearch();
        };
        _extension.Width = 82; _extension.ToolTip = "扩展名，如 .png"; _extension.TextChanged += (_, _) => DebounceSearch();
        System.Windows.Automation.AutomationProperties.SetName(_extension, "扩展名");
        _source.Width = 124; _source.DisplayMemberPath = "Name"; _source.SelectedValuePath = "Id";
        System.Windows.Automation.AutomationProperties.SetName(_source, "来源筛选");
        _source.SelectionChanged += (_, _) =>
        {
            if (_applyingScope || _loadingTree) return;
            UpdateBreadcrumb();
            UpdateScopeHint();
            DebounceSearch();
        };
        _sort.ItemsSource = new[] { "相关度", "名称（自然序）", "修改时间", "创建时间", "大小", "类型", "来源 / 路径" };
        _sort.SelectedIndex = 1; _sort.MinWidth = 140;
        _sort.SelectionChanged += (_, _) =>
        {
            if (!_settingSort)
            {
                _sortFollowsQuery = false;
                SetSort(_sort.SelectedIndex, SortDefaultsDescending(_sort.SelectedIndex));
            }
            DebounceSearch();
        };
        _direction.ItemsSource = new[] { "升序", "降序" }; _direction.SelectedIndex = 0; _direction.Width = 72;
        _direction.SelectionChanged += (_, _) => DebounceSearch();
        _online.Content = "仅在线"; _online.VerticalAlignment = VerticalAlignment.Center; _online.Checked += (_, _) => DebounceSearch(); _online.Unchecked += (_, _) => DebounceSearch();
        _duration.ItemsSource=new[]{"全部时长","5 分钟以内","5–30 分钟","30 分钟及以上","信息未知"};_duration.SelectedIndex=0;_duration.Width=126;
        _resolution.ItemsSource=new[]{"全部分辨率","低于 720p","720p–1080p 以下","1080p 及以上","2160p 及以上"};_resolution.SelectedIndex=0;_resolution.Width=142;
        _watch.ItemsSource=new[]{"全部观看状态","未标记","待看","已看"};_watch.SelectedIndex=0;_watch.Width=114;
        _videoFilters.Visibility=Visibility.Collapsed;
        foreach(var combo in new[]{_duration,_resolution,_watch})combo.SelectionChanged+=(_,_)=>DebounceSearch();
        _favorites.Checked+=(_,_)=>DebounceSearch();_favorites.Unchecked+=(_,_)=>DebounceSearch();
        foreach (var e in new[] { _duration, _resolution, _watch })
        {
            FormatSingleLine(e);
            e.Margin = new Thickness(0, 0, 6, 4);
            _videoFilters.Children.Add(e);
        }
        var advancedFilters = new StackPanel { Margin = new Thickness(8, 4, 0, 0) };
        var secondaryFilters = new WrapPanel();
        _hideDotfiles.Checked += OnHideDotfilesChanged;
        _hideDotfiles.Unchecked += OnHideDotfilesChanged;
        _hideDiscStructure.Checked += OnHideDiscStructureChanged;
        _hideDiscStructure.Unchecked += OnHideDiscStructureChanged;
        foreach (var e in new FrameworkElement[]
        {
            FilterLabel("来源"), _source, FilterLabel("扩展名"), _extension, _online, _hideDotfiles, _hideDiscStructure,
            Button("清除筛选", ClearFilters), Button("保存智能列表", SaveSmartSearch)
        })
        {
            if (e is Control control) FormatSingleLine(control);
            e.Margin = new Thickness(0, 0, 6, 4);
            secondaryFilters.Children.Add(e);
        }
        advancedFilters.Children.Add(secondaryFilters); advancedFilters.Children.Add(_videoFilters);
        BuildTagFilters(advancedFilters);
        advancedFilters.SetBinding(VisibilityProperty, new Binding(nameof(ToggleButton.IsChecked))
            { Source = _advancedFilters, Converter = new BooleanToVisibilityConverter() });
        var refreshSelected = Button("刷新", RefreshSelected, icon: "refresh");
        var refreshAll = Button("全部刷新", RefreshAll);
        var hideDuringRefresh = new DataTrigger
        {
            Binding = new Binding(nameof(Visibility)) { Source = _cancelRefresh },
            Value = Visibility.Visible
        };
        hideDuringRefresh.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        var refreshAllStyle = new Style(typeof(Button), (Style)FindResource(typeof(Button)));
        refreshAllStyle.Triggers.Add(hideDuringRefresh);
        refreshAll.Style = refreshAllStyle;
        _viewChoice.ItemsSource = new[] { "自动视图", "大图", "紧凑图", "详细列表" };
        _viewChoice.Width = scopeViewWidth;
        FormatSingleLine(_viewChoice);
        _viewChoice.Margin = new Thickness(0);
        _viewChoice.VerticalAlignment = VerticalAlignment.Top;
        _viewChoice.SelectedIndex = _preferences.ViewMode switch { "large" => 1, "compact" => 2, "list" => 3, _ => 0 };
        _viewChoice.SelectionChanged += (_, _) => { if (IsLoaded) SetViewMode(_viewChoice.SelectedIndex switch { 1 => "large", 2 => "compact", 3 => "list", _ => "auto" }); };
        var resultMenu = Button("操作", icon: "more");
        resultMenu.Width = checkActionWidth;
        resultMenu.Click += (_, _) => ShowResultActions(resultMenu);
        foreach (var element in new FrameworkElement[] { _kind, _sort, _direction, _favorites, _advancedFilters, refreshSelected,
            refreshAll, _cancelRefresh })
        {
            if (element is Control control) FormatSingleLine(control);
            if (element is ButtonBase button) button.Padding = new Thickness(8, 2, 8, 2);
            element.Margin = UiTheme.ToolbarItemMargin;
            element.VerticalAlignment = VerticalAlignment.Center;
            filterLine.Children.Add(element);
        }
        resultMenu.Margin = new Thickness(0);
        resultMenu.VerticalAlignment = VerticalAlignment.Top;
        // The filters' last trailing margin occupies the first gap column.
        Grid.SetRow(filterLine, 2);
        Grid.SetColumnSpan(filterLine, 2);
        toolbar.Children.Add(filterLine);
        Grid.SetRow(resultMenu, 2);
        Grid.SetColumn(resultMenu, 2);
        toolbar.Children.Add(resultMenu);
        Grid.SetRow(_viewChoice, 2);
        Grid.SetColumn(_viewChoice, 4);
        toolbar.Children.Add(_viewChoice);
        searchPanel.Children.Add(toolbar);
        searchPanel.Children.Add(advancedFilters);
        center.Children.Add(searchPanel);
        _subfolderScroll.Content = _subfolderPanel;
        Grid.SetRow(_subfolderScroll, 1); center.Children.Add(_subfolderScroll);
        var resultGrid = new Grid();
        _results.ItemsSource = _rows;
        AttachResultActions();
        _results.PreviewMouseWheel += OnTileZoom;
        _results.SetResourceReference(Control.BackgroundProperty, UiTheme.CanvasTextureKey);
        _results.BorderBrush = UiTheme.Border; _results.BorderThickness = new Thickness(0, 1, 0, 0);
        VirtualizingPanel.SetIsVirtualizing(_results, true); VirtualizingPanel.SetVirtualizationMode(_results, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(_results, ScrollUnit.Pixel);
        VirtualizingPanel.SetCacheLengthUnit(_results, VirtualizationCacheLengthUnit.Page);
        VirtualizingPanel.SetCacheLength(_results, new VirtualizationCacheLength(.25));
        ScrollViewer.SetCanContentScroll(_results, true);
        ApplyView();
        resultGrid.Children.Add(_results);
        _welcome.HorizontalAlignment = HorizontalAlignment.Center; _welcome.VerticalAlignment = VerticalAlignment.Center; _welcome.MaxWidth = 420;
        _welcome.Margin = new Thickness(12);
        resultGrid.Children.Add(_welcome);
        var resultFocus = new Border
        {
            Name = "ResultFocusLine", Height = 2, VerticalAlignment = VerticalAlignment.Top,
            Background = UiTheme.Accent, IsHitTestVisible = false
        };
        resultFocus.SetBinding(VisibilityProperty, new Binding(nameof(IsKeyboardFocusWithin))
        {
            Source = _results, Converter = new BooleanToVisibilityConverter()
        });
        resultGrid.Children.Add(resultFocus);
        _operationToast.Child = _operationToastText;
        resultGrid.Children.Add(_operationToast);
        Grid.SetRow(resultGrid, 2); center.Children.Add(resultGrid);
        var basket = BuildDropBasket();
        Grid.SetRow(basket, 3);
        center.Children.Add(basket);
        var resultFooter = new DockPanel { Margin = new Thickness(12, 4, 12, 4) };
        _backToTop = Button("↑ 回到顶部", () => FindScrollViewer(_results)?.ScrollToTop());
        _backToTop.IsEnabled = false;
        _results.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnResultsScrollChanged));
        DockPanel.SetDock(_backToTop, Dock.Right); resultFooter.Children.Add(_backToTop);
        _count.FontSize = 12;
        _count.Foreground = Muted;
        _count.VerticalAlignment = VerticalAlignment.Center;
        _count.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(_count, Dock.Left); resultFooter.Children.Add(_count);
        _selectionScope.Foreground = Muted; _selectionScope.FontSize = 12; _selectionScope.VerticalAlignment = VerticalAlignment.Center;
        _selectionScope.TextTrimming = TextTrimming.CharacterEllipsis;
        resultFooter.Children.Add(_selectionScope); Grid.SetRow(resultFooter, 4); center.Children.Add(resultFooter);
        Grid.SetColumn(center, 2); body.Children.Add(center);

        var right = new DockPanel();
        var detailTitle = Text("文件详情", 13, Ink, FontWeights.SemiBold); detailTitle.Margin = new Thickness(0, 0, 0, 10);
        DockPanel.SetDock(detailTitle, Dock.Top); right.Children.Add(detailTitle);
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _detail };
        right.Children.Add(scroll);
        ShowDetails();
        var inspector = Pane(right, new Thickness(11, 10, 11, 11), new Thickness(1, 0, 0, 0));
        inspector.SetResourceReference(Border.BackgroundProperty, UiTheme.CanvasTextureKey);
        _inspectorPanel = inspector;
        Grid.SetColumn(_inspectorPanel, 4); body.Children.Add(_inspectorPanel);
        _inspectorSplitter = new GridSplitter { Width = 4, HorizontalAlignment = HorizontalAlignment.Stretch, Background = UiTheme.Border, ResizeBehavior = GridResizeBehavior.PreviousAndNext };
        Grid.SetColumn(_inspectorSplitter, 3); body.Children.Add(_inspectorSplitter);
        var privacyEdge = new Border
        {
            Name = "PrivacyEdge", Height = 1.5, VerticalAlignment = VerticalAlignment.Top,
            Background = UiTheme.AccentText, Opacity = .75, IsHitTestVisible = false
        };
        privacyEdge.SetBinding(VisibilityProperty, new Binding(nameof(Visibility)) { Source = _privacyHeader });
        Grid.SetColumnSpan(privacyEdge, body.ColumnDefinitions.Count);
        Panel.SetZIndex(privacyEdge, 1);
        body.Children.Add(privacyEdge);
        SetNavigationVisible(_preferences.NavigationVisible, false);
        SetInspectorVisible(_preferences.InspectorVisible, false);

        var footer = new Grid { Background = Surface };
        _status.Margin = new Thickness(12, 4, 12, 4); _status.Foreground = Muted; _status.FontSize = 12;
        footer.Children.Add(_status);
        var footerPane = Pane(footer, new Thickness(0), new Thickness(0, 1, 0, 0));
        Grid.SetRow(footerPane, 2); root.Children.Add(footerPane);
        return root;
    }

    private void ShowMainMenu(FrameworkElement target)
    {
        var menu = new ContextMenu();
        Menu(menu, _privacyMode ? "导出全部配置（含隐私空间）…" : "导出普通空间配置…", ExportConfig);
        Menu(menu, "合并导入配置…", ImportConfig);
        if (CanBackupProfile())
            Menu(menu, _privacyMode ? "备份完整资料库（含隐私空间）" : "备份当前资料库", async () =>
            {
                var generation = _privacyGeneration;
                try
                {
                    var path = await BackupVisibleProfileAsync();
                    if (generation == _privacyGeneration) _status.Text = "资料库备份已保存：" + path;
                }
                catch (Exception ex) { if (generation == _privacyGeneration) Error(ex); }
            });
        if ((_main ?? this)._tray is { } tray)
        {
            if ((_main ?? this).SwitchLibrary is { } changeLibrary)
                Menu(menu, _demo ? "打开正式库" : "打开演示库", () => changeLibrary(!_demo));
            Menu(menu, "退出程序", tray.RequestExit);
        }
        menu.PlacementTarget = target; menu.IsOpen = true;
    }
    private static void Menu(ContextMenu menu, string label, Action action)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => action(); menu.Items.Add(item);
    }
    private void SavePreferences()
    {
        try
        {
            var common = _settings.Load();
            _settings.Save(_preferences with { ThemeId = common.ThemeId, CropThumbnails = common.CropThumbnails,
                ImageCacheMegabytes = common.ImageCacheMegabytes, VideoCacheMegabytes = common.VideoCacheMegabytes, Ai = common.Ai });
        }
        catch (Exception ex) { _status.Text = "界面设置未保存：" + ex.Message; }
    }
    private void SetTheme(string id)
    {
        ApplySettings(_preferences with { ThemeId = id });
    }
    private void SetViewMode(string mode)
    {
        if (_preferences.ViewMode == mode) return;
        var anchor = CaptureScrollAnchor();
        _preferences = _preferences with { ViewMode = mode };
        _viewChoice.SelectedIndex = mode switch { "large" => 1, "compact" => 2, "list" => 3, _ => 0 };
        ApplyView();
        if (anchor != null) RestoreScrollAnchor(anchor);
        SavePreferences();
    }
    private void SetNavigationVisible(bool visible) => SetNavigationVisible(visible, true);
    private void SetNavigationVisible(bool visible, bool save)
    {
        _preferences = _preferences with { NavigationVisible = visible };
        if (_navColumn != null) _navColumn.MinWidth = visible ? 160 : 0;
        if (_navColumn != null) _navColumn.Width = visible ? new GridLength(230) : new GridLength(0);
        if (_navSplitterColumn != null) _navSplitterColumn.Width = visible ? new GridLength(4) : new GridLength(0);
        if (_navPanel != null) _navPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (_navSplitter != null) _navSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (save) SavePreferences();
    }
    private void SetInspectorVisible(bool visible) => SetInspectorVisible(visible, true);
    private void SetInspectorVisible(bool visible, bool save)
    {
        _preferences = _preferences with { InspectorVisible = visible };
        if (_inspectorColumn != null) _inspectorColumn.MinWidth = visible ? 210 : 0;
        if (_inspectorColumn != null) _inspectorColumn.Width = visible ? new GridLength(280) : new GridLength(0);
        if (_inspectorSplitterColumn != null) _inspectorSplitterColumn.Width = visible ? new GridLength(4) : new GridLength(0);
        if (_inspectorPanel != null) _inspectorPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (_inspectorSplitter != null) _inspectorSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (save) SavePreferences();
    }

    private TreeViewItem? _unavailableTreeItem;

    private void RemoveUnavailableTreeItem()
    {
        if (_unavailableTreeItem is not { } item) return;
        _unavailableTreeItem = null;
        _tree.Items.Remove(item);
    }

    private void RebuildTree() => RebuildTreeForScope(null);
    private void RebuildTreeForScope(Scope? preferred)
    {
        UpdateNavigationActions();
        var selected = preferred ?? ((_tree.SelectedItem as TreeViewItem)?.Tag is TreeTag { Scope: { } previousScope } ? previousScope : _scope);
        var expanded = EnumerateTree(_tree.Items).Where(item => item.IsExpanded && item.Tag is TreeTag { Scope: not null })
            .Select(item => ScopeKey(((TreeTag)item.Tag).Scope!)).ToHashSet();
        _loadingTree = true;
        try
        {
            var sources = _navigationSources = _store.GetVisibleSources(_privacyMode);
            var nodes = _navigationNodes = VisibleNavigationNodes(sources);
            _navigationGroups = _store.GetFileGroups(_privacyMode);
            var sourcesById = sources.ToDictionary(source => source.Id);
            var saved = _store.GetSavedSearches().Where(search => search.Request.PrivacyMode == _privacyMode &&
                (search.Request.SourceId is null || sourcesById.TryGetValue(search.Request.SourceId, out var source) &&
                    (_privacyMode || search.Request.FolderRelativePath is not { } folder ||
                        !_store.IsPrivateSourceFolder(source, folder)) &&
                    (search.Request.FolderRelativePath is not { } savedFolder ||
                        !_store.IsIndexPathExcluded(Path.Combine(source.RootPath, savedFolder))))).ToArray();
            _tree.Items.Clear();
            _unavailableTreeItem = null;
            var all = Tree(TreeLabel("archive", "全部文件"), new Scope("全部文件", null, null, null)); _tree.Items.Add(all);
            var byNode = nodes.GroupBy(n => n.ParentId).ToDictionary(g => g.Key ?? "", g => g.ToList());
            var visibleSourceIds = sources.Select(source => source.Id).ToHashSet();
            var bySource = sources.GroupBy(s => s.ParentSourceId is { } parent && visibleSourceIds.Contains(parent) ? parent : null).ToDictionary(g => g.Key ?? "", g => g.ToList());
            void PopulateSources(ItemCollection destination, string nodeId, string? parentSourceId)
            {
                if (!bySource.TryGetValue(parentSourceId ?? "", out var children)) return;
                foreach (var source in children.Where(s => s.NodeId == nodeId).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    var si = Tree(SourceHeader(source), new Scope(source.Name, null, source.Id, null), source);
                    si.ToolTip = SourceTooltip(source);
                    destination.Add(si);
                    PopulateSources(si.Items, nodeId, source.Id);
                    if ((source.Recursive || source.RetainedSubfolders) && source.FileCount != 0) AddFolderPlaceholder(si, source, null);
                }
            }
            void Populate(ItemCollection destination, string? parent)
            {
                if (!byNode.TryGetValue(parent ?? "", out var children)) return;
                foreach (var n in children.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    var item = Tree(TreeLabel("folder", n.Name), new Scope(n.Name, n.Id, null, null), n);
                    destination.Add(item);
                    Populate(item.Items, n.Id);
                    PopulateSources(item.Items, n.Id, null);
                }
            }
            if (_preferences.NavigationMode == "groups")
                PopulateFileGroups();
            else Populate(_tree.Items, null);
            if (saved.Length > 0)
            {
                var group = Tree(TreeLabel("smart", "智能列表"), null); group.IsExpanded = true; _tree.Items.Add(group);
                var nodeIds = nodes.Select(node => node.Id).ToHashSet();
                var sourceIds = sources.Select(source => source.Id).ToHashSet();
                var groupIds = _navigationGroups.Select(item => item.Id).ToHashSet();
                foreach (var search in saved)
                {
                    var request = search.Request;
                    var unavailable = request switch
                    {
                        { NodeId: { } nodeId } when !nodeIds.Contains(nodeId) => "引用的分类已移除",
                        { GroupId: { } groupId } when !groupIds.Contains(groupId) => "引用的分组已移除",
                        { FolderRelativePath: not null, SourceId: null } => "子目录缺少来源",
                        { FolderRelativePath: not null, SourceId: { } sourceId } when !sourceIds.Contains(sourceId) => "引用的来源已移除",
                        _ => null
                    };
                    var scope = new Scope(search.Name, request.NodeId, request.SourceId, request.FolderRelativePath, search, request.GroupId, unavailable);
                    group.Items.Add(Tree(TreeLabel("search", search.Name), scope, search));
                }
            }
            TreeViewItem? restore = null;
            void Find(ItemCollection items)
            {
                foreach (TreeViewItem item in items)
                {
                    if (item.Tag is TreeTag { Scope: { } candidate })
                    {
                        if (ScopeKey(candidate) == ScopeKey(selected)) restore ??= item;
                        if (expanded.Contains(ScopeKey(candidate)) || IsParentFolder(candidate, selected))
                            item.IsExpanded = true;
                    }
                    Find(item.Items);
                }
            }
            Find(_tree.Items);
            if (restore == null && (selected.Saved != null || selected.GroupId != null ||
                selected.SourceId != null || selected.NodeId != null || selected.Folder != null))
            {
                string label = selected.Folder != null && sources.Any(source => source.Id == selected.SourceId) ? "不可用" : "已移除";
                var icon = selected.Saved != null ? "search" : selected.SourceId != null && selected.Folder == null ? "drive" : "folder";
                restore = Tree(TreeLabel(icon, $"{selected.Name}（{label}）"), selected with { UnavailableLabel = label });
                restore.ToolTip = "选择其他范围或“全部文件”继续浏览。";
                restore.IsEnabled = false;
                _unavailableTreeItem = restore;
                _tree.Items.Add(restore);
            }
            (restore ?? all).IsSelected = true;
            _scope = ((TreeTag)(restore ?? all).Tag).Scope!;
            SetSourceFilter(_source.SelectedValue as string);
            UpdateBreadcrumb();
            UpdateScopeHint();
            _status.Text = $"{nodes.Count} 个分类 · {sources.Count} 个来源 · {sources.Sum(s => s.FileCount)} 个已索引文件" + (_demo ? " · 演示库" : "");
        }
        finally { _loadingTree = false; }
    }
    private static string SourceStatus(SourceRoot s) => s.IndexExcluded ? "已从索引排除" : s.Status switch
    {
        "Online" => $"{s.FileCount} 文件",
        "Offline" => "离线",
        "Partial" => "部分可读",
        "Inaccessible" => "无法访问",
        _ => "待索引"
    };
    private static string SourceRangeLabel(SourceRoot source) => source.Recursive ? "含子目录" :
        source.RetainedSubfolders ? "仅本层待刷新" : "仅本层";

    private static StackPanel SourceHeader(SourceRoot s)
    {
        var panel = new StackPanel { MaxWidth = s.ParentSourceId == null ? 188 : 166, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(TreeLabel("drive", (s.IsPrivate ? "🔒 " : "") + s.Name));
        var summary = Text($"{SourceStatus(s)} · {SourceRangeLabel(s)}", 12, Muted);
        summary.Margin = new Thickness(18, 2, 0, 0);
        panel.Children.Add(summary);
        return panel;
    }
    private static string SourceTooltip(SourceRoot s) => $"{s.RootPath}\n刷新范围：{(s.Recursive ? "包含子文件夹" : "仅此文件夹中的文件")}\n此来源已索引：{s.FileCount:N0} 个文件\n状态：{SourceStatus(s)}\n上次扫描：{(s.LastScanUtc.HasValue ? s.LastScanUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "尚未扫描")}" +
        (s.RetainedSubfolders ? "\n手动刷新成功后移除旧子目录索引。" : "") +
        (string.IsNullOrWhiteSpace(s.Error) ? "" : $"\n提示：{s.Error}");

    private string? TreeSourceId => _scopeMode.SelectedIndex == 1 ? _scope.SourceId : null;

    private void SetSourceFilter(string? filterSourceId)
    {
        var fixedSourceId = TreeSourceId;
        var sourceId = fixedSourceId ?? filterSourceId;
        var choices = new List<SourceChoice> { new("全部来源", null) };
        choices.AddRange(_navigationSources.Select(source => new SourceChoice(source.Name, source.Id, source.Id == fixedSourceId)));
        if (sourceId != null && choices.All(choice => choice.Id != sourceId))
            choices.Add(new("来源已移除", sourceId, fixedSourceId != null, Missing: true));
        _source.ItemsSource = choices;
        _source.SelectedValue = sourceId;
        if (_source.SelectedIndex < 0) _source.SelectedIndex = 0;
    }

    private void UpdateScopeHint()
    {
        _source.IsEnabled = TreeSourceId == null;
        _source.ToolTip = TreeSourceId == null ? "筛选结果的来源" : "来源由左侧目录限定。切换到全库搜索可更改来源。";
        _includeSubfolders.IsEnabled = TreeSourceId != null && UnavailableScopeLabel == null;
        HideStaleSubfolders();
        var prefix = _scope.Saved != null ? "智能列表 · " : "";
        _tree.Tag = _scopeMode.SelectedIndex != 0 || _scope.Saved != null;
        if (UnavailableScopeLabel is { } unavailable)
        {
            _scopeHint.Text = $"{_scope.Name}（{unavailable}）";
            return;
        }
        if (_scopeMode.SelectedIndex == 0)
        {
            _scopeHint.Text = _source.SelectedItem is SourceChoice { Id: not null } source
                ? prefix + "来源：" + source.Name
                : prefix + "全库搜索";
            return;
        }
        if (_scope.GroupId != null)
        {
            var group = _navigationGroups.FirstOrDefault(item => item.Id == _scope.GroupId);
            _scopeHint.Text = group != null ? prefix + "当前分组 · " + group.Name : prefix + "引用的分组已移除";
            return;
        }
        if (TreeSourceId is { } sourceId)
        {
            var source = _navigationSources.First(s => s.Id == sourceId);
            var scopeLabel = _scope.Folder is { } folder ? $"当前子目录 · {folder}" : "当前来源";
            var layer = _includeSubfolders.IsChecked == false ? "仅当前层" :
                source.RetainedSubfolders ? "包含保留的子目录索引（待手动刷新）" :
                source.Recursive ? "含子目录" : "来源仅索引本层";
            _scopeHint.Text = $"{prefix}{scopeLabel} · {layer}";
        }
        else if (_scope.NodeId != null)
            _scopeHint.Text = prefix + "当前分类（含子分类）";
        else if (_source.SelectedItem is SourceChoice { Id: not null } filter)
            _scopeHint.Text = prefix + "来源：" + filter.Name;
        else
            _scopeHint.Text = prefix + "全部来源";
    }
    private void UpdateBreadcrumb()
    {
        BuildBreadcrumbTrail();
        var menu = new ContextMenu();
        if (UnavailableScopeLabel == null && _scopeMode.SelectedIndex == 1 &&
            DestinationFor(_scope) is { } path)
        {
            Menu(menu, "复制当前目录路径", () => CopyText(path, "已复制当前目录路径。"));
            _breadcrumbScroll.ContextMenu = menu;
            _breadcrumbScroll.Background = Brushes.Transparent;
        }
        else _breadcrumbScroll.ContextMenu = null;
        _breadcrumbScroll.ScrollToRightEnd();
    }

    private void BuildBreadcrumbTrail()
    {
        _breadcrumb.Children.Clear();
        void AddPart(string label, Scope? scope)
        {
            if (_breadcrumb.Children.Count > 0)
            {
                var separator = UiIcons.View("chevron-right", Muted, 11);
                separator.Margin = new Thickness(3, 0, 3, 0);
                _breadcrumb.Children.Add(separator);
            }
            if (scope == null) { _breadcrumb.Children.Add(Text(label, 12, Ink)); return; }
            var button = Button(label, () => SelectTreeScope(scope));
            button.Padding = new Thickness(2, 0, 2, 0);
            button.Margin = new Thickness(0);
            button.BorderThickness = new Thickness(0);
            button.Background = Brushes.Transparent;
            button.FontSize = 12;
            _breadcrumb.Children.Add(button);
        }
        if (UnavailableScopeLabel is { } unavailable)
        {
            AddPart("全部文件", new Scope("全部文件", null, null, null));
            AddPart($"{_scope.Name}（{unavailable}）", null);
            return;
        }
        if (_scopeMode.SelectedIndex == 0 && _scope.Saved == null)
        {
            AddPart("全部文件", null);
            if (_source.SelectedItem is SourceChoice { Id: not null } filter) AddPart(filter.Name, null);
            return;
        }
        AddPart("全部文件", _scope.NodeId == null && _scope.SourceId == null && _scope.Saved == null && _scope.GroupId == null ? null : new Scope("全部文件", null, null, null));
        if (_scope.Saved != null) { AddPart("智能列表", null); AddPart(_scope.Name, null); return; }
        if (_scope.GroupId != null) { AddPart("自定义分组", null); AddPart(_scope.Name, null); return; }
        var nodes = _navigationNodes;
        var sources = _navigationSources;
        var source = sources.FirstOrDefault(s => s.Id == _scope.SourceId);
        var nodeId = _scope.NodeId ?? source?.NodeId;
        var chain = new List<LibraryNode>();
        while (nodeId != null)
        {
            var node = nodes.FirstOrDefault(n => n.Id == nodeId);
            if (node == null) break;
            chain.Add(node);
            nodeId = node.ParentId;
        }
        chain.Reverse();
        foreach (var node in chain) AddPart(node.Name, source == null && node.Id == _scope.NodeId ? null : new Scope(node.Name, node.Id, null, null));
        var sourceChain = new List<SourceRoot>();
        while (source != null)
        {
            sourceChain.Add(source);
            source = sources.FirstOrDefault(s => s.Id == source.ParentSourceId);
        }
        sourceChain.Reverse();
        foreach (var part in sourceChain)
            AddPart(part.Name, part.Id == _scope.SourceId && _scope.Folder == null ? null : new Scope(part.Name, null, part.Id, null));
        if (_scope.Folder is { } folder)
        {
            var parts = folder.Split(Path.DirectorySeparatorChar);
            for (int i = 0; i < parts.Length; i++)
                AddPart(parts[i], i == parts.Length - 1 ? null : new Scope(parts[i], null, _scope.SourceId,
                    string.Join(Path.DirectorySeparatorChar, parts.Take(i + 1))));
        }
    }
    private bool SelectTreeScope(Scope scope)
    {
        if (scope.SourceId is { } requestedSource && _store.GetSources().FirstOrDefault(source => source.Id == requestedSource) is { IsPrivate: true } && !_privacyMode)
        {
            SetPrivacyMode(true);
            if (!_privacyMode) return false;
        }
        if (scope.Saved == null && (scope.NodeId != null || scope.SourceId != null) && _preferences.NavigationMode != "sources")
            SwitchOrganizationMode("sources");
        else if (scope.Saved == null && scope.GroupId != null && _preferences.NavigationMode != "groups")
            SwitchOrganizationMode("groups");
        var target = ScopeKey(scope);
        bool Find(ItemCollection items)
        {
            foreach (TreeViewItem item in items)
            {
                if (item.Tag is TreeTag { Scope: { } candidate })
                {
                    if ((candidate.NodeId, candidate.SourceId, scope.Folder, candidate.Saved?.Id, candidate.GroupId) == target &&
                        string.Equals(candidate.Folder, scope.Folder, StringComparison.OrdinalIgnoreCase))
                    {
                        if (item.IsSelected && !_loadingTree && _scopeMode.SelectedIndex == 0 && scope.Saved == null)
                            SelectScope();
                        else
                            item.IsSelected = true;
                        item.BringIntoView();
                        return true;
                    }
                    if (IsParentFolder(candidate, scope)) item.IsExpanded = true;
                }
                if (Find(item.Items))
                {
                    item.IsExpanded = true;
                    return true;
                }
            }
            return false;
        }
        return Find(_tree.Items);
    }
    private TreeViewItem Tree(object text, Scope? scope, object? model = null)
    {
        var item = new TreeViewItem { Header = text, Tag = new TreeTag(scope, model), Padding = new Thickness(2, 5, 2, 5) };
        if (Application.Current.Resources[typeof(TreeViewItem)] is Style themeStyle) item.Style = themeStyle;
        if (model is LibraryNode or SourceRoot or SourceFolder or SavedSearch or FileGroup)
        {
            item.ContextMenu = new ContextMenu();
            if (model is LibraryNode n)
            {
                Menu(item.ContextMenu, "在此分类下新建子分类", () => AddCategory(n.Id));
                Menu(item.ContextMenu, "关联来源文件夹", () => AddSource(n.Id));
                Menu(item.ContextMenu, "重命名", () => RenameCategory(n));
                Menu(item.ContextMenu, "移除分类与索引关联…", () => RemoveCategory(n));
            }
            else if (model is SourceRoot source)
            {
                Menu(item.ContextMenu, "在此来源下添加来源文件夹…", () => AddSource(source.NodeId, source.Id, source.RootPath));
                var recursive = new MenuItem { Header = "包含子文件夹（递归索引）", IsCheckable = true, IsChecked = source.Recursive };
                item.ContextMenu.Opened += (_, _) =>
                {
                    var current = _store.GetSources().FirstOrDefault(s => s.Id == source.Id);
                    if (current != null) recursive.IsChecked = current.Recursive;
                };
                recursive.Click += async (_, _) => await ChangeSourceRecursive(source, recursive);
                item.ContextMenu.Items.Add(recursive);
                var writable = new MenuItem { Header = "允许移到回收站与文件写入", IsCheckable = true, IsChecked = source.AllowRecycle };
                item.ContextMenu.Opened += (_, _) =>
                {
                    var current = _store.GetSources().FirstOrDefault(s => s.Id == source.Id);
                    writable.IsEnabled = current is not null;
                    writable.IsChecked = current?.AllowRecycle == true;
                };
                writable.Click += (_, _) =>
                {
                    try
                    {
                        _store.SetSourceAllowRecycle(source.Id, writable.IsChecked);
                        _status.Text = writable.IsChecked ? "此来源已允许文件写入。" : "此来源已恢复只读。";
                    }
                    catch (Exception ex) { writable.IsChecked = !writable.IsChecked; Error(ex); }
                };
                item.ContextMenu.Items.Add(writable);
                var privateSource = new MenuItem { Header = "设为隐私来源（默认不在常规列表与全库搜索中显示）", IsCheckable = true, IsChecked = source.IsPrivate };
                privateSource.Click += (_, _) => { try { _store.SetSourcePrivate(source.Id, privateSource.IsChecked); } catch (Exception ex) { Error(ex); } };
                item.ContextMenu.Items.Add(privateSource);
                item.ContextMenu.Items.Add(new Separator());
                AddFolderCommands(item.ContextMenu, scope!);
                item.ContextMenu.Items.Add(new Separator());
                Menu(item.ContextMenu, "管理索引排除项…", () => ShowIndexExclusions(source));
                if (!source.IndexExcluded)
                    Menu(item.ContextMenu, "刷新来源", () => _ = ScanSourcesAsync(new[] { source }));
                Menu(item.ContextMenu, "重新定位来源…", () => RelocateSource(source));
                Menu(item.ContextMenu, "移除来源与索引关联…", () => RemoveSource(source));
            }
            else if (model is SourceFolder) AddFolderCommands(item.ContextMenu, scope!);
            else if (model is SavedSearch search)
            {
                Menu(item.ContextMenu, "重命名智能列表…", () => RenameSmartList(search));
                Menu(item.ContextMenu, "移除智能列表", () => _ = MutateOrganizationAsync(() => _store.RemoveSavedSearch(search.Id), "已移除智能列表。"));
            }
            else if (model is FileGroup fileGroup)
            {
                Menu(item.ContextMenu, "重命名分组…", () => RenameGroup(fileGroup));
                Menu(item.ContextMenu, "移除分组…", () => RemoveGroup(fileGroup));
            }
        }
        return item;
    }
    private async Task ChangeSourceRecursive(SourceRoot source, MenuItem item)
    {
        bool recursive = item.IsChecked;
        bool previous = !recursive;
        if (_updatingSourceScope)
        {
            item.IsChecked = previous;
            _status.Text = "正在更新来源的刷新范围，请稍候。";
            return;
        }
        try
        {
            if (!recursive && MessageBox.Show(this,
                    $"关闭“{source.Name}”的子文件夹索引后，成功刷新将移除此来源中子文件夹文件的索引记录。原文件不会改变。是否继续？",
                    "更改索引范围", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            { item.IsChecked = previous; return; }
            await UpdateSourceScopeAsync(source, recursive);
        }
        catch (Exception ex)
        {
            item.IsChecked = previous;
            Error(ex);
        }
    }
    private async Task UpdateSourceScopeAsync(SourceRoot source, bool recursive)
    {
        _updatingSourceScope = true;
        SourceRoot updated;
        try
        {
            _status.Text = $"正在备份资料库并更新“{source.Name}”的刷新范围…";
            updated = await Task.Run(() => _store.SetSourceRecursive(source.Id, recursive));
        }
        finally { _updatingSourceScope = false; }
        if (Dispatcher.HasShutdownStarted) return;
        RebuildTree();
        await ScanSourcesAsync(new[] { updated });
    }

    private void SelectScope()
    {
        if (_loadingTree || _tree.SelectedItem is not TreeViewItem { Tag: TreeTag { Scope: { } scope } }) return;
        var current = CurrentLocation();
        var oldLocation = CaptureLocation(current);
        RemoveUnavailableTreeItem();
        _applyingScope = true;
        try
        {
            _scope = scope;
            if (scope.Saved is { } saved)
            {
                _scopeModeManual = true;
                _changingScopeMode = true;
                _scopeMode.SelectedIndex = saved.Request is { NodeId: not null } or { SourceId: not null } or
                    { FolderRelativePath: not null } or { GroupId: not null } ? 1 : 0;
                _changingScopeMode = false;
                _sortFollowsQuery = false;
                ApplySearchFilters(saved.Request, saved.Request.SourceId);
            }
            else
            {
                if (current.Scope.Saved is not null)
                {
                    _sortFollowsQuery = true;
                    SetSort(string.IsNullOrWhiteSpace(_query.Text) ? 1 : 0, false);
                }
                _scopeModeManual = true;
                _scopeMode.SelectedIndex = 1;
                SetSourceFilter(TreeSourceId);
            }
        }
        finally { _applyingScope = false; }
        UpdateScopeHint();
        UpdateBreadcrumb();
        RememberNavigation(oldLocation, current);
        SubmitSearch();
    }
    private static int KindIndex(string? kind) => kind switch { "image" => 1, "audio" => 2, "video" => 3, "document" => 4, "other" => 5, _ => 0 };
    private static int SortIndex(string sort) => sort switch { "name" => 1, "modified" => 2, "created" => 3, "size" => 4, "kind" => 5, "location" => 6, _ => 0 };
    private static bool SortDefaultsDescending(int index) => index is 2 or 3 or 4;
    private void DebounceSearch()
    {
        if (_applyingScope) return;
        CloseTileHoverPreview();
        UpdateFilterSummary();
        if (!IsLoaded || _loadingTree) return;
        HideStaleSubfolders();
        _pendingHistoryRestore = null;
        _searchCancel?.Cancel();
        if (HasFullResultSelection && _presentedLocation?.Request != Request()) _results.UnselectAll();
        _searchScheduled = PerformanceTrace.Start();
        _searchDelay.Stop();
        _searchDelay.Start();
    }

    private void SubmitSearch()
    {
        if (!IsLoaded || _loadingTree) return;
        _pendingHistoryRestore = null;
        UpdateFilterSummary();
        _ = SearchAsync();
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Down && _rows.Count > 0)
        {
            e.Handled = true;
            if (_results.SelectedItem == null) _results.SelectedIndex = 0;
            var selected = _results.SelectedItem;
            _results.ScrollIntoView(selected);
            if (_results.ItemContainerGenerator.ContainerFromItem(selected) is not ListViewItem item || !item.Focus())
                _results.Focus();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SubmitSearch();
        }
    }

    internal void FocusSearchBox()
    {
        _query.Focus();
        _query.SelectAll();
    }

    private void OnHideDotfilesChanged(object sender, RoutedEventArgs e)
    {
        bool hide = _hideDotfiles.IsChecked == true;
        if (hide == _preferences.HideDotfiles) return;
        var main = _main ?? this;
        foreach (var window in main._secondaryWindows.Prepend(main))
        {
            window._preferences = window._preferences with { HideDotfiles = hide };
            window._hideDotfiles.IsChecked = hide;
            if (!window.IsLoaded) continue;
            window.ClearSubfolderCards();
            window.RebuildTree();
            window.DebounceSearch();
        }
        SavePreferences();
    }

    private void OnHideDiscStructureChanged(object sender, RoutedEventArgs e)
    {
        bool hide = _hideDiscStructure.IsChecked == true;
        if (hide == _preferences.HideDiscStructure) return;
        var main = _main ?? this;
        foreach (var window in main._secondaryWindows.Prepend(main))
        {
            window._preferences = window._preferences with { HideDiscStructure = hide };
            window._hideDiscStructure.IsChecked = hide;
            window.DebounceSearch();
        }
        SavePreferences();
    }

    private SearchRequest Request() => new(
        Query: _query.Text,
        NodeId: _scopeMode.SelectedIndex == 1 ? _scope.NodeId : null,
        SourceId: TreeSourceId ?? _source.SelectedValue as string,
        FolderRelativePath: _scopeMode.SelectedIndex == 1 ? _scope.Folder : null,
        Kind: _kind.SelectedIndex switch { 1 => "image", 2 => "audio", 3 => "video", 4 => "document", 5 => "other", _ => null },
        Extension: string.IsNullOrWhiteSpace(_extension.Text) ? null : _extension.Text.Trim(),
        OnlineOnly: _online.IsChecked == true,
        Sort: _sort.SelectedIndex switch { 1 => "name", 2 => "modified", 3 => "created", 4 => "size", 5 => "kind", 6 => "location", _ => "relevance" },
        MinDuration:_kind.SelectedIndex==3?_duration.SelectedIndex switch{2=>300d,3=>1800d,_=>(double?)null}:null,
        MaxDuration:_kind.SelectedIndex==3?_duration.SelectedIndex switch{1=>300d,2=>1800d,_=>(double?)null}:null,
        MinHeight:_kind.SelectedIndex==3?_resolution.SelectedIndex switch{2=>720,3=>1080,4=>2160,_=>(int?)null}:null,
        MaxHeight:_kind.SelectedIndex==3?_resolution.SelectedIndex switch{1=>720,2=>1080,_=>(int?)null}:null,
        UnknownVideo:_kind.SelectedIndex==3&&_duration.SelectedIndex==4,
        FavoritesOnly:_favorites.IsChecked==true,
        WatchState:_kind.SelectedIndex==3?_watch.SelectedIndex switch{1=>"Unmarked",2=>"ToWatch",3=>"Watched",_=>null}:null,
        SortDescending: _sort.SelectedIndex != 0 && _direction.SelectedIndex == 1,
        GroupId: _scopeMode.SelectedIndex == 1 ? _scope.GroupId : null,
        TagFilter: string.IsNullOrWhiteSpace(_tagFilter.Text) ? null : _tagFilter.Text.Trim(),
        UntaggedOnly: _untaggedOnly.IsChecked == true,
        IncludeSubfolders: TreeSourceId == null || _includeSubfolders.IsChecked != false,
        PrivacyMode: _privacyMode,
        HideDotfiles: _preferences.HideDotfiles,
        HideDiscStructure: _preferences.HideDiscStructure)
        { UnavailableScope = UnavailableScopeLabel != null };
    private async Task SearchAsync(bool resetOnError = true)
    {
        CloseTileHoverPreview();
        FinishResultPointer();
        _searchDelay.Stop();
        PerformanceTrace.End("search-input-wait", _searchScheduled);
        _searchScheduled = 0;
        _searchCancel?.Cancel();
        using var cts = new CancellationTokenSource();
        _searchCancel = cts;
        var token = cts.Token;
        var location = CurrentLocation();
        var request = location.Request;
        var privacyRevision = _store.PrivacyRevision;
        var exclusionRevision = _store.IndexExclusionRevision;
        HideStaleSubfolders();
        var folderSource = !request.UnavailableScope && string.IsNullOrWhiteSpace(request.Query) ? TreeSourceId : null;
        if (_pendingHistoryRestore?.Request != request) _pendingHistoryRestore = null;
        var sameRequest = _presentedLocation?.Request == request;
        if (!sameRequest && HasFullResultSelection) _results.UnselectAll();
        _selectAllWhenReady = false;
        bool inSource = request.SourceId != null;
        if (!sameRequest || _rows.Count == 0) _count.Text = "正在查找…";
        bool presentedPrefix = false;

        bool IsCurrent() => !token.IsCancellationRequested && request.PrivacyMode == _privacyMode &&
            privacyRevision == _store.PrivacyRevision && exclusionRevision == _store.IndexExclusionRevision;
        FileRow[] MakeRows(IReadOnlyList<FileItem> items)
        {
            var rows = new FileRow[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                rows[i] = new FileRow(items[i], inSource) { ShowCreatedDate = request.Sort == "created" };
            }
            return rows;
        }
        IReadOnlyList<SourceFolder> GetFolders()
        {
            token.ThrowIfCancellationRequested();
            return folderSource == null ? [] : _store.GetSourceFolders(folderSource, request.FolderRelativePath,
                request.PrivacyMode, request.HideDotfiles, token);
        }
        try
        {
            var queued = PerformanceTrace.Start();
            long readyForUi = 0;
            var (rows, total, folders) = await Task.Run(() =>
            {
                PerformanceTrace.End("search-queue", queued);
                var started = PerformanceTrace.Start();
                try
                {
                    var page = _store.SearchPrefix(request, InstantFullLoadLimit, token);
                    PerformanceTrace.End("search-sqlite", started, page.Items.Count);
                    var prefix = MakeRows(page.Items);
                    var subfolders = prefix.Length == page.Total ? GetFolders() : [];
                    readyForUi = PerformanceTrace.Start();
                    return (prefix, page.Total, subfolders);
                }
                catch (OperationCanceledException)
                {
                    PerformanceTrace.End("search-sqlite-cancelled", started);
                    throw;
                }
            }, token);
            if (!IsCurrent()) return;
            PerformanceTrace.End("search-dispatch", readyForUi);
            bool complete = rows.Length == total;
            // A refresh of the current large list keeps its viewport and results until the replacement is ready.
            if (complete || !sameRequest || _rows.Count < rows.Length)
            {
                BindSearchResults(location, rows, total, folderSource, folders, complete, updateView: true);
                presentedPrefix = !complete;
            }
            if (complete) return;

            var (all, allFolders) = await Task.Run(() =>
            {
                var started = PerformanceTrace.Start();
                var files = _store.GetAllResults(request, cancellationToken: token);
                var fullRows = MakeRows(files);
                var subfolders = GetFolders();
                PerformanceTrace.End("search-continuation", started, fullRows.Length);
                return (fullRows, subfolders);
            }, token);
            if (!IsCurrent()) return;
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            if (IsCurrent())
                BindSearchResults(location, all, all.Length, folderSource, allFolders, complete: true, updateView: !presentedPrefix, presentedPrefix);
        }
        catch (Exception ex)
        {
            if (!IsCurrent()) return;
            _pendingHistoryRestore = null;
            _selectAllWhenReady = false;
            _count.Text = "搜索未完成";
            if (resetOnError && !presentedPrefix)
            {
                FinishResultPointer();
                _presentedLocation = null;
                _pendingViewportRestore = null;
                _total = 0;
                _rows.Clear();
                UpdateSelectionScope();
                ShowSubfolders(null, []);
            }
            _status.Text = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_searchCancel, cts)) _searchCancel = null;
        }
    }

    private void BindSearchResults(Location location, FileRow[] rows, int total, string? folderSource,
        IReadOnlyList<SourceFolder> folders, bool complete, bool updateView, bool presentedPrefix = false)
    {
        var bindingStart = PerformanceTrace.Start();
        bool hadResultFocus = _results.IsKeyboardFocusWithin;
        var request = location.Request;
        var history = _pendingHistoryRestore;
        var sameRequest = _presentedLocation?.Request == request;
        bool append = complete && presentedPrefix && sameRequest && _rows.Count < rows.Length &&
            _rows.Select(row => row.Item).SequenceEqual(rows.Take(_rows.Count).Select(row => row.Item));
        var rowsChanged = !append && (!sameRequest || (_rows.Count > 0 && _rows[0].InSource != (request.SourceId != null)) ||
            !_rows.Select(row => row.Item).SequenceEqual(rows.Select(row => row.Item)));
        var viewportAnchor = history != null ? history.Anchor : rowsChanged && sameRequest ? CaptureScrollAnchor() : null;
        if (!complete && viewportAnchor is { Index: >= InstantFullLoadLimit }) viewportAnchor = null;
        bool selectAll = complete && _selectAllWhenReady;
        if (rowsChanged || history != null || selectAll) FinishResultPointer();
        _total = total;
        if (append)
        {
            _selectingRows = true;
            try { _rows.AddRange(rows.Skip(_rows.Count)); }
            finally { _selectingRows = false; }
        }
        if (rowsChanged || history != null || selectAll)
        {
            var selectedPaths = (history?.Selection ?? _results.SelectedItems.OfType<FileRow>().Select(row => row.Item.FullPath))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _selectingRows = true;
            try
            {
                if (rowsChanged)
                {
                    if (!sameRequest) ClearSubfolderCards();
                    _thumbnailCancel.Cancel();
                    _thumbnailCancel.Dispose();
                    _thumbnailCancel = new CancellationTokenSource();
                    _highlightTerms = SearchTerms(request.Query);
                    _rows.ReplaceAll(rows);
                }
                if (selectAll) _results.SelectAll();
                else if (selectedPaths.Count == 0) _results.UnselectAll();
                else if (selectedPaths.Count >= _rows.Count && _rows.All(row => selectedPaths.Contains(row.Item.FullPath)))
                    _results.SelectAll();
                else _results.SetMarqueeSelection(_rows.Where(row => selectedPaths.Contains(row.Item.FullPath)));
            }
            finally { _selectingRows = false; }
        }
        if (complete)
        {
            _pendingHistoryRestore = null;
            _selectAllWhenReady = false;
        }
        _presentedLocation = location;
        PerformanceTrace.End("search-bind", bindingStart, rowsChanged ? _rows.Count : 0);
        if (updateView) ApplyView();
        if (rowsChanged || history != null) RestoreScrollAnchor(viewportAnchor, sameView: true);
        if (hadResultFocus && (rowsChanged || history != null || selectAll)) QueueResultFocus();
        _count.Text = $"共 {_total:N0} 个结果";
        UpdateSelectionScope();
        if (complete) ShowSubfolders(folderSource, folders);
        UpdateWelcome();
        ShowDetails();
        if (PerformanceTrace.Enabled)
        {
            var layoutStart = PerformanceTrace.Start();
            _ = Dispatcher.InvokeAsync(() => PerformanceTrace.End("search-layout", layoutStart, rows.Length), DispatcherPriority.ApplicationIdle);
        }
    }

    private void OnResultsScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, FindScrollViewer(_results))) return;
        if (e.HorizontalChange != 0 || e.VerticalChange != 0) CloseTileHoverPreview();
        _backToTop.IsEnabled = e.VerticalOffset > 100;
        if (_marquee is { } marquee) UpdateMarquee(marquee.Pointer);
    }

    private void UpdateWelcome()
    {
        _welcome.Children.Clear();
        if (_rows.Count > 0) return;
        if (_includeSubfolders.IsChecked == false && _subfolderScroll.Visibility == Visibility.Visible)
        {
            var layerTitle = Text("当前目录本层没有直接文件", 20, Ink, FontWeights.SemiBold);
            layerTitle.HorizontalAlignment = HorizontalAlignment.Center;
            layerTitle.Margin = new Thickness(0, 10, 0, 8);
            var layerHint = Text("可双击上方子文件夹进入，或勾选“含子目录”平铺查看。", 12, Muted);
            layerHint.TextWrapping = TextWrapping.Wrap;
            layerHint.TextAlignment = TextAlignment.Center;
            _welcome.Children.Add(layerTitle);
            _welcome.Children.Add(layerHint);
            return;
        }
        bool empty = _navigationSources.Count == 0;
        bool groupScope = _scopeMode.SelectedIndex == 1 && _scope.GroupId != null;
        var activeGroup = groupScope ? _navigationGroups.FirstOrDefault(group => group.Id == _scope.GroupId) : null;
        var unavailable = UnavailableScopeLabel;
        bool missingGroup = groupScope && activeGroup == null;
        bool emptyGroup = activeGroup?.FileCount == 0;
        var icon = UiIcons.Badge(empty || emptyGroup ? "empty" : "search-empty", 112);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        _welcome.Children.Add(icon);
        var title = Text(unavailable != null ? $"{_scope.Name}（{unavailable}）" : missingGroup ? "引用的分组已移除" :
            emptyGroup ? "分组中暂无文件" : empty ? "从一个分类和文件夹开始" : "没有匹配的文件", 20, Ink, FontWeights.SemiBold);
        title.HorizontalAlignment = HorizontalAlignment.Center; title.Margin = new Thickness(0, 10, 0, 8); _welcome.Children.Add(title);
        var hint = Text(unavailable != null || missingGroup ? "选择其他范围或在全库搜索。" :
            emptyGroup ? "在来源目录选中文件，从“操作”加入分组。" : empty ? "添加来源文件夹后即可查找文件。" : "换个关键词或清除筛选。", 12, Muted);
        hint.TextWrapping = TextWrapping.Wrap; hint.TextAlignment = TextAlignment.Center; _welcome.Children.Add(hint);
        if (empty)
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 20, 0, 0) };
            actions.Children.Add(Button("新建分类", AddCategory));
            actions.Children.Add(Button("添加来源", AddSource, true));
            if (!_demo && SwitchLibrary is { } changeLibrary) actions.Children.Add(Button("打开演示库", () => changeLibrary(true)));
            _welcome.Children.Add(actions);
        }
        else if (unavailable != null ||
            _scopeMode.SelectedIndex == 1 && (_scope.NodeId != null || _scope.SourceId != null || _scope.GroupId != null))
        {
            var all = Button("在全库搜索", () =>
            {
                _scopeModeManual = true;
                if (_scopeMode.SelectedIndex == 0) _source.SelectedIndex = 0;
                else _scopeMode.SelectedIndex = 0;
            });
            all.HorizontalAlignment = HorizontalAlignment.Center; all.Margin = new Thickness(0, 18, 0, 0); _welcome.Children.Add(all);
        }
    }

    private void ApplyView()
    {
        var mode = _preferences.ViewMode;
        if (mode == "auto")
            mode = _kind.SelectedIndex is 1 or 3 || _rows.Count(r => r.Item.Kind is "image" or "video") > _rows.Count / 2
                ? "large" : "list";
        if (_activeView == mode) return;
        bool hadResultFocus = _results.IsKeyboardFocusWithin;
        CloseTileHoverPreview();
        FinishResultPointer();
        var started = PerformanceTrace.Start();
        var selected = _results.SelectedItems.OfType<FileRow>().ToArray();
        _activeView = mode;
        if (!_rowStyles.TryGetValue(mode, out var style)) _rowStyles[mode] = style = BuildRowStyle(mode);
        _results.ItemContainerStyle = style;
        if (mode == "list")
        {
            ScrollViewer.SetHorizontalScrollBarVisibility(_results, ScrollBarVisibility.Auto);
            _results.ItemsPanel = _listPanelTemplate ??= new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
            var view = _detailGridView;
            if (view is null)
            {
                view = new GridView();
                GridViewColumnHeader Header(string label, string sort)
                {
                    var header = new GridViewColumnHeader { Content = label, ToolTip = $"按{label}排序" };
                    header.Click += (_, _) => SortByColumn(SortIndex(sort));
                    return header;
                }
                view.Columns.Add(new GridViewColumn { Header = Header("文件", "name"), Width = 275, CellTemplate = _fileCellTemplate ??= FileCellTemplate() });
                view.Columns.Add(new GridViewColumn { Header = Header("类型", "kind"), Width = 69, DisplayMemberBinding = new Binding(nameof(FileRow.KindLabel)) });
                view.Columns.Add(new GridViewColumn { Header = Header("大小", "size"), Width = 83, DisplayMemberBinding = new Binding(nameof(FileRow.SizeLabel)) });
                view.Columns.Add(new GridViewColumn { Header = Header("修改时间", "modified"), Width = 140, DisplayMemberBinding = new Binding(nameof(FileRow.DateLabel)) });
                view.Columns.Add(new GridViewColumn { Header = Header("创建时间", "created"), Width = 140, DisplayMemberBinding = new Binding(nameof(FileRow.CreatedDateLabel)) });
                view.Columns.Add(new GridViewColumn { Header = Header("来源 / 路径", "location"), Width = 250, DisplayMemberBinding = new Binding(nameof(FileRow.Location)) });
                _detailGridView = view;
            }
            _results.ItemTemplate = null;
            _results.View = view;
        }
        else
        {
            ScrollViewer.SetHorizontalScrollBarVisibility(_results, ScrollBarVisibility.Disabled);
            _results.View = null;
            if (!_tilePanelTemplates.TryGetValue(mode, out var itemsPanel))
            {
                var panel = new FrameworkElementFactory(typeof(VirtualizingTilePanel));
                panel.SetValue(VirtualizingTilePanel.TileWidthProperty, mode == "large" ? 184d : 144d);
                panel.SetValue(VirtualizingTilePanel.TileHeightProperty, mode == "large" ? 229d : 187d);
                _tilePanelTemplates[mode] = itemsPanel = new ItemsPanelTemplate(panel);
            }
            _results.ItemsPanel = itemsPanel;
            if (!_tileTemplates.TryGetValue(mode, out var template)) _tileTemplates[mode] = template = TileTemplate(mode == "large");
            _results.ItemTemplate = template;
        }
        var restoring = _selectingRows;
        _selectingRows = true;
        try
        {
            if (selected.Length != 0 && selected.Length == _rows.Count) _results.SelectAll();
            else _results.SetMarqueeSelection(selected);
        }
        finally { _selectingRows = restoring; }
        if (hadResultFocus) QueueResultFocus();
        PerformanceTrace.End("search-view", started, _rows.Count);
    }

    private void QueueResultFocus()
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!_results.IsLoaded || !IsActive) return;
            var focus = Keyboard.FocusedElement;
            if (focus is not null && !ReferenceEquals(focus, this) && !_results.IsKeyboardFocusWithin) return;
            var viewport = new Rect(_results.RenderSize);
            var selected = _results.SelectedItems.OfType<FileRow>()
                .Select(row => _results.ItemContainerGenerator.ContainerFromItem(row))
                .OfType<ListViewItem>()
                .FirstOrDefault(item => item.IsLoaded && item.IsVisible &&
                    item.TransformToAncestor(_results).TransformBounds(new Rect(item.RenderSize)).IntersectsWith(viewport));
            ((Control?)selected ?? _results).Focus();
        }, DispatcherPriority.Loaded);
    }

    private ItemsPanelTemplate? _listPanelTemplate;
    private GridView? _detailGridView;
    private readonly Dictionary<string, ItemsPanelTemplate> _tilePanelTemplates = new();
    private readonly Dictionary<string, Style> _rowStyles = new();
    private readonly Dictionary<string, DataTemplate> _tileTemplates = new();
    private DataTemplate? _fileCellTemplate;

    private void OnTileZoom(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || _activeView == "list" || e.Delta == 0) return;
        var mode = e.Delta > 0 ? "large" : "compact";
        if (mode != _activeView) SetViewMode(mode);
        e.Handled = true;
    }

    private Style BuildRowStyle(string mode)
    {
        var style = new Style(typeof(ListViewItem));
        style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
        style.Setters.Add(new Setter(Control.PaddingProperty, mode == "list" ? new Thickness(5, 3, 5, 3) : new Thickness(5)));
        style.Setters.Add(new Setter(Control.MarginProperty, mode == "list" ? new Thickness(0) : new Thickness(VirtualizingTilePanel.TileInset)));
        if (mode == "list") style.Setters.Add(new Setter(HeightProperty, ListRowHeight));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Surface));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, mode == "list" ? Brushes.Transparent : UiTheme.Border));
        var hover = new Trigger { Property = ListViewItem.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Control.BackgroundProperty, UiTheme.Hover)); style.Triggers.Add(hover);
        var selectedTrigger = new Trigger { Property = ListViewItem.IsSelectedProperty, Value = true };
        selectedTrigger.Setters.Add(new Setter(Control.BackgroundProperty, UiTheme.Selection));
        selectedTrigger.Setters.Add(new Setter(Control.BorderBrushProperty, UiTheme.SelectionBorder)); style.Triggers.Add(selectedTrigger);
        var focus = new Trigger { Property = IsKeyboardFocusWithinProperty, Value = true };
        focus.Setters.Add(new Setter(Control.BorderBrushProperty, UiTheme.Accent)); style.Triggers.Add(focus);
        if (mode != "list")
        {
            var card = new FrameworkElementFactory(typeof(Border));
            card.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            card.SetBinding(Border.BackgroundProperty, new Binding("Background") { RelativeSource = RelativeSource.TemplatedParent });
            card.SetBinding(Border.BorderBrushProperty, new Binding("BorderBrush") { RelativeSource = RelativeSource.TemplatedParent });
            card.SetBinding(Border.BorderThicknessProperty, new Binding("BorderThickness") { RelativeSource = RelativeSource.TemplatedParent });
            card.SetBinding(Border.PaddingProperty, new Binding("Padding") { RelativeSource = RelativeSource.TemplatedParent });
            card.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
            style.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(ListViewItem)) { VisualTree = card }));
        }
        style.Setters.Add(new EventSetter(FrameworkElement.LoadedEvent, new RoutedEventHandler(RowLoaded)));
        return style;
    }
    private readonly DispatcherTimer _operationToastTimer = new() { Interval = TimeSpan.FromSeconds(2.2) };
    private readonly Border _operationToast = new()
    {
        Name = "OperationToast", Visibility = Visibility.Collapsed, IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(12, 8, 16, 12), Padding = new Thickness(12, 7, 12, 7),
        CornerRadius = new CornerRadius(8), MaxWidth = 264, Background = UiTheme.ToastSurface
    };
    private readonly TextBlock _operationToastText = new()
    {
        Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold
    };

    private void ShowOperationToast(long privacyGeneration, string message)
    {
        if (!IsVisible || !IsLoaded || privacyGeneration != _privacyGeneration) return;
        _operationToastTimer.Stop();
        _operationToast.BeginAnimation(OpacityProperty, null);
        _operationToastText.Text = message;
        _operationToast.Visibility = Visibility.Visible;
        if (SystemParameters.ClientAreaAnimation)
            _operationToast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130))
            {
                FillBehavior = FillBehavior.Stop
            });
        _operationToastTimer.Start();
    }

    private void FadeOperationToast(object? sender, EventArgs e)
    {
        _operationToastTimer.Stop();
        if (!SystemParameters.ClientAreaAnimation)
        {
            HideOperationToast();
            return;
        }
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150));
        fade.Completed += (_, _) => HideOperationToast();
        _operationToast.BeginAnimation(OpacityProperty, fade);
    }

    private void OnPrivacyHeaderVisibilityChanged(object? sender, EventArgs e) => HideOperationToast();

    private void HideOperationToast()
    {
        _operationToastTimer.Stop();
        _operationToast.Visibility = Visibility.Collapsed;
        _operationToastText.Text = string.Empty;
        _operationToast.BeginAnimation(OpacityProperty, null);
    }

    private DataTemplate TileTemplate(bool large)
    {
        var template = new DataTemplate(typeof(FileRow));
        var tile = new FrameworkElementFactory(typeof(DockPanel));
        var stack = new FrameworkElementFactory(typeof(StackPanel));
        stack.SetValue(DockPanel.DockProperty, Dock.Bottom);
        stack.SetValue(FrameworkElement.MarginProperty, new Thickness(3, 0, 3, 1));
        tile.AppendChild(stack);
        var preview = new FrameworkElementFactory(typeof(Grid), "PreviewSurface");
        preview.SetValue(FrameworkElement.TagProperty, TilePreviewTag);
        preview.AddHandler(MouseEnterEvent, new MouseEventHandler(OnTilePreviewEnter));
        preview.AddHandler(MouseLeaveEvent, new MouseEventHandler(OnTilePreviewLeave));
        preview.AddHandler(UnloadedEvent, new RoutedEventHandler(OnTilePreviewLeave));
        preview.AddHandler(SizeChangedEvent, new SizeChangedEventHandler((sender, args) =>
        {
            var clip = new RectangleGeometry(new Rect(args.NewSize), 6, 6);
            clip.Freeze();
            ((Grid)sender).Clip = clip;
        }));
        preview.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        preview.SetValue(UIElement.ClipToBoundsProperty, true);
        preview.SetValue(Panel.BackgroundProperty, UiTheme.Toolbar);
        var glyph = new FrameworkElementFactory(typeof(Image));
        glyph.SetBinding(Image.SourceProperty, new Binding(nameof(FileRow.TileArt)));
        glyph.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(FileRow.TileArtVisibility)));
        glyph.SetValue(FrameworkElement.MaxWidthProperty, large ? 95d : 63d);
        glyph.SetValue(FrameworkElement.MaxHeightProperty, large ? 95d : 63d);
        glyph.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        glyph.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        glyph.SetValue(RenderOptions.BitmapScalingModeProperty, BitmapScalingMode.HighQuality);
        preview.AppendChild(glyph);
        var image = new FrameworkElementFactory(typeof(Image), "TileCover");
        image.AddHandler(LoadedEvent, new RoutedEventHandler(OnTileCoverLoaded));
        image.SetValue(RenderOptions.BitmapScalingModeProperty, BitmapScalingMode.Linear);
        image.SetBinding(Image.SourceProperty, new Binding(nameof(FileRow.Thumbnail)));
        image.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(FileRow.HasRealThumbnail)) { Converter = new BooleanToVisibilityConverter() });
        image.SetValue(Image.StretchProperty, _preferences.CropThumbnails ? Stretch.UniformToFill : Stretch.Uniform);
        preview.AppendChild(image);

        var extension = TileBadge(HorizontalAlignment.Left, VerticalAlignment.Top, new Thickness(5, 5, 0, 0));
        extension.Name = "ExtensionBadge";
        extension.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(FileRow.ExtensionBadgeVisibility)));
        extension.SetValue(FrameworkElement.MaxWidthProperty, large ? 80d : 66d);
        extension.AppendChild(TileBadgeLabel(nameof(FileRow.ExtensionBadge)));
        preview.AppendChild(extension);
        var lowerRight = new FrameworkElementFactory(typeof(StackPanel));
        lowerRight.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
        lowerRight.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Bottom);
        lowerRight.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 5, 5));
        var drive = TileBadge(HorizontalAlignment.Right, VerticalAlignment.Bottom, new Thickness(0));
        drive.Name = "DriveBadge";
        drive.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(FileRow.DriveBadgeVisibility)));
        drive.AppendChild(TileBadgeLabel(nameof(FileRow.DriveBadge)));
        lowerRight.AppendChild(drive);
        var duration = VideoTileBadge("DurationBadge", nameof(FileRow.DurationBadge), nameof(FileRow.DurationBadgeVisibility),
            HorizontalAlignment.Right, new Thickness(0, 3, 0, 0));
        lowerRight.AppendChild(duration);
        preview.AppendChild(lowerRight);

        preview.AppendChild(VideoTileBadge("WatchBadge", nameof(FileRow.WatchBadge), nameof(FileRow.WatchBadgeVisibility),
            HorizontalAlignment.Left, new Thickness(5, 0, 0, 5)));
        var favorite = TileBadge(HorizontalAlignment.Right, VerticalAlignment.Top, new Thickness(0, 5, 5, 0));
        favorite.Name = "FavoriteBadge";
        favorite.SetValue(Border.PaddingProperty, new Thickness(2, 1, 2, 1));
        favorite.SetBinding(UIElement.VisibilityProperty, new Binding("Item.Favorite") { Converter = new BooleanToVisibilityConverter() });
        var star = new FrameworkElementFactory(typeof(Image));
        star.SetValue(Image.SourceProperty, UiIcons.Source("favorite", UiTheme.AccentText));
        star.SetValue(FrameworkElement.WidthProperty, 18d);
        star.SetValue(FrameworkElement.HeightProperty, 17d);
        star.SetValue(RenderOptions.BitmapScalingModeProperty, BitmapScalingMode.HighQuality);
        favorite.AppendChild(star);
        preview.AppendChild(favorite);
        tile.AppendChild(preview);
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.AddHandler(LoadedEvent, new RoutedEventHandler(OnRowNameLoaded));
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(FileRow.TileName)));
        name.SetValue(FrameworkElement.TagProperty, TileNameTag);
        name.SetValue(TextBlock.ForegroundProperty, Ink);
        name.SetValue(TextBlock.FontSizeProperty, 12.5d);
        name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        name.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        name.SetValue(TextBlock.LineHeightProperty, 16d);
        name.SetValue(TextBlock.LineStackingStrategyProperty, LineStackingStrategy.BlockLineHeight);
        name.SetValue(FrameworkElement.MaxHeightProperty, 32d);
        name.SetBinding(FrameworkElement.ToolTipProperty, new Binding("TileDetails"));
        name.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 5, 2, 0));
        stack.AppendChild(name);
        var meta = new FrameworkElementFactory(typeof(TextBlock));
        meta.SetBinding(TextBlock.TextProperty, new Binding("TileMeta"));
        meta.SetValue(TextBlock.ForegroundProperty, Muted);
        meta.SetValue(TextBlock.FontSizeProperty, 11.5d);
        meta.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        meta.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 2, 2, 2));
        meta.SetBinding(FrameworkElement.ToolTipProperty, new Binding("TileDetails"));
        stack.AppendChild(meta);
        var tagPanel = new FrameworkElementFactory(typeof(StackPanel));
        tagPanel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        var tags = new FrameworkElementFactory(typeof(ItemsControl));
        tags.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(FileRow.TileTags)));
        tags.SetValue(ItemsControl.ItemsPanelProperty, new ItemsPanelTemplate(tagPanel));
        var pill = new FrameworkElementFactory(typeof(Border));
        pill.SetValue(Border.BackgroundProperty, UiTheme.Selection);
        pill.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        pill.SetValue(Border.PaddingProperty, new Thickness(5, 1, 5, 1));
        pill.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 1, 2, 2));
        pill.SetValue(FrameworkElement.MaxWidthProperty, large ? 88d : 54d);
        var tag = TileBadgeLabel("");
        tag.SetValue(TextBlock.ForegroundProperty, UiTheme.AccentText);
        pill.AppendChild(tag);
        tags.SetValue(ItemsControl.ItemTemplateProperty, new DataTemplate { VisualTree = pill });
        stack.AppendChild(tags);
        var date = new FrameworkElementFactory(typeof(TextBlock));
        date.SetBinding(TextBlock.TextProperty, new Binding(nameof(FileRow.TileDateLabel)));
        if (!large)
            date.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(FileRow.TileCreatedDateVisibility)));
        date.SetValue(TextBlock.ForegroundProperty, Muted);
        date.SetValue(TextBlock.FontSizeProperty, 11.5d);
        date.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 2, 0));
        stack.AppendChild(date);
        template.VisualTree = tile;
        var selected = new DataTrigger
        {
            Binding = new Binding(nameof(ListViewItem.IsSelected))
                { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ListViewItem), 1) },
            Value = true
        };
        selected.Setters.Add(new Setter(Panel.BackgroundProperty, UiTheme.Selection, "PreviewSurface"));
        template.Triggers.Add(selected);
        return template;
    }

    private static FrameworkElementFactory TileBadge(HorizontalAlignment horizontal, VerticalAlignment vertical, Thickness margin)
    {
        var badge = new FrameworkElementFactory(typeof(Border));
        badge.SetValue(Border.BackgroundProperty, Surface);
        badge.SetValue(Border.BorderBrushProperty, UiTheme.Border);
        badge.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        badge.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        badge.SetValue(Border.PaddingProperty, new Thickness(5, 1, 5, 1));
        badge.SetValue(UIElement.OpacityProperty, .92);
        badge.SetValue(UIElement.IsHitTestVisibleProperty, false);
        badge.SetValue(FrameworkElement.HorizontalAlignmentProperty, horizontal);
        badge.SetValue(FrameworkElement.VerticalAlignmentProperty, vertical);
        badge.SetValue(FrameworkElement.MarginProperty, margin);
        return badge;
    }

    private static FrameworkElementFactory VideoTileBadge(string name, string label, string visibility,
        HorizontalAlignment alignment, Thickness margin)
    {
        var badge = TileBadge(alignment, VerticalAlignment.Bottom, margin);
        badge.Name = name;
        badge.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        badge.SetValue(Border.BackgroundProperty, UiTheme.VideoBadgeSurface);
        badge.SetBinding(UIElement.VisibilityProperty, new Binding(visibility));
        var text = TileBadgeLabel(label);
        text.SetValue(TextBlock.ForegroundProperty, Brushes.White);
        badge.AppendChild(text);
        return badge;
    }

    private static FrameworkElementFactory TileBadgeLabel(string property)
    {
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding(property));
        text.SetValue(TextBlock.ForegroundProperty, Ink);
        text.SetValue(TextBlock.FontSizeProperty, 10.5d);
        text.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        return text;
    }

    private DataTemplate FileCellTemplate()
    {
        var template = new DataTemplate(typeof(FileRow));
        var dock = new FrameworkElementFactory(typeof(DockPanel));
        var preview = new FrameworkElementFactory(typeof(Grid));
        preview.SetValue(FrameworkElement.WidthProperty, 30d);
        preview.SetValue(FrameworkElement.HeightProperty, 30d);
        preview.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        var glyph = new FrameworkElementFactory(typeof(Image));
        glyph.SetBinding(Image.SourceProperty, new Binding("PlaceholderIcon"));
        glyph.SetBinding(UIElement.VisibilityProperty, new Binding("PlaceholderVisibility"));
        glyph.SetValue(FrameworkElement.WidthProperty, 17d);
        glyph.SetValue(FrameworkElement.HeightProperty, 17d);
        glyph.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        glyph.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        preview.AppendChild(glyph);
        var image = new FrameworkElementFactory(typeof(Image));
        image.SetValue(RenderOptions.BitmapScalingModeProperty, BitmapScalingMode.Linear);
        image.SetValue(FrameworkElement.WidthProperty, 30d);
        image.SetValue(FrameworkElement.HeightProperty, 30d);
        image.SetValue(Image.StretchProperty, Stretch.Uniform);
        image.SetBinding(Image.SourceProperty, new Binding("Thumbnail"));
        preview.AppendChild(image);
        preview.SetValue(DockPanel.DockProperty, Dock.Left); dock.AppendChild(preview);
        var stack = new FrameworkElementFactory(typeof(StackPanel));
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.AddHandler(LoadedEvent, new RoutedEventHandler(OnRowNameLoaded));
        name.SetBinding(TextBlock.TextProperty, new Binding("Name"));
        name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        name.SetValue(TextBlock.ForegroundProperty, Ink);
        name.SetValue(FrameworkElement.TagProperty, ListNameTag);
        name.SetValue(TextBlock.FontSizeProperty, 13d); stack.AppendChild(name);
        var sub = new FrameworkElementFactory(typeof(TextBlock));
        sub.SetBinding(TextBlock.TextProperty, new Binding("Subtitle"));
        sub.SetValue(TextBlock.ForegroundProperty, Muted);
        sub.SetValue(TextBlock.FontSizeProperty, 12d);
        sub.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis); stack.AppendChild(sub);
        dock.AppendChild(stack); template.VisualTree = dock; return template;
    }
    private void RowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ListViewItem container) return;
        QueueRowUpdate(container, GetRowRequest(container));
    }

    private RowRequest GetRowRequest(ListViewItem container)
    {
        if (!_rowRequests.TryGetValue(container, out var request))
        {
            request = new RowRequest();
            _rowRequests.Add(container, request);
            container.Unloaded += (_, _) => request.Cancel();
            container.DataContextChanged += (_, _) =>
            {
                request.Cancel();
                QueueRowUpdate(container, request);
            };
        }
        return request;
    }

    private void OnTileCoverLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image cover && ResultContainer(cover) is { } container)
            GetRowRequest(container).Cover = cover;
    }

    private void OnRowNameLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBlock name || ResultContainer(name) is not { } container) return;
        var request = GetRowRequest(container);
        request.NameBlock = name;
        QueueRowUpdate(container, request);
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ListViewItem, RowRequest> _rowRequests = new();

    private sealed class RowRequest
    {
        public CancellationTokenSource? Cancellation { get; set; }
        public DispatcherOperation? Pending { get; set; }
        public TextBlock? NameBlock { get; set; }
        public Image? Cover { get; set; }
        public FileRow? Row { get; set; }
        public void Cancel()
        {
            Pending?.Abort();
            Pending = null;
            Cancellation?.Cancel();
            Cancellation = null;
            Cover?.BeginAnimation(OpacityProperty, null);
            if (Row?.Thumbnail != null) Row.SetThumbnail(null);
            Row = null;
        }
    }

    private void QueueRowUpdate(ListViewItem container, RowRequest request)
    {
        if (!container.IsLoaded || container.DataContext is not FileRow row ||
            _store.IsIndexPathExcluded(row.Item.FullPath)) return;
        request.Row = row;
        if (row.Thumbnail is null && _thumbs.TryGetMemoryThumbnail(row.Item, out var image))
            ApplyRowThumbnail(row, image);
        if (request.NameBlock is { IsLoaded: true } name && ReferenceEquals(name.DataContext, row))
        {
            bool tile = Equals(name.Tag, TileNameTag);
            Highlight(name, tile ? row.TileName : row.Name, _highlightTerms, tile ? nameof(FileRow.TileName) : nameof(FileRow.Name));
        }
        if (row.Thumbnail != null || request.Cancellation != null) return;
        var priority = TileThumbnailPriority(container);
        if (request.Pending is { } pending)
        {
            if (pending.Status == DispatcherOperationStatus.Pending && priority > pending.Priority)
                pending.Priority = priority;
            return;
        }
        var queued = PerformanceTrace.Start();
        request.Pending = Dispatcher.InvokeAsync(() =>
        {
            request.Pending = null;
            bool visibleTile = TileThumbnailPriority(container) == DispatcherPriority.Loaded;
            PerformanceTrace.End(visibleTile ? "thumbnail-visible-queue" : "thumbnail-prefetch-queue", queued);
            UpdateVisibleRow(container, request, visibleTile);
        }, priority);
    }

    private DispatcherPriority TileThumbnailPriority(ListViewItem container) =>
        VisualTreeHelper.GetParent(container) is VirtualizingTilePanel panel &&
        panel.IsInViewport(_results.ItemContainerGenerator.IndexFromContainer(container))
            ? DispatcherPriority.Loaded : DispatcherPriority.Background;

    private async void UpdateVisibleRow(ListViewItem container, RowRequest request, bool visibleTile)
    {
        if (!container.IsLoaded || container.DataContext is not FileRow row ||
            !ReferenceEquals(_results.ItemContainerGenerator.ItemFromContainer(container), row)) return;
        if (row.Thumbnail != null || request.Cancellation != null) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_thumbnailCancel.Token);
        request.Cancellation = cts;
        var token = cts.Token;
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (_store.IsIndexPathExcluded(row.Item.FullPath)) return;
                ThumbnailResult? image;
                try { image = await _thumbs.GetThumbnailForRowAsync(row.Item, token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { image = null; }

                if (image is not null)
                {
                    void ApplyIfCurrent()
                    {
                        if (token.IsCancellationRequested || !container.IsLoaded || !ReferenceEquals(container.DataContext, row) ||
                            _store.IsIndexPathExcluded(row.Item.FullPath)) return;
                        var started = PerformanceTrace.Start();
                        ApplyRowThumbnail(row, image, request.Cover);
                        PerformanceTrace.End("thumbnail-apply", started);
                    }

                    // The continuation is already on the dispatcher. A second background hop can delay the visible result.
                    if (visibleTile && TileThumbnailPriority(container) == DispatcherPriority.Loaded)
                        ApplyIfCurrent();
                    else
                        await Dispatcher.InvokeAsync(ApplyIfCurrent, DispatcherPriority.Background, token);
                }

                if (image?.IsThumbnail == true || row.Item.Status is not ("Online" or "Partial") ||
                    row.Item is { Kind: "video", VideoStatus: "Invalid" } ||
                    row.Item.Kind is not ("image" or "video" or "audio") || attempt != 0) break;
                await Task.Delay(ThumbnailCache.RetryDelay, token);
            }
        }
        catch(OperationCanceledException){return;}
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException){return;}
        finally { if (ReferenceEquals(request.Cancellation, cts)) request.Cancellation = null; }
    }
    private void ApplyRowThumbnail(FileRow row, ThumbnailResult image, Image? cover = null)
    {
        bool fade = row.Item.Kind == "video" && image.IsThumbnail && !row.HasShownThumbnail && SystemParameters.ClientAreaAnimation &&
            cover is { IsLoaded: true } && ReferenceEquals(cover.DataContext, row);
        row.SetThumbnail(image);
        if (fade)
            cover!.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130))
            {
                FillBehavior = FillBehavior.Stop
            });
        if (image.IsThumbnail && _results.SelectedItems.Count == 1 && ReferenceEquals(_results.SelectedItem, row))
            AddDetailThumbnail(row);
    }
    private static string[] SearchTerms(string query) =>
        SearchLanguage.Parse(query).Where(term => !term.Excluded).Select(term => term.Text).ToArray();

    private static void RestoreNameBinding(TextBlock block, string value, string property)
    {
        if (block.Inlines.Count <= 1 && block.Text == value && BindingOperations.IsDataBound(block, TextBlock.TextProperty)) return;
        block.Inlines.Clear();
        block.SetBinding(TextBlock.TextProperty, new Binding(property));
    }

    private static void Highlight(TextBlock block, string value, string[] terms, string property)
    {
        if (terms.Length == 0) { RestoreNameBinding(block, value, property); return; }
        var normalized = SearchLanguage.Normalize(value);
        if (normalized.Length != value.Length) { RestoreNameBinding(block, value, property); return; }
        block.ClearValue(TextBlock.TextProperty);
        block.Inlines.Clear();
        int pos = 0;
        while (pos < value.Length)
        {
            int at = -1, length = 0;
            foreach (var term in terms)
            {
                var next = normalized.IndexOf(term, pos, StringComparison.Ordinal);
                if (next < 0 || (at >= 0 && next >= at)) continue;
                at = next;
                length = term.Length;
            }
            if (at < 0) { block.Inlines.Add(new Run(value[pos..])); break; }
            if (at > pos) block.Inlines.Add(new Run(value[pos..at]));
            var end = at + length;
            block.Inlines.Add(new Run(value[at..end]) { Background = UiTheme.Highlight, Foreground = UiTheme.HighlightInk, FontWeight = FontWeights.Bold });
            pos = end;
        }
    }
    private void ShowDetails()
    {
        if (_selectingRows || _marquee != null) return;
        _detailCancel?.Cancel();
        _detailCancel?.Dispose();
        _detailCancel = null;
        _detail.Children.Clear();
        _detailTags.Children.Clear();
        if (_results.SelectedItems.Count > 1)
        {
            var selected = SelectedFiles();
            var label = Text($"已选 {selected.Count:N0} 项", 15, Ink, FontWeights.SemiBold);
            _detail.Children.Add(label);
            Detail("总大小", SizeLabel(selected.Sum(file => (decimal)file.Size)));
            var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            Add(actions, Button("复制文件", () => _ = CopyFilesAsync(selected), icon: "copy"));
            Add(actions, Button("复制路径", () => CopyPaths(selected)));
            Add(actions, Button("收藏", () => SetFavorite(selected, true), icon: "favorite"));
            Add(actions, Button("取消收藏", () => SetFavorite(selected, false)));
            Add(actions, Button("添加标签…", () => AskTag(selected, false), icon: "tag"));
            Add(actions, Button("移除标签…", () => AskTag(selected, true)));
            if (selected.Any(file => file.Kind is "audio" or "video"))
                Add(actions, Button("整理音视频…", () => OpenPlaylistAsync(selected)));
            _detail.Children.Add(actions);
            return;
        }
        if (_results.SelectedItem is not FileRow row)
        {
            _detail.Children.Add(Text("选择一个文件，查看位置和信息。", 12, Muted)); return;
        }
        var file = row.Item;
        AddDetailThumbnail(row);
        Detail("名称", file.Name);
        var fileActions = new WrapPanel { Margin = new Thickness(0, 9, 0, 1) };
        var open = Button("打开文件", OpenSelected, true, "open");
        var locate = Button("定位", LocateSelected, icon: "locate");
        open.IsEnabled = locate.IsEnabled = file.Status is "Online" or "Partial";
        Add(fileActions, open);
        Add(fileActions, locate);
        var rename = Button("重命名…", () => _ = RenameSelected(file));
        rename.IsEnabled = open.IsEnabled;
        rename.ToolTip = "F2";
        Add(fileActions, rename);
        if (Path.GetDirectoryName(file.RelativePath) is { Length: > 0 } folder)
            Add(fileActions, Button("仅看此子目录", () => SelectTreeScope(new Scope(Path.GetFileName(folder), null, file.SourceId, folder)), icon: "folder"));
        _detail.Children.Add(fileActions);
        var favorite = new CheckBox { Content = "收藏", IsChecked = file.Favorite, Margin = new Thickness(0, 8, 0, 6) };
        favorite.Click += (_, _) => SetFavorite([file], favorite.IsChecked == true);
        _detail.Children.Add(favorite);
        if(file.Kind=="video")
        {
            var watch=new ComboBox{ItemsSource=new[]{"未标记","待看","已看"},SelectedIndex=file.WatchState switch{"ToWatch"=>1,"Watched"=>2,_=>0},Margin=new Thickness(0,0,0,4)};
            watch.SelectionChanged += async (_, _) =>
            {
                try
                {
                    _store.SetVideoState(file.FullPath, file.Favorite, watch.SelectedIndex switch { 1 => "ToWatch", 2 => "Watched", _ => "Unmarked" });
                    await RefreshAfterFileEdit();
                }
                catch (Exception ex) { Error(ex); }
            };
            _detail.Children.Add(watch);
            Detail("时长 / 分辨率",VideoSummary(file));
            var advanced=new StackPanel();
            void Info(string value){var t=Text(value,11,Muted);t.TextWrapping=TextWrapping.Wrap;t.TextTrimming=TextTrimming.None;t.Margin=new Thickness(0,4,0,4);advanced.Children.Add(t);}
            if(file.Video is { } video)
            {
                Info($"视频：{video.Codec}  {video.Width} × {video.Height}  {video.FrameRate:0.###} fps");
                foreach(var track in video.AudioTracks)Info($"音轨 {track.Index}：{track.Codec}  {track.Channels} 声道  {track.Language}  {track.Title}");
                foreach(var track in video.SubtitleTracks)Info($"字幕 {track.Index}：{track.Codec}  {track.Language}  {track.Title}");
            }
            else Info(file.VideoStatus switch{"Invalid"=>"无法读取视频信息，原文件仍可尝试外部打开。","Timeout"=>"视频信息读取超时，可重试。",_=>_store.VideoTools is null?"缺少视频工具。请检查程序 tools 文件夹。":"视频信息尚未读取。"});
            var coverActions=new WrapPanel{Margin=new Thickness(0,6,0,0)};
            Add(coverActions, Button("指定封面时间…",()=>SetManualCover(file)));
            Add(coverActions, Button("自动封面",()=>SaveCoverTime(file,null)));
            Add(coverActions, Button("重读信息", async () => { try { await _store.RefreshVideoAsync(file.FullPath); await RefreshAfterFileEdit(); } catch (Exception ex) { Error(ex); } }));
            advanced.Children.Add(coverActions);
            _detail.Children.Add(new Expander{Header="视频详细信息与封面",Content=advanced,Margin=new Thickness(0,9,0,4)});
        }
        Detail("位置", file.FullPath);
        Detail("分类", file.CategoryPath);
        Detail("来源", file.SourceName);
        Detail("状态", file.Status switch { "Online" => "在线", "Offline" => "来源离线", "Partial" => "部分目录未读完", "Inaccessible" => "来源不可读", _ => "等待索引" });
        Detail("类型 / 大小", row.KindLabel + " · " + row.SizeLabel);
        Detail("修改时间", row.DateLabel);
        Detail("创建时间", row.CreatedDateLabel);
        if (!string.IsNullOrWhiteSpace(file.Title)) Detail("歌名", file.Title);
        if (!string.IsNullOrWhiteSpace(file.Artist)) Detail("歌手", file.Artist);
        if (!string.IsNullOrWhiteSpace(file.Album)) Detail("专辑", file.Album);
        if (file.Kind != "video")
        {
            var previewContent = new StackPanel();
            _detail.Children.Add(previewContent);
            _detailCancel = new CancellationTokenSource();
            _ = ShowPreviewContentAsync(row, previewContent, _detailCancel.Token);
        }
        ShowTags(file);
        _detail.Children.Add(_detailTags);
    }
    private void AddDetailThumbnail(FileRow row)
    {
        var thumbnail = row.HasRealThumbnail ? row.Thumbnail :
            _thumbs.TryGetMemoryThumbnail(row.Item, out var cached) && cached.IsThumbnail ? cached.Image : null;
        if (thumbnail == null) return;
        if (_detail.Children.Count > 0 && _detail.Children[0] is Image existing)
            existing.Source = thumbnail;
        else
            _detail.Children.Insert(0, new Image
            {
                Source = thumbnail, Stretch = Stretch.Uniform, MaxHeight = 180, Margin = new Thickness(0, 0, 0, 12)
            });
    }
    private void Detail(string label, string value)
    {
        var l = Text(label, 12, Muted); l.Margin = new Thickness(0, 9, 0, 3); _detail.Children.Add(l);
        var v = Text(value, 12); v.TextWrapping = TextWrapping.Wrap; v.TextTrimming = TextTrimming.None; _detail.Children.Add(v);
    }
    private static string VideoSummary(FileItem file)
    {
        string duration=file.Video?.DurationSeconds is double d?TimeSpan.FromSeconds(Math.Min(d,TimeSpan.MaxValue.TotalSeconds-1)).ToString(d>=3600?@"h\:mm\:ss":@"m\:ss"):"时长未知";
        string resolution=file.Video?.Height is int h?$"{h}p":"分辨率未知";
        return duration+" · "+resolution;
    }
    private void SetManualCover(FileItem file)
    {
        var answer=AskText("指定封面时间","输入秒数，例如 90.5",(file.CoverSeconds??0).ToString(CultureInfo.InvariantCulture));
        if(answer is null)return;
        if(!double.TryParse(answer,NumberStyles.Float,CultureInfo.InvariantCulture,out double seconds)||!double.IsFinite(seconds)||seconds<0||(file.Video?.DurationSeconds is double duration&&seconds>=duration))
        {Error(new ArgumentException("请输入视频时长以内的有效秒数。"));return;}
        SaveCoverTime(file,seconds);
    }
    private async void SaveCoverTime(FileItem file,double? seconds)
    {
        try { _store.SetCoverSeconds(file.FullPath, seconds); await RefreshAfterFileEdit(); }
        catch(Exception ex){Error(ex);}
    }
    private Window BuildRelocationPreview(RelocationPreview preview)
    {
        var window = new Window { Title = "来源重新定位预览", Width = 700, Height = 480, MinWidth = 540, MinHeight = 340 };
        ConfigureDialog(window);
        UiTheme.Install(window);window.Background=Surface;window.Foreground=Ink;
        var panel=new DockPanel{Margin=new Thickness(18)};
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var apply=Button("应用映射",()=>window.DialogResult=true,true);apply.IsEnabled=preview.Conflicts.Count==0;
        buttons.Children.Add(Button("取消",()=>window.DialogResult=false));buttons.Children.Add(apply);DockPanel.SetDock(buttons,Dock.Bottom);panel.Children.Add(buttons);
        var info=new StackPanel();
        var heading=Text($"{preview.Mappings.Count} 个来源，{preview.Entries.Count} 条文件关联",15,Ink,FontWeights.SemiBold);heading.Margin=new Thickness(0,0,0,12);info.Children.Add(heading);
        foreach(var map in preview.Mappings)
        {
            var line=Text(map.OldRoot+"\n→ "+map.NewRoot,12);line.TextWrapping=TextWrapping.Wrap;line.TextTrimming=TextTrimming.None;line.Margin=new Thickness(0,0,0,12);info.Children.Add(line);
        }
        foreach(var conflict in preview.Conflicts)
        {var line=Text("冲突："+conflict,12);line.TextWrapping=TextWrapping.Wrap;line.TextTrimming=TextTrimming.None;line.Margin=new Thickness(0,4,0,4);info.Children.Add(line);}
        var note=Text(preview.Conflicts.Count==0?"已核对文件身份及目标内容。应用前自动备份资料库；原文件不变。":"请处理冲突后重新生成预览。旧库没有文件身份时，需先让旧来源上线刷新。",12,Muted);
        note.TextWrapping=TextWrapping.Wrap;note.TextTrimming=TextTrimming.None;note.Margin=new Thickness(0,12,0,12);info.Children.Add(note);
        panel.Children.Add(new ScrollViewer{Content=info,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});window.Content=panel;return window;
    }
    private async void RelocateSource(SourceRoot source)
    {
        var choose = new OpenFolderDialog { Title = "选择来源的新位置" };
        if (source.Status is "Online" or "Partial") choose.InitialDirectory = source.RootPath;
        if (choose.ShowDialog(this) != true) return;
        _scanCancel?.Cancel();
        using var cts = new CancellationTokenSource();
        _scanCancel = cts;
        _cancelRefresh.Visibility = Visibility.Visible;
        try
        {
            _status.Text="正在核对重新定位映射与文件内容，可在“更多”中取消…";
            var preview=await _store.PreviewRelocationAsync(source.Id,choose.FolderName,cancellationToken:cts.Token);
            if(cts.IsCancellationRequested)return;
            var dialog=BuildRelocationPreview(preview);
            if(dialog.ShowDialog()!=true){_status.Text="重新定位未应用，原关联保留。";return;}
            _status.Text="正在应用映射并保存资料库备份…";
            var result=await _store.ApplyRelocationAsync(preview,cts.Token);
            await RefreshAfterFileEdit();
            _status.Text = $"重新定位完成：{result.Sources} 个来源，{result.Entries} 条关联。备份：{result.BackupPath}";
        }
        catch(OperationCanceledException){_status.Text="重新定位已取消，原关联保留。";}
        catch(Exception ex){_status.Text="重新定位未完成，原关联保留。";Error(ex);}
        finally { FinishRefresh(cts); }
    }
    private void OpenSelected()
    {
        if (SelectedFiles() is not [var file]) return;
        try
        {
            if (!IsReadable(file)) throw new FileNotFoundException("文件当前不可用，请检查来源磁盘。", file.FullPath);
            Process.Start(new ProcessStartInfo(file.FullPath) { UseShellExecute = true });
        }
        catch (Exception ex) { Error(ex); }
    }
    private void AddCategory() => AddCategory((_tree.SelectedItem as TreeViewItem)?.Tag is TreeTag { Model: LibraryNode n } ? n.Id : null);
    private void AddCategory(string? parentId)
    {
        var name = AskText("新建分类", "分类名称", ""); if (name == null) return;
        try { _store.AddNode(name, parentId, _privacyMode); RebuildTree(); SwitchOrganizationMode("sources"); }
        catch (Exception ex) { Error(ex); }
    }
    private async void RenameCategory(LibraryNode n)
    {
        var name = AskText("重命名分类", "分类名称", n.Name); if (name == null) return;
        try { _store.RenameNode(n.Id, name); await RefreshAfterFileEdit(); }
        catch (Exception ex) { Error(ex); }
    }
    private async void RemoveCategory(LibraryNode n)
    {
        if (MessageBox.Show($"移除“{n.Name}”及其分类关联和索引？原文件不会删除或修改。", "确认移除分类", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { _store.RemoveNode(n.Id); await RefreshAfterFileEdit(); }
        catch (Exception ex) { Error(ex); }
    }
    private void AddSource()
    {
        var model = ((_tree.SelectedItem as TreeViewItem)?.Tag as TreeTag)?.Model;
        if (model is SourceRoot source) AddSource(source.NodeId, source.Id, source.RootPath);
        else AddSource((model as LibraryNode)?.Id);
    }
    private void AddSource(string? nodeId, string? parentSourceId = null, string? initialPath = null, string? droppedPath = null)
    {
        if (nodeId == null)
        {
            var nodes = VisibleNavigationNodes(_store.GetVisibleSources(_privacyMode));
            if (nodes.Count == 0) { MessageBox.Show("请先建立一个分类。", "添加来源"); AddCategory(); return; }
            var choices = nodes.Select(n => n.Name + " [" + n.Id + "]").ToList();
            var choice = AskChoice("选择目标分类", choices);
            if (choice == null) return;
            nodeId = nodes[choices.IndexOf(choice)].Id;
        }
        string path;
        if (droppedPath != null) path = droppedPath;
        else
        {
            var dialog = new OpenFolderDialog { Title = "选择来源文件夹" };
            if (initialPath != null && Directory.Exists(initialPath)) dialog.InitialDirectory = initialPath;
            if (dialog.ShowDialog(this) != true) return;
            path = dialog.FolderName;
        }
        var options = AskSourceOptions(path);
        if (options == null) return;
        try
        {
            var existingIds = _store.GetSources().Select(s => s.Id).ToHashSet();
            var source = _store.AddSource(nodeId, path, options.Value.Name, options.Value.Recursive, parentSourceId);
            if (!existingIds.Contains(source.Id) && options.Value.IsPrivate) { _store.SetSourcePrivate(source.Id, true); SetPrivacyMode(true); }
            if (!existingIds.Contains(source.Id) && options.Value.AllowRecycle) _store.SetSourceAllowRecycle(source.Id, true);
            RebuildTree();
            if (existingIds.Contains(source.Id))
                MessageBox.Show(this, "该文件夹已关联到此分类，保留原有位置与设置。", "来源已存在", MessageBoxButton.OK, MessageBoxImage.Information);
            else if (source.IndexExcluded)
                _status.Text = "来源已关联。此目录仍受资料库的排除规则限制。";
            else
                _ = ScanSourcesAsync(new[] { source });
        }
        catch (Exception ex) { Error(ex); }
    }
    private async void RemoveSource(SourceRoot source)
    {
        if (MessageBox.Show($"移除“{source.Name}”及其下级来源的关联和索引？\n原文件夹与文件不会删除或修改。", "确认移除来源", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { _store.RemoveSource(source.Id); await RefreshAfterFileEdit(); }
        catch (Exception ex) { Error(ex); }
    }
    private void RefreshSelected()
    {
        var request = Request();
        if (request.UnavailableScope)
        {
            _status.Text = "当前范围已不可用，请选择其他范围后再刷新。";
            return;
        }
        var sources = _store.GetVisibleSources(_privacyMode);
        if (request.SourceId != null) sources = sources.Where(s => s.Id == request.SourceId).ToList();
        if (request.NodeId != null)
        {
            var nodes = _store.GetNodes(); var ids = new HashSet<string> { request.NodeId };
            bool changed; do { changed = false; foreach (var n in nodes.Where(n => n.ParentId != null && ids.Contains(n.ParentId))) changed |= ids.Add(n.Id); } while (changed);
            sources = sources.Where(s => ids.Contains(s.NodeId)).ToList();
        }
        _ = ScanSourcesAsync(sources);
    }
    private void RefreshAll() => _ = ScanSourcesAsync(_store.GetVisibleSources(_privacyMode));
    private async Task ScanSourcesAsync(IEnumerable<SourceRoot> sources)
    {
        _scanCancel?.Cancel();
        using var cts = new CancellationTokenSource();
        _scanCancel = cts;
        _cancelRefresh.Visibility = Visibility.Visible;
        bool privacy = _privacyMode; long revision = _store.PrivacyRevision;
        bool CurrentScope() => privacy == _privacyMode && revision == _store.PrivacyRevision && !cts.IsCancellationRequested;
        var visibleIds = _store.GetVisibleSources(privacy).Select(source => source.Id).ToHashSet();
        try
        {
            foreach (var source in sources.Where(source => visibleIds.Contains(source.Id)))
            {
                if (cts.IsCancellationRequested) break;
                _status.Text = $"正在刷新 {source.Name}…";
                string status;
                bool indexCommitted = false;
                try
                {
                    var progress = new Progress<ScanProgress>(p =>
                    {
                        if (ReferenceEquals(_scanCancel, cts) && CurrentScope())
                            _status.Text = privacy ? $"正在刷新 {source.Name} · 已检查 {p.Visited:N0} · {p.Message}" : $"正在刷新 {source.Name}…";
                    });
                    var report = await _store.ScanSourceAsync(source.Id, progress, cts.Token);
                    indexCommitted = report.Status is "Online" or "Partial";
                    status = report.Status == "Excluded" ? $"{source.Name}：此来源已从索引排除。"
                        : report.Status == "ScopeChanged" ? $"{source.Name}：排除范围已变化，请重新刷新。"
                        : !privacy ? $"{source.Name} · {report.Status} · 当前空间 {_store.GetSources().FirstOrDefault(item => item.Id == source.Id)?.FileCount ?? 0:N0} 个文件" : report.VideoMetadataCancelled
                        ? $"{source.Name}：文件索引已更新，视频信息读取已取消。"
                        : $"{source.Name} · {report.Status} · 新增 {report.Added}，更新 {report.Updated}，移除 {report.Removed}";
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    if (ReferenceEquals(_scanCancel, cts) && privacy == _privacyMode && revision == _store.PrivacyRevision) _status.Text = $"{source.Name}：刷新已取消，旧索引保留。";
                    break;
                }
                catch (Exception ex) { status = privacy ? $"{source.Name} 刷新失败：{ex.Message}" : $"{source.Name} 刷新失败，请检查来源是否可用。"; }
                if (!CurrentScope()) break;
                var stillCurrent = ReferenceEquals(_scanCancel, cts);
                if (!stillCurrent && !indexCommitted) break;
                await RefreshAfterFileEdit(preserveStatus: true);
                if (ReferenceEquals(_scanCancel, cts) && CurrentScope()) _status.Text = status;
            }
        }
        finally { FinishRefresh(cts); }
    }
    private async void SaveSmartSearch()
    {
        var request = Request() with { Offset = 0 };
        if (request.UnavailableScope)
        {
            _status.Text = "当前范围已不可用，请选择其他范围后再保存智能列表。";
            return;
        }
        var name = AskText("保存智能列表", "名称", _query.Text.Trim()); if (name == null) return;
        await MutateOrganizationAsync(() => _store.SaveSearch(name, request), "已保存智能列表。");
    }
    private void ExportConfig()
    {
        var d = new Microsoft.Win32.SaveFileDialog { Filter = "JSON 配置 (*.json)|*.json", FileName = "聚合文件库配置.json" };
        if (d.ShowDialog(this) != true) return;
        try { _store.ExportConfig(d.FileName, includePrivate: _privacyMode); _status.Text = "配置已导出。"; }
        catch (Exception ex) { Error(ex); }
    }
    private async void ImportConfig()
    {
        var d = new Microsoft.Win32.OpenFileDialog { Filter = "JSON 配置 (*.json)|*.json" };
        if (d.ShowDialog(this) != true) return;
        if (MessageBox.Show("合并导入来源分类、来源、分组和智能列表？新来源需手动刷新扫描。", "导入配置", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { _store.ImportConfig(d.FileName); await RefreshAfterFileEdit(); _status.Text = "配置已合并导入；请刷新新来源。"; }
        catch (Exception ex) { Error(ex); }
    }
    private void ConfigureDialog(Window window)
    {
        window.Owner = this;
        window.ShowInTaskbar = false;
        window.ShowActivated = ShowActivated;
        window.WindowStartupLocation = ShowActivated ? WindowStartupLocation.CenterOwner : WindowStartupLocation.Manual;
        if (!ShowActivated) { window.Left = Left + 40; window.Top = Top + 40; }
    }
    private void Error(Exception ex) => MessageBox.Show(this, ex.Message, "操作未完成", MessageBoxButton.OK, MessageBoxImage.Warning);

    private sealed record Scope(string Name, string? NodeId, string? SourceId, string? Folder, SavedSearch? Saved = null, string? GroupId = null,
        string? UnavailableLabel = null);
    private string? UnavailableScopeLabel => (_scopeMode.SelectedIndex == 1 ? _scope.UnavailableLabel : null) ??
        (_source.SelectedItem is SourceChoice { Missing: true } ? "引用的来源已移除" : null);
    private sealed record TreeTag(Scope? Scope, object? Model);
    private sealed record SourceChoice(string Name, string? Id, bool Locked = false, bool Missing = false);

    private sealed class FileRow(FileItem item, bool inSource) : INotifyPropertyChanged
    {
        public FileItem Item { get; } = item;
        public bool InSource { get; } = inSource;
        public string Name => Item.Name;
        private string? _tileName;
        public string TileName => _tileName ??= AbbreviateTileName(Name);
        private static string AbbreviateTileName(string name)
        {
            var elements = StringInfo.GetTextElementEnumerator(name);
            var parts = new List<(string Text, int Width)>();
            while (elements.MoveNext())
            {
                var text = elements.GetTextElement(); var rune = text.EnumerateRunes().First();
                int code = rune.Value;
                int width = code >= 0x1100 && (code <= 0x115F || code is >= 0x2E80 and <= 0xA4CF || code is >= 0xAC00 and <= 0xD7A3 || code is >= 0xF900 and <= 0xFAFF || code is >= 0xFE10 and <= 0xFE6F || code is >= 0xFF01 and <= 0xFF60 || code >= 0x1F300) ? 2 : 1;
                parts.Add((text,width));
            }
            if (parts.Sum(part => part.Width) <= 36) return name;
            var head = new System.Text.StringBuilder(); var tail = new System.Text.StringBuilder();
            int used = 0, left = 0, right = parts.Count - 1;
            while (right >= 0 && used + parts[right].Width <= 17) { tail.Insert(0,parts[right].Text); used += parts[right--].Width; }
            used = 0;
            while (left <= right && used + parts[left].Width <= 18) { head.Append(parts[left].Text); used += parts[left++].Width; }
            return head + "…" + tail;
        }
        private string MediaSummary => Item.Kind switch
        {
            "video" => VideoSummary(Item),
            "audio" when !string.IsNullOrWhiteSpace(Item.Artist) && !string.IsNullOrWhiteSpace(Item.Album) =>
                $"{Item.Artist} · {Item.Album}",
            "audio" when !string.IsNullOrWhiteSpace(Item.Artist) => Item.Artist,
            "audio" when !string.IsNullOrWhiteSpace(Item.Album) => Item.Album,
            _ => KindLabel
        };
        public string Subtitle => Marked(Item.Status == "Online" ? Item.Kind == "video" ? MediaSummary :
            $"{MediaSummary} · {SizeLabel}" : $"{KindLabel} · {(Item.Status == "Offline" ? "来源离线" : "索引待刷新")}");
        public string Location => Item.SourceName + " / " + Item.RelativePath;
        public string KindLabel => Item.Kind switch { "image" => "图片", "audio" => "音频", "video" => "视频", "document" => "文档", _ => "其他" };
        public string DateLabel => Item.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
        public string CreatedDateLabel => Item.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
        public bool ShowCreatedDate { get; init; }
        public string TileDateLabel => ShowCreatedDate ? CreatedDateLabel : DateLabel;
        public Visibility TileCreatedDateVisibility => ShowCreatedDate ? Visibility.Visible : Visibility.Collapsed;
        public string SizeLabel => MainWindow.SizeLabel(Item.Size);
        private string IconKind => Item.Kind is "image" or "audio" or "video" or "document" ? Item.Kind : "unknown";
        public ImageSource PlaceholderIcon => UiIcons.Source(IconKind, Muted);
        public Visibility PlaceholderVisibility => Thumbnail == null ? Visibility.Visible : Visibility.Collapsed;
        public ImageSource TileArt => UiIcons.Source(IconKind, UiTheme.AccentText);
        public Visibility TileArtVisibility => HasRealThumbnail ? Visibility.Collapsed : Visibility.Visible;
        public string ExtensionBadge => Item.Extension.TrimStart('.').ToUpperInvariant();
        public Visibility ExtensionBadgeVisibility => ExtensionBadge.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        public Visibility DriveBadgeVisibility => InSource ? Visibility.Collapsed : Visibility.Visible;
        private string? _durationBadge;
        public string DurationBadge => _durationBadge ??= FormatDurationBadge();
        public Visibility DurationBadgeVisibility => DurationBadge.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        public string WatchBadge => Item is { Kind: "video", WatchState: "ToWatch" } ? "待看" :
            Item is { Kind: "video", WatchState: "Watched" } ? "已看" : "";
        public Visibility WatchBadgeVisibility => WatchBadge.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        private string FormatDurationBadge()
        {
            if (Item.Kind != "video" || Item.Video?.DurationSeconds is not double seconds ||
                !double.IsFinite(seconds) || seconds <= 0 || seconds >= TimeSpan.MaxValue.TotalSeconds) return "";
            var time = TimeSpan.FromSeconds(Math.Floor(seconds));
            return time.TotalHours >= 1 ? FormattableString.Invariant($"{(long)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}") :
                time.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
        }

        public string DriveBadge
        {
            get
            {
                var root = Path.GetPathRoot(Item.FullPath);
                if (root?.Length >= 2 && root[1] == ':') return root[..2].ToUpperInvariant();
                return root?.StartsWith(@"\\", StringComparison.Ordinal) == true ? "网络" : "本地";
            }
        }
        public string TileMeta => $"{MediaSummary} · {SizeLabel}" +
            (InSource ? "" : $" · {Item.SourceName}");
        private string[]? _tileTags;
        public IReadOnlyList<string> TileTags => _tileTags ??= LibraryStore.SplitTags(Item.Tags).Take(2).Select(tag => "#" + tag).ToArray();
        public string TileDetails => $"{Name}\n{KindLabel} · {SizeLabel}\n修改时间　{DateLabel}\n创建时间　{CreatedDateLabel}\n{Location}" +
            (Item.Tags.Length == 0 ? "" : $"\n标签　{Item.Tags}") + (Item.Favorite ? "\n★ 收藏" : "") +
            (Item.WatchState == "Watched" ? "\n已看" : Item.WatchState == "ToWatch" ? "\n待看" : "");

        private string Marked(string summary)
        {
            var tags = LibraryStore.SplitTags(Item.Tags).Take(3).ToArray();
            return (Item.Favorite ? "★ 收藏 · " : "") +
                (tags.Length > 0 ? "#" + string.Join(" #", tags) + " · " : "") + summary;
        }
        public ImageSource? Thumbnail { get; private set; }
        public bool HasRealThumbnail { get; private set; }
        public bool HasShownThumbnail { get; private set; }
        public string ThumbnailDescription => HasRealThumbnail ? "缩略图" : "文件类型图标";
        public FilePreview? Preview { get; set; }
        public void SetThumbnail(ThumbnailResult? result)
        {
            Thumbnail = result?.Image;
            HasRealThumbnail = result?.IsThumbnail == true;
            HasShownThumbnail |= HasRealThumbnail;
            foreach (var property in new[] { nameof(Thumbnail), nameof(HasRealThumbnail), nameof(PlaceholderVisibility),
                nameof(TileArtVisibility), nameof(ThumbnailDescription) })
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}

internal static class ResultContinuationCollectionExtensions
{
    internal static void AddRange<T>(this BulkObservableCollection<T> rows, IEnumerable<T> tail)
    {
        // WPF cannot process a multi-item Add notification. Individual adds preserve realized rows.
        foreach (var item in tail) rows.Add(item);
    }
}
