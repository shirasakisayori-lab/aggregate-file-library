using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FileLibrary.Core;

namespace FileLibrary.UI;

public sealed partial class MainWindow
{
    private sealed record ScrollAnchor(string? Path, int Index, double Offset, string View, double Width);
    private sealed record ViewportRestore(ScrollAnchor Anchor);
    private sealed record Location(Scope Scope, SearchRequest Request, int ScopeMode, string? FilterSource, bool ScopeManual, bool SortFollowsQuery,
        string[] Selection, ScrollAnchor? Anchor, string NavigationMode);

    private readonly List<Location> _backHistory = new();
    private readonly List<Location> _forwardHistory = new();
    private Location? _presentedLocation;
    private Location? _pendingHistoryRestore;
    private ViewportRestore? _pendingViewportRestore;
    private readonly TextBox _pathInput = new() { Visibility = Visibility.Collapsed };

    private static Button NavigationButton(string label, string shortcut, bool back, Action activate)
    {
        var button = Button(label, activate);
        var arrow = UiIcons.View("chevron-right", Ink, 14);
        if (back)
        {
            arrow.RenderTransformOrigin = new Point(.5, .5);
            arrow.RenderTransform = new ScaleTransform(-1, 1);
        }
        button.Content = arrow;
        button.ToolTip = $"{label}（{shortcut}）";
        button.Width = 30;
        button.Padding = new Thickness(0);
        button.IsEnabled = false;
        return button;
    }

