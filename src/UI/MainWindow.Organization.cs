using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using FileLibrary.Core;

namespace FileLibrary.UI;

public sealed partial class MainWindow
{
    private RadioButton _sourceNavigation = null!, _groupNavigation = null!;
    private readonly UniformGrid _navigationActions = new() { Columns = 2, Margin = new Thickness(0, 0, 0, 6) };
    private Button _addSourceAction = null!, _addCategoryAction = null!, _createGroupAction = null!, _groupAddSourceAction = null!;
    private readonly TextBox _tagFilter = new();
    private readonly CheckBox _untaggedOnly = new() { Content = "无标签", VerticalAlignment = VerticalAlignment.Center };
    private Scope? _sourceModeScope;
    private Scope? _groupModeScope;
    private bool _organizationBusy;

    private void BuildOrganizationNavigation(StackPanel header)
    {
        var modes = new UniformGrid { Columns = 2, Height = UiTheme.ControlHeight, Margin = new Thickness(0, 0, 0, 6) };
        System.Windows.Automation.AutomationProperties.SetName(modes, "导航方式");
        _sourceNavigation = NavigationSegment("来源目录", "sources");
        _groupNavigation = NavigationSegment("自定义分组", "groups");
        var leftGap = new Thickness(0, 0, 3, 0);
        var rightGap = new Thickness(3, 0, 0, 0);
        _sourceNavigation.Margin = leftGap;
        _groupNavigation.Margin = rightGap;
        modes.Children.Add(_sourceNavigation);
        modes.Children.Add(_groupNavigation);
        header.Children.Add(modes);
        _addSourceAction = Button("添加来源", AddSource, true, "drive");
        _addCategoryAction = Button("新建分类", AddCategory, icon: "folder");
        _createGroupAction = Button("新建分组", CreateGroup, true, "folder");
        _groupAddSourceAction = Button("添加来源", AddSource, icon: "drive");
        _addSourceAction.Margin = _createGroupAction.Margin = leftGap;
        _addCategoryAction.Margin = _groupAddSourceAction.Margin = rightGap;
        foreach (var action in new[] { _addSourceAction, _addCategoryAction, _createGroupAction, _groupAddSourceAction })
            _navigationActions.Children.Add(action);
        header.Children.Add(_navigationActions);
        UpdateNavigationActions();
    }

    private RadioButton NavigationSegment(string label, string mode)
    {
        var segment = new RadioButton { Content = label, FontSize = 12,
            Style = (Style)FindResource(typeof(ToggleButton)) };
        segment.Click += (_, _) => SwitchOrganizationMode(mode);
        return segment;
    }

