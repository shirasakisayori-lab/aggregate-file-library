using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using FileLibrary.Core;

namespace FileLibrary.UI;

public sealed partial class MainWindow
{
    private bool _privacyMode;
    private readonly PrivacyEntryLock _privacyLock;
    private readonly ToggleButton _privacyToggle = new();
    private readonly TextBlock _privacyHeader = new() { Text = "隐私空间 · 仅显示隐私目录", FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6), Visibility = Visibility.Collapsed };
    private bool _changingPrivacy;
    private bool _changingPrivacyGroup;
    private long _handledPrivacyRevision = -1;
    private long _privacyGeneration;

    private void BuildPrivacyNavigation(StackPanel header)
    {
        FormatSingleLine(_privacyToggle);
        _privacyToggle.Margin = new Thickness(0, 0, 0, 6);
        var badge = UiIcons.Badge("privacy", 20);
        badge.Margin = new Thickness(0, 0, 6, 0);
        _privacyToggle.Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { badge, Text("隐私空间") } };
        System.Windows.Automation.AutomationProperties.SetName(_privacyToggle, "隐私空间");
        _privacyToggle.ToolTip = "Ctrl+Shift+P";
        _privacyToggle.Click += (_, _) => SetPrivacyMode(_privacyToggle.IsChecked == true);
        header.Children.Add(_privacyToggle); header.Children.Add(_privacyHeader);
    }

    private void InstallPrivacyMode()
    {
        _store.PrivacyChanged += OnPrivacyChanged;
        Closing += (_, _) => { if (_privacyMode) SetPrivacyMode(false); };
        Closed += (_, _) => _store.PrivacyChanged -= OnPrivacyChanged;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.P || Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Shift)) return;
            e.Handled = true; SetPrivacyMode(!_privacyMode);
        };
    }

    private void OnPrivacyChanged()
    {
        if (!Dispatcher.CheckAccess()) { if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(OnPrivacyChanged)); return; }
        if (!IsLoaded) return;
        var main = _main ?? this;
        if (main._handledPrivacyRevision == _store.PrivacyRevision) return;
        main._handledPrivacyRevision = _store.PrivacyRevision;
        foreach (var window in main._secondaryWindows.Prepend(main).ToArray())
        { window._backHistory.Clear(); window._forwardHistory.Clear(); }
        main.SetPrivacyMode(false, force: true);
        _ = main.ClearReclassifiedThumbnailsAsync();
    }

    private async Task ClearReclassifiedThumbnailsAsync()
    {
        try { await _thumbs.ClearAllAsync(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.Text = "旧缩略图缓存未能完全清理，请检查资料目录权限。";
        }
    }

    private void SetPrivacyMode(bool enabled, bool force = false)
    {
        var main = _main ?? this;
        if (main._changingPrivacyGroup) return;
        var windows = main._secondaryWindows.Prepend(main).ToArray();
        if (!force && windows.All(window => window._privacyMode == enabled)) return;
        main._changingPrivacyGroup = true;
        try
        {
            var revision = _store.PrivacyRevision;
            if (enabled && !main._privacyMode && _privacyLock.Enabled &&
                (!AskPrivacyPassword(this) || revision != _store.PrivacyRevision || !IsVisible))
            {
                _privacyToggle.IsChecked = false;
                return;
            }
            if (force || !enabled && _store.AiJobs.ActivePrivacyMode == true) _store.AiJobs.Pause();
            main._cutFiles = null;
            // One cache generation change precedes all new searches; late old-scope work cannot re-enter memory.
            _thumbs.PurgeMemory();
            foreach (var window in windows) window.SetPrivacyModeCore(enabled, force);
        }
        finally { main._changingPrivacyGroup = false; }
    }

    private void SetPrivacyModeCore(bool enabled, bool force = false)
    {
        if (_changingPrivacy || (!force && _privacyMode == enabled)) return;
        _changingPrivacy = true;
        _privacyGeneration++;
        try
        {
            CloseTileHoverPreview();
            EndBreadcrumbEdit();
            ClearSubfolderCards();
            _searchDelay.Stop(); _searchCancel?.Cancel(); _detailCancel?.Cancel(); _scanCancel?.Cancel();
            _thumbnailCancel.Cancel(); _thumbnailCancel.Dispose(); _thumbnailCancel = new();
            FinishResultPointer();
            foreach (Window dialog in OwnedWindows.Cast<Window>().ToArray()) dialog.Close();
            _privacyMode = enabled; _privacyToggle.IsChecked = enabled;
            _privacyHeader.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            _backHistory.RemoveAll(location => location.Request.PrivacyMode);
            _forwardHistory.RemoveAll(location => location.Request.PrivacyMode);
            _presentedLocation = null; _pendingHistoryRestore = null; _pendingViewportRestore = null;
            _sourceModeScope = null; _groupModeScope = null; _scope = new("全部文件", null, null, null);
            _rows.Clear(); _detail.Children.Clear(); _detailTags.Children.Clear(); _total = 0; _commonTags = null;
            _dropBasket.Clear(); _cutFiles = null; _activeLibraryDrag = null; UpdateDropBasket();
            _loadingTree = true; _applyingScope = true;
            try
            {
                _query.Clear(); _extension.Clear(); _tagFilter.Clear(); _untaggedOnly.IsChecked = false;
                _kind.SelectedIndex = 0; _favorites.IsChecked = false; _scopeMode.SelectedIndex = 1;
                _scopeModeManual = false; SetSourceFilter(null);
            }
            finally { _loadingTree = false; _applyingScope = false; }
            RebuildTreeForScope(_scope); UpdateHistoryButtons(); ShowDetails();
            _status.Text = enabled ? "隐私空间 · 仅显示隐私目录" : "全部文件";
            if (IsLoaded) _ = SearchAsync();
        }
        finally { _changingPrivacy = false; }
    }

    private bool CanBackupProfile() => _privacyMode || !_store.HasPrivateData();

    private Task<string> BackupVisibleProfileAsync()
    {
        if (!CanBackupProfile()) throw new InvalidOperationException("请先进入隐私空间，再备份完整资料库。");
        return Task.Run(_store.CreateBackup);
    }

    private bool AskPrivacyPassword(Window owner, bool? setting = null)
    {
        var title = setting switch { true => "设置隐私空间密码", false => "关闭隐私空间入口密码", _ => "解锁隐私空间" };
        var window = FormDialog(title, 430);
        window.Owner = owner;
        var panel = new StackPanel();
        panel.Children.Add(FormLabel("密码只锁定聚合文件库的入口，原文件和资料库仍可在应用之外读取。", muted: true));
        var password = AddPasswordBox(setting == true ? "新密码（8–256 字符）" : "密码");
        PasswordBox? confirmation = setting == true ? AddPasswordBox("再次输入密码") : null;
        var status = FormLabel("", muted: true);
        status.Margin = new Thickness(0, 8, 0, 0);
        System.Windows.Automation.AutomationProperties.SetLiveSetting(status, System.Windows.Automation.AutomationLiveSetting.Polite);
        panel.Children.Add(status);
        bool closed = false;
        window.Closed += (_, _) => { closed = true; password.Clear(); confirmation?.Clear(); };
        Button confirm = null!;
        confirm = FormContent(window, panel, setting is null ? "解锁" : "确认", Apply);
        window.Loaded += (_, _) => password.Focus();
        return window.ShowDialog() == true;

        PasswordBox AddPasswordBox(string label)
        {
            var box = new PasswordBox { MaxLength = 256, Height = UiTheme.ControlHeight,
                VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            var caption = FormLabel(label);
            caption.Margin = new Thickness(0, 9, 0, 0);
            panel.Children.Add(caption);
            panel.Children.Add(box);
            return box;
        }

        async void Apply()
        {
            if (!confirm.IsEnabled) return;
            string entered = password.Password;
            if (setting == true && (entered.Length < 8 || string.IsNullOrWhiteSpace(entered)))
            { status.Text = "请输入 8–256 个字符的密码。"; return; }
            if (confirmation is not null && !StringComparer.Ordinal.Equals(entered, confirmation.Password))
            { status.Text = "两次输入的密码不一致。"; return; }
            if (entered.Length == 0) { status.Text = "请输入密码。"; return; }
            password.Clear(); confirmation?.Clear();
            confirm.IsEnabled = password.IsEnabled = false;
            if (confirmation is not null) confirmation.IsEnabled = false;
            status.Text = setting == true ? "正在设置…" : "正在验证…";
            byte[]? verifier = null;
            try
            {
                if (setting == true)
                    verifier = await Task.Run(() => PrivacyEntryLock.CreateVerifier(entered));
                else if (!await Task.Run(() => _privacyLock.Verify(entered)))
                {
                    if (!closed) status.Text = "密码不正确，请重试。";
                    return;
                }
                if (closed) return;
                if (verifier is not null) _privacyLock.Enable(verifier);
                else if (setting == false) _privacyLock.Disable();
                window.DialogResult = true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                if (!closed) status.Text = "密码验证记录无法读取或保存，请检查资料目录权限。";
            }
            finally
            {
                if (verifier is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(verifier);
                if (!closed)
                {
                    confirm.IsEnabled = password.IsEnabled = true;
                    if (confirmation is not null) confirmation.IsEnabled = true;
                    password.Focus();
                }
            }
        }
    }

    private IReadOnlyList<LibraryNode> VisibleNavigationNodes(IReadOnlyList<SourceRoot> sources)
    {
        var all = _store.GetNodes();
        var byId = all.ToDictionary(node => node.Id);
        void IncludeAncestors(HashSet<string> included, IEnumerable<string> starts)
        {
            foreach (var start in starts)
            {
                string? id = start;
                while (id is not null && byId.TryGetValue(id, out var node) && included.Add(id))
                    id = node.ParentId;
            }
        }
        var populated = new HashSet<string>();
        IncludeAncestors(populated, _store.GetSources().Select(source => source.NodeId));
        var visible = new HashSet<string>();
        IncludeAncestors(visible, sources.Select(source => source.NodeId));
        IncludeAncestors(visible, all.Where(node => node.IsPrivate == _privacyMode && !populated.Contains(node.Id))
            .Select(node => node.Id));
        return all.Where(node => visible.Contains(node.Id)).ToArray();
    }
}