    private void OnNavigationKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Alt && e.SystemKey == Key.D)
        {
            EditBreadcrumb();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.N)
        {
            e.Handled = true;
            OpenSecondaryWindow(_scope);
        }
        else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.N &&
            _scopeMode.SelectedIndex == 1 && TreeSourceId != null && UnavailableScopeLabel == null &&
            !IsEditingNavigationInput(e.OriginalSource as DependencyObject))
        {
            e.Handled = true;
            _ = CreateSourceFolder(_scope);
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.V && _tree.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            _ = PasteFiles();
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.F or Key.L)
        {
            e.Handled = true;
            _query.Focus();
            _query.SelectAll();
        }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && e.SystemKey is Key.Left or Key.Right)
        {
            e.Handled = true;
            _ = NavigateHistory(e.SystemKey == Key.Left);
        }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && e.SystemKey == Key.Up ||
            Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.Back && !IsEditingNavigationInput(e.OriginalSource as DependencyObject))
        {
            e.Handled = NavigateParentScope();
        }
    }

    private void OnResultShortcutFallback(object sender, KeyEventArgs e)
    {
        if (e.Handled || _results.IsKeyboardFocusWithin || _tree.IsKeyboardFocusWithin ||
            IsEditingNavigationInput(e.OriginalSource as DependencyObject) ||
            e.Key is not (Key.Delete or Key.F2 or Key.Space or Key.F or Key.B or Key.C or Key.X or Key.V or Key.T or Key.A) ||
            _results.SelectedItems.Count == 0) return;
        OnResultsKeyDown(sender, e);
    }

    private void AttachEditableBreadcrumb(Grid navigation)
    {
        FormatSingleLine(_pathInput);
        System.Windows.Automation.AutomationProperties.SetName(_pathInput, "目录路径");
        Grid.SetColumn(_pathInput, 1);
        navigation.Children.Add(_pathInput);
        _breadcrumbScroll.Background = Brushes.Transparent;
        _breadcrumbScroll.ToolTip = "输入目录路径（Alt+D）";
        _breadcrumbScroll.PreviewMouseLeftButtonDown += (_, e) =>
        {
            for (var element = e.OriginalSource as DependencyObject; element != null && element != _breadcrumbScroll;
                element = InputParent(element))
                if (element is ButtonBase or ScrollBar or TextBlock) return;
            e.Handled = true;
            EditBreadcrumb();
        };
        _pathInput.LostKeyboardFocus += (_, _) => EndBreadcrumbEdit();
        _pathInput.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                if (NavigateToPath(_pathInput.Text))
                {
                    EndBreadcrumbEdit();
                    _results.Focus();
                }
                else _status.Text = "请输入当前资料库中已索引的目录路径。";
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                EndBreadcrumbEdit();
                _results.Focus();
            }
        };
    }

    private void EditBreadcrumb()
    {
        if (_pathInput.Visibility != Visibility.Visible)
        {
            _pathInput.Text = _scopeMode.SelectedIndex == 1 && UnavailableScopeLabel == null
                ? DestinationFor(_scope) ?? "" : "";
            _breadcrumbScroll.Visibility = Visibility.Collapsed;
            _pathInput.Visibility = Visibility.Visible;
        }
        _pathInput.Focus();
        _pathInput.SelectAll();
    }

    private void EndBreadcrumbEdit()
    {
        _breadcrumbScroll.Visibility = Visibility.Visible;
        _pathInput.Visibility = Visibility.Collapsed;
        _pathInput.Clear();
    }

    private bool NavigateToPath(string input)
    {
        input = input.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(input)) return false;
        string path;
        try { path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input)); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
        foreach (var source in _navigationSources.OrderByDescending(item => item.RootPath.Length))
        {
            var relative = Path.GetRelativePath(source.RootPath, path);
            if (relative == ".")
            {
                if (SelectTreeScope(new Scope(source.Name, null, source.Id, null))) return true;
                continue;
            }
            if (Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            if (SelectTreeScope(new Scope(Path.GetFileName(path), null, source.Id, relative))) return true;
        }
        return false;
    }

    private void OnNavigationMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton is not (MouseButton.XButton1 or MouseButton.XButton2)) return;
        e.Handled = true;
        _ = NavigateHistory(e.ChangedButton == MouseButton.XButton1);
    }

    private static bool IsEditingNavigationInput(DependencyObject? source)
    {
        for (var element = source; element != null; element = InputParent(element))
            if (element is TextBoxBase or PasswordBox or ComboBox { IsEditable: true }) return true;
        return false;
    }

    private bool NavigateParentScope()
    {
        if (_scopeMode.SelectedIndex != 1 || _scope.Saved != null || _scope.GroupId != null) return false;
        var root = new Scope("全部文件", null, null, null);
        if (_scope.SourceId is { } sourceId)
        {
            var source = _navigationSources.FirstOrDefault(item => item.Id == sourceId);
            if (source == null) return SelectTreeScope(root);
            if (_scope.Folder is { } folder)
            {
                if (Path.GetDirectoryName(folder) is { Length: > 0 } parentFolder)
                    return SelectTreeScope(new Scope(Path.GetFileName(parentFolder), null, sourceId, parentFolder));
                return SelectTreeScope(new Scope(source.Name, null, sourceId, null));
            }
            if (_navigationSources.FirstOrDefault(item => item.Id == source.ParentSourceId) is { } parentSource)
                return SelectTreeScope(new Scope(parentSource.Name, null, parentSource.Id, null));
            var node = _navigationNodes.FirstOrDefault(item => item.Id == source.NodeId);
            return SelectTreeScope(node == null ? root : new Scope(node.Name, node.Id, null, null));
        }
        if (_scope.NodeId is not { } nodeId) return false;
        var parentId = _navigationNodes.FirstOrDefault(item => item.Id == nodeId)?.ParentId;
        var parent = _navigationNodes.FirstOrDefault(item => item.Id == parentId);
        return SelectTreeScope(parent == null ? root : new Scope(parent.Name, parent.Id, null, null));
    }

    private ScrollAnchor? CaptureScrollAnchor()
    {
        if (_pendingViewportRestore is { } pending) return pending.Anchor;
        if (FindScrollViewer(_results) is not { } viewer || viewer.VerticalOffset <= 0) return null;
        if (viewer.Template?.FindName("PART_ScrollContentPresenter", viewer) is not ScrollContentPresenter viewport ||
            FindResultItemsPanel(viewport) is not { } panel)
            return new(null, -1, viewer.VerticalOffset, _activeView, viewer.ActualWidth);
        foreach (var item in panel.Children.OfType<ListViewItem>())
        {
            if (!item.IsLoaded || item.DataContext is not FileRow row) continue;
            var position = item.TranslatePoint(new Point(), viewport);
            if (position.Y + item.ActualHeight > 0 && position.Y < viewport.ActualHeight)
                return new(row.Item.FullPath, _results.ItemContainerGenerator.IndexFromContainer(item),
                    viewer.VerticalOffset, _activeView, viewer.ActualWidth);
        }
        return new(null, -1, viewer.VerticalOffset, _activeView, viewer.ActualWidth);
    }

    private void RestoreScrollAnchor(ScrollAnchor? anchor, bool sameView = false)
    {
        if (anchor == null)
        {
            _pendingViewportRestore = null;
            FindScrollViewer(_results)?.ScrollToTop();
            return;
        }
        var restore = new ViewportRestore(anchor);
        _pendingViewportRestore = restore;
        // Wait for the new containers, and keep the anchor available while WPF applies the scroll request.
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(_pendingViewportRestore, restore)) return;
            try
            {
                if (FindScrollViewer(_results) is not { } viewer) return;
                var row = _rows.FirstOrDefault(row => string.Equals(row.Item.FullPath, anchor.Path, StringComparison.OrdinalIgnoreCase));
                if (sameView && anchor.View == _activeView && Math.Abs(anchor.Width - viewer.ActualWidth) < 1 &&
                    (row == null || _rows.IndexOf(row) == anchor.Index))
                    viewer.ScrollToVerticalOffset(anchor.Offset);
                else if (row == null)
                    viewer.ScrollToVerticalOffset(anchor.View == _activeView ? anchor.Offset : 0);
                else
                    _results.ScrollIntoView(row);
            }
            finally
            {
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(_pendingViewportRestore, restore)) return;
                    _pendingViewportRestore = null;
                }, DispatcherPriority.ContextIdle);
            }
        }, DispatcherPriority.ContextIdle);
    }

    private Location CurrentLocation() => new(_scope, Request(), _scopeMode.SelectedIndex, _source.SelectedValue as string,
        _scopeModeManual, _sortFollowsQuery, [], null, _preferences.NavigationMode);

    private Location CaptureLocation(Location current)
    {
        if (_pendingHistoryRestore is { } restoring && restoring.Request == current.Request) return restoring;
        // Edits awaiting debounce belong to the new search. History describes the results still on screen.
        var location = _searchDelay.IsEnabled && _presentedLocation is { } presented ? presented : current;
        if (location.Request != _presentedLocation?.Request) return location;
        return location with
        {
            Selection = _results.SelectedItems.OfType<FileRow>().Select(row => row.Item.FullPath).ToArray(),
            Anchor = CaptureScrollAnchor()
        };
    }

    private void TrackRenamedFile(string before, string after)
    {
        bool Matches(string? path) => string.Equals(path, before, StringComparison.OrdinalIgnoreCase);
        Location Remap(Location location)
        {
            return location with
            {
                Selection = location.Selection.Select(path => Matches(path) ? after : path).ToArray(),
                Anchor = location.Anchor is { } anchor && Matches(anchor.Path) ? anchor with { Path = after } : location.Anchor
            };
        }

        foreach (var history in new[] { _backHistory, _forwardHistory })
            for (int i = 0; i < history.Count; i++) history[i] = Remap(history[i]);
        var current = CaptureLocation(CurrentLocation());
        if (current.Selection.Any(Matches) || Matches(current.Anchor?.Path))
            _pendingHistoryRestore = Remap(current);
    }

    private void RememberNavigation(Location previous, Location beforeScopeChange)
    {
        if (beforeScopeChange.NavigationMode == _preferences.NavigationMode && ScopeKey(beforeScopeChange.Scope) == ScopeKey(_scope) &&
            beforeScopeChange.Request == Request()) return;
        PushHistory(_backHistory, previous);
        _forwardHistory.Clear();
        UpdateHistoryButtons();
    }

    private static void PushHistory(List<Location> history, Location location)
    {
        history.Add(location);
        if (history.Count > 30) history.RemoveAt(0);
    }

    private void UpdateHistoryButtons()
    {
        _back.IsEnabled = _backHistory.Count > 0;
        _forward.IsEnabled = _forwardHistory.Count > 0;
    }

    private Task NavigateHistory(bool back)
    {
        var stack = back ? _backHistory : _forwardHistory;
        if (stack.Count == 0) return Task.CompletedTask;
        var current = CaptureLocation(CurrentLocation());
        var location = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        PushHistory(back ? _forwardHistory : _backHistory, current);
        UpdateHistoryButtons();
        _applyingScope = true;
        _loadingTree = true;
        try
        {
            if (_preferences.NavigationMode != location.NavigationMode)
            {
                _preferences = _preferences with { NavigationMode = location.NavigationMode };
                SavePreferences();
            }
            RebuildTreeForScope(location.Scope);
            _loadingTree = true;
            var request = location.Request;
            _scopeModeManual = true;
            _scopeMode.SelectedIndex = location.ScopeMode;
            ApplySearchFilters(request, location.FilterSource);
            _scopeModeManual = location.ScopeManual;
            _sortFollowsQuery = location.SortFollowsQuery;
        }
        finally
        {
            _loadingTree = false;
            _applyingScope = false;
        }
        UpdateScopeHint();
        UpdateBreadcrumb();
        UpdateFilterSummary();
        _pendingHistoryRestore = CurrentLocation() with
        {
            Selection = location.Selection,
            Anchor = location.Anchor
        };
        return SearchAsync();
    }

    private void ApplySearchFilters(SearchRequest request, string? sourceFilter)
    {
        _query.Text = request.Query;
        _kind.SelectedIndex = KindIndex(request.Kind);
        _extension.Text = request.Extension ?? "";
        _tagFilter.Text = request.TagFilter ?? "";
        _untaggedOnly.IsChecked = request.UntaggedOnly;
        _includeSubfolders.IsChecked = request.IncludeSubfolders;
        if (!string.IsNullOrWhiteSpace(request.TagFilter) || request.UntaggedOnly) _advancedFilters.IsChecked = true;
        _online.IsChecked = request.OnlineOnly;
        int sort = SortIndex(request.Sort);
        SetSort(sort, request.SortDescending ?? SortDefaultsDescending(sort));
        SetSourceFilter(sourceFilter);
        _duration.SelectedIndex = request.UnknownVideo ? 4 : request.MinDuration == 1800 ? 3 :
            request.MinDuration == 300 ? 2 : request.MaxDuration == 300 ? 1 : 0;
        _resolution.SelectedIndex = request.MinHeight == 2160 ? 4 : request.MinHeight == 1080 ? 3 :
            request.MinHeight == 720 ? 2 : request.MaxHeight == 720 ? 1 : 0;
        _watch.SelectedIndex = request.WatchState switch { "Unmarked" => 1, "ToWatch" => 2, "Watched" => 3, _ => 0 };
        _favorites.IsChecked = request.FavoritesOnly;
    }
}