    private void UpdateNavigationActions()
    {
        bool groups = _preferences.NavigationMode == "groups";
        _sourceNavigation.IsChecked = !groups;
        _groupNavigation.IsChecked = groups;
        _addSourceAction.Visibility = _addCategoryAction.Visibility = groups ? Visibility.Collapsed : Visibility.Visible;
        _createGroupAction.Visibility = _groupAddSourceAction.Visibility = groups ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SwitchOrganizationMode(string mode)
    {
        if (_preferences.NavigationMode == mode) return;
        var current = CurrentLocation();
        var previous = CaptureLocation(current);
        if (_preferences.NavigationMode == "groups") _groupModeScope = _scope;
        else _sourceModeScope = _scope;
        _preferences = _preferences with { NavigationMode = mode };
        SavePreferences();
        RebuildTreeForScope((mode == "groups" ? _groupModeScope : _sourceModeScope) ?? new Scope("全部文件", null, null, null));
        _applyingScope = true;
        try
        {
            _scopeModeManual = true;
            if (_scope.Saved is { } saved)
            {
                _sortFollowsQuery = false;
                _scopeMode.SelectedIndex = saved.Request is { NodeId: not null } or { SourceId: not null } or
                    { FolderRelativePath: not null } or { GroupId: not null } ? 1 : 0;
                ApplySearchFilters(saved.Request, saved.Request.SourceId);
            }
            else
            {
                if (current.Scope.Saved is not null)
                {
                    _sortFollowsQuery = true;
                    SetSort(string.IsNullOrWhiteSpace(_query.Text) ? 1 : 0, false);
                }
                _scopeMode.SelectedIndex = 1;
                SetSourceFilter(TreeSourceId);
            }
        }
        finally { _applyingScope = false; }
        UpdateScopeHint();
        UpdateBreadcrumb();
        RememberNavigation(previous, current);
        SubmitSearch();
    }

    private void PopulateFileGroups()
    {
        var groups = _navigationGroups;
        foreach (var group in groups)
        {
            var item = Tree(TreeLabel("folder", $"{group.Name}（{group.FileCount:N0}）"),
                new Scope(group.Name, null, null, null, GroupId: group.Id), group);
            item.ToolTip = $"{group.Name}\n{group.FileCount:N0} 个文件";
            _tree.Items.Add(item);
        }
        if (groups.Count == 0)
        {
            var empty = Tree("尚无分组，点击“新建分组”", null);
            empty.IsEnabled = false;
            _tree.Items.Add(empty);
        }
    }

    private void BuildTagFilters(StackPanel panel)
    {
        var line = new WrapPanel();
        _tagFilter.Width = 190;
        FormatSingleLine(_tagFilter);
        _tagFilter.MaxLength = 1000;
        _tagFilter.ToolTip = "完整标签；多个标签用逗号或分号分隔，须全部匹配。标签可包含空格。";
        System.Windows.Automation.AutomationProperties.SetName(_tagFilter, "精确标签筛选");
        _tagFilter.TextChanged += (_, _) => DebounceSearch();
        _untaggedOnly.Checked += (_, _) => DebounceSearch();
        _untaggedOnly.Unchecked += (_, _) => DebounceSearch();
        foreach (var element in new FrameworkElement[] { FilterLabel("标签"), _tagFilter, _untaggedOnly })
        {
            element.Margin = new Thickness(0, 0, 6, 4);
            line.Children.Add(element);
        }
        panel.Children.Insert(1, line);
    }

    private async void CreateGroup()
    {
        var name = AskText("新建分组", "分组名称", "");
        if (name == null) return;
        FileGroup? created = null;
        await MutateOrganizationAsync(() => { created = _store.CreateFileGroup(name, _privacyMode); }, "已新建分组。");
        if (created == null) return;
        SwitchOrganizationMode("groups");
        SelectTreeScope(new Scope(created.Name, null, null, null, GroupId: created.Id));
    }

    private void RenameGroup(FileGroup group)
    {
        var name = AskText("重命名分组", "分组名称", group.Name);
        if (name != null) _ = MutateOrganizationAsync(() => _store.RenameFileGroup(group.Id, name), "已重命名分组。");
    }

    private void RemoveGroup(FileGroup group)
    {
        if (MessageBox.Show(this, $"移除“{group.Name}”及其分组关联？原文件会保留，引用此组的智能列表将为空。", "移除分组",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _ = MutateOrganizationAsync(() => _store.RemoveFileGroup(group.Id), "已移除分组，原文件已保留。");
    }

    private void RenameSmartList(SavedSearch search)
    {
        var name = AskText("重命名智能列表", "列表名称", search.Name);
        if (name != null) _ = MutateOrganizationAsync(() => _store.RenameSavedSearch(search.Id, name), "已重命名智能列表。");
    }

    private async Task<bool> MutateOrganizationAsync(Action mutation, string message)
    {
        if (_organizationBusy) { _status.Text = "正在更新分组或智能列表，请稍候。"; return false; }
        _organizationBusy = true;
        _status.Text = "正在更新…";
        try
        {
            await Task.Run(mutation);
            if (!IsLoaded) return false;
            await RefreshAfterFileEdit();
            _status.Text = message;
            return true;
        }
        catch (Exception ex) { Error(ex); return false; }
        finally { _organizationBusy = false; }
    }

    private void AddGroupFileActions(ContextMenu menu, IReadOnlyList<FileItem> items)
    {
        AddFileAction(menu, "加入分组…", () => AddSelectedToGroup(items));
        var groupId = Request().GroupId;
        if (groupId != null)
            AddFileAction(menu, "从当前分组移除", () => ChangeGroupMembership(groupId, items, true));
    }

    private void AddSelectedToGroup(IReadOnlyList<FileItem> items)
    {
        try
        {
            var groups = _store.GetFileGroups(_privacyMode);
            if (groups.Count == 0) { _status.Text = "请先在左侧新建分组，再加入所选文件。"; return; }
            var name = AskChoice($"加入分组（{items.Count:N0} 项）", groups.Select(group => group.Name).ToArray());
            if (name != null && groups.FirstOrDefault(group => group.Name == name) is { } selected)
                ChangeGroupMembership(selected.Id, items, false);
        }
        catch (Exception ex) { Error(ex); }
    }

    private async void ChangeGroupMembership(string groupId, IReadOnlyList<FileItem> items, bool remove)
    {
        var toastGeneration = _privacyGeneration;
        int changed = 0;
        var paths = items.Select(item => item.FullPath).ToArray();
        var succeeded = await MutateOrganizationAsync(() => changed = remove
            ? _store.RemoveFromFileGroup(groupId, paths) : _store.AddToFileGroup(groupId, paths), "分组已更新。");
        if (succeeded && IsLoaded) _status.Text = remove ? $"已从分组移除 {changed:N0} 项。" : $"已加入分组 {changed:N0} 项；其余项目已在分组中。";
        if (succeeded && !remove && changed > 0) ShowOperationToast(toastGeneration, $"已加入分组 · {changed:N0} 项");
    }
}
