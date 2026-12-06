using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using FileLibrary.Core;
using Forms = System.Windows.Forms;

namespace FileLibrary.UI;

internal sealed class SettingsWindow : Window
{
    private readonly UiPreferences _original;
    private readonly ThumbnailCache _thumbnails;
    private readonly Func<Task<string>> _backupLibrary;
    private readonly Action<UiPreferences> _save;
    private readonly ComboBox _theme = new() { SelectedValuePath = nameof(ComboBoxItem.Tag) };
    private readonly CheckBox _crop = new() { Content = "填满网格（可能裁边）" };
    private readonly ComboBox _images = Choice("256 MB", "512 MB", "1024 MB", "2048 MB");
    private readonly ComboBox _videos = Choice("64 MB", "256 MB", "1024 MB");
    private readonly CheckBox _enabled = new() { Content = "启用 AI 建议" };
    private readonly RadioButton _local = new() { Content = "LM Studio（本机）", GroupName = "aiMode" };
    private readonly RadioButton _external = new() { Content = "外部兼容服务", GroupName = "aiMode" };
    private readonly TextBox _url = new();
    private readonly PasswordBox _key = new();
    private readonly Button _clearKey = new() { Content = "清除密钥" };
    private readonly ComboBox _model = new() { IsEditable = true, MinWidth = 220 };
    private readonly CheckBox _visual = new() { Content = "允许视觉建议（每次运行仍需确认）" };
    private readonly CheckBox _fastLocal = new() { Content = "本地快速模式（关闭思考）",
        ToolTip = "适用于可关闭思考的本地模型；取消后沿用模型默认设置。" };
    private readonly ComboBox _outputTokens = Choice("2048", "4096", "8192");
    private readonly ComboBox _requestTimeout = Choice("2 分钟", "5 分钟", "10 分钟");
    private readonly CheckBox _proxy = new() { Content = "使用代理" };
    private readonly TextBox _proxyUri = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _commandStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _test = new() { Content = "测试连接并获取模型", MinWidth = 150 };
    private readonly Button _clear = new() { Content = "清理缓存", MinWidth = 96 };
    private readonly Button _backup = new() { Content = "备份资料库", MinWidth = 96 };
    private readonly CheckBox _requirePrivacyPassword = new() { Content = "进入隐私空间时要求密码" };
    private readonly CancellationTokenSource _closing = new();
    private bool _keyChanged;
    private bool _clearKeyRequested;
    private bool _saved;

    public SettingsWindow(UiPreferences preferences, ThumbnailCache thumbnails, Func<Task<string>> backupLibrary,
        Action<UiPreferences> save, bool privacyPasswordEnabled, Func<Window, bool, bool> changePrivacyPassword,
        bool canBackup)
    {
        _original = preferences;
        _thumbnails = thumbnails;
        _backupLibrary = backupLibrary;
        _save = save;
        _backup.Visibility = canBackup ? Visibility.Visible : Visibility.Collapsed;
        _requirePrivacyPassword.IsChecked = privacyPasswordEnabled;
        _requirePrivacyPassword.Click += (_, _) =>
        {
            bool enabled = _requirePrivacyPassword.IsChecked == true;
            if (!changePrivacyPassword(this, enabled)) _requirePrivacyPassword.IsChecked = !enabled;
        };
        Title = "设置";
        Width = 680;
        Height = 700;
        MinWidth = 480;
        MinHeight = 430;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        Background = UiTheme.Canvas;
        Foreground = UiTheme.Ink;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        UiTheme.Install(this);
        foreach (var button in new[] { _test, _clear, _backup, _clearKey })
        {
            UiTheme.FormatControl(button);
            button.Background = UiTheme.Surface;
            button.Foreground = UiTheme.Ink;
            button.BorderBrush = UiTheme.Border;
            button.BorderThickness = new Thickness(1);
        }

        foreach (var (id, label) in UiTheme.Themes)
            _theme.Items.Add(new ComboBoxItem { Content = label, Tag = id });
        _theme.SelectedValue = preferences.ThemeId == "gray" ? "light" : UiTheme.NormalizeId(preferences.ThemeId);
        _theme.SelectionChanged += (_, _) =>
        {
            if (_theme.SelectedValue is string id) UiTheme.Apply(id);
        };
        _crop.IsChecked = preferences.CropThumbnails;
        _images.SelectedIndex = preferences.ImageCacheMegabytes switch { 256 => 0, 1024 => 2, 2048 => 3, _ => 1 };
        _videos.SelectedIndex = (preferences.VideoCacheMegabytes ?? thumbnails.VideoCacheMegabytes) switch
            { 256 => 1, 1024 => 2, _ => 0 };
        var ai = preferences.AiConnection.Options;
        _enabled.IsChecked = ai.Enabled;
        _local.IsChecked = ai.LocalMode;
        _external.IsChecked = !ai.LocalMode;
        _url.Text = ai.BaseUrl;
        _model.Text = ai.Model;
        _visual.IsChecked = ai.Visual;
        _fastLocal.IsChecked = ai.LocalFastMode;
        _fastLocal.IsEnabled = ai.LocalMode;
        _outputTokens.SelectedIndex = ai.LocalMaxOutputTokens switch { 2048 => 0, 8192 => 2, _ => 1 };
        _requestTimeout.SelectedIndex = ai.LocalTimeoutSeconds switch { 120 => 0, 600 => 2, _ => 1 };
        _outputTokens.ToolTip = "包含思考与最终建议；未完成的输出保留为失败项。8192须为输入和输出预留足够上下文（本机验收使用16384）。本机独立思考预算未生效。";
        _outputTokens.IsEnabled = _requestTimeout.IsEnabled = ai.LocalMode;
        _local.Checked += (_, _) => _fastLocal.IsEnabled = _outputTokens.IsEnabled = _requestTimeout.IsEnabled = true;
        _local.Unchecked += (_, _) => _fastLocal.IsEnabled = _outputTokens.IsEnabled = _requestTimeout.IsEnabled = false;
        _proxy.IsChecked = ai.UseProxy;
        _proxyUri.Text = ai.ProxyUri;
        _key.PasswordChanged += (_, _) => { _keyChanged = true; if (_key.Password.Length > 0) _clearKeyRequested = false; };
        _clearKey.Click += (_, _) => { _key.Password = ""; _clearKeyRequested = true; _status.Text = "保存设置后将清除密钥。"; };
        _test.Click += async (_, _) => await TestConnectionAsync();
        _clear.Click += async (_, _) => await RunCommandAsync(_clear, async () => { await _thumbnails.ClearAllAsync(); return "缓存已清理。"; });
        _backup.Click += async (_, _) => await RunCommandAsync(_backup, async () => "资料库已备份：" + await _backupLibrary());
        _proxy.Checked += (_, _) => _proxyUri.IsEnabled = true;
        _proxy.Unchecked += (_, _) => _proxyUri.IsEnabled = false;
        _proxyUri.IsEnabled = ai.UseProxy;
        Content = BuildLayout();
        SourceInitialized += (_, _) => FitToWorkArea();
        DpiChanged += (_, _) => FitToWorkArea();
        Closed += (_, _) =>
        {
            if (!_saved) UiTheme.Apply(_original.ThemeId);
            _closing.Cancel();
            _closing.Dispose();
        };
    }

    private UIElement BuildLayout()
    {
        var layout = new DockPanel();
        layout.SetResourceReference(Panel.BackgroundProperty, UiTheme.CanvasTextureKey);
        var footer = new DockPanel { Margin = new Thickness(20, 12, 20, 16), LastChildFill = false };
        DockPanel.SetDock(footer, Dock.Bottom);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", MinWidth = 88,
            IsCancel = true, Background = UiTheme.Surface, Foreground = UiTheme.Ink, BorderBrush = UiTheme.Border,
            BorderThickness = new Thickness(1) };
        var save = new Button { Content = "保存", MinWidth = 88, IsDefault = true,
            Background = UiTheme.Accent, Foreground = UiTheme.OnAccent, BorderBrush = UiTheme.Accent,
            BorderThickness = new Thickness(1) };
        UiTheme.FormatControl(cancel);
        UiTheme.FormatControl(save);
        save.Click += (_, _) => SaveAndClose();
        cancel.Click += (_, _) => Close();
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        layout.Children.Add(footer);

        var content = new StackPanel { Margin = new Thickness(24, 18, 24, 20) };
        content.Children.Add(Heading("外观与显示"));
        content.Children.Add(Row("主题", _theme));
        content.Children.Add(Row("图片显示", _crop));
        content.Children.Add(Heading("资料库与缓存"));
        content.Children.Add(Row("图片缓存上限", _images));
        content.Children.Add(Row("视频缓存上限", _videos));
        content.Children.Add(new TextBlock { Text = "清理缓存和备份会立即执行，不受取消设置影响。", Margin = new Thickness(0, 2, 0, 8), Foreground = UiTheme.Muted });
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(150, 0, 0, 8) };
        commands.Children.Add(_clear);
        commands.Children.Add(_backup);
        content.Children.Add(commands);
        _commandStatus.Margin = new Thickness(150, 0, 0, 4);
        content.Children.Add(_commandStatus);
        content.Children.Add(Heading("隐私空间"));
        content.Children.Add(Row("入口锁", _requirePrivacyPassword));
        content.Children.Add(new TextBlock
        {
            Text = "仅锁定应用入口，不加密文件。确认密码后立即生效。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(150, 0, 0, 8), Foreground = UiTheme.Muted
        });
        content.Children.Add(Heading("本地与外部 AI"));
        content.Children.Add(Row("AI 建议", _enabled));
        var modes = new StackPanel { Orientation = Orientation.Horizontal };
        UiTheme.FormatControl(_local);
        UiTheme.FormatControl(_external);
        modes.Children.Add(_local);
        modes.Children.Add(_external);
        content.Children.Add(Row("服务模式", modes));
        content.Children.Add(Row("服务地址", _url));
        var keyRow = new Grid();
        keyRow.ColumnDefinitions.Add(new ColumnDefinition());
        keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _key.Height = _key.MinHeight = UiTheme.ControlHeight;
        _key.VerticalAlignment = _key.VerticalContentAlignment = VerticalAlignment.Center;
        _key.Margin = UiTheme.InlineItemMargin;
        keyRow.Children.Add(_key);
        Grid.SetColumn(_clearKey, 1);
        keyRow.Children.Add(_clearKey);
        content.Children.Add(Row("API Key", keyRow));
        content.Children.Add(new TextBlock { Text = KeyHint(), Margin = new Thickness(150, 0, 0, 8), Foreground = UiTheme.Muted });
        var modelRow = new Grid();
        modelRow.ColumnDefinitions.Add(new ColumnDefinition());
        modelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _model.MinWidth = 80;
        UiTheme.FormatControl(_model);
        modelRow.Children.Add(_model);
        Grid.SetColumn(_test, 1);
        modelRow.Children.Add(_test);
        content.Children.Add(Row("模型", modelRow));
        _status.Margin = new Thickness(150, 0, 0, 8);
        content.Children.Add(_status);
        content.Children.Add(Row("视觉建议", _visual));
        content.Children.Add(Row("批量速度", _fastLocal));
        content.Children.Add(Row("总输出 token 上限", _outputTokens));
        content.Children.Add(Row("本地单文件超时", _requestTimeout));
        content.Children.Add(Row("代理", _proxy));
        content.Children.Add(Row("代理地址", _proxyUri));
        layout.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content });
        return layout;
    }

    private void SaveAndClose()
    {
        try
        {
            var draft = _original with
            {
                ThemeId = UiTheme.NormalizeId(_theme.SelectedValue as string),
                CropThumbnails = _crop.IsChecked == true,
                ImageCacheMegabytes = CacheSize(_images),
                VideoCacheMegabytes = CacheSize(_videos),
                Ai = BuildConnection()
            };
            _save(draft);
            _saved = true;
            DialogResult = true;
        }
        catch (Exception ex) { MessageBox.Show(this, "设置保存失败：" + ex.Message, "保存失败", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private AiConnectionSettings BuildConnection()
    {
        var original = _original.AiConnection;
        var options = original.Options with
        {
            Enabled = _enabled.IsChecked == true,
            LocalMode = _local.IsChecked == true,
            BaseUrl = _url.Text.Trim(),
            Model = _model.Text.Trim(),
            Visual = _visual.IsChecked == true,
            LocalFastMode = _fastLocal.IsChecked == true,
            LocalMaxOutputTokens = _outputTokens.SelectedIndex switch { 0 => 2048, 2 => 8192, _ => 4096 },
            LocalTimeoutSeconds = _requestTimeout.SelectedIndex switch { 0 => 120, 2 => 600, _ => 300 },
            UseProxy = _proxy.IsChecked == true,
            ProxyUri = _proxyUri.Text.Trim()
        };
        AiSuggestionService.ValidateOptions(options);
        var connection = original with { Options = options };
        return _clearKeyRequested ? connection.WithApiKey(null) :
            _keyChanged && _key.Password.Length > 0 ? connection.WithApiKey(_key.Password) : connection;
    }

    private async Task TestConnectionAsync()
    {
        try
        {
            var connection = BuildConnection();
            _test.IsEnabled = false;
            _status.Text = "正在连接…";
            using var service = new AiSuggestionService(connection.Options, connection.ReadApiKey());
            var models = await service.GetModelsAsync(_closing.Token);
            if (_closing.IsCancellationRequested) return;
            var selected = _model.Text;
            _model.Items.Clear();
            foreach (var model in models) _model.Items.Add(model);
            _model.Text = selected;
            _status.Text = models.Count == 0 ? "连接成功，服务未返回模型。" : $"连接成功，找到 {models.Count} 个模型。";
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        catch (Exception ex) { if (!_closing.IsCancellationRequested) _status.Text = "连接失败：" + ex.Message; }
        finally { if (!_closing.IsCancellationRequested) _test.IsEnabled = true; }
    }

    private async Task RunCommandAsync(Button button, Func<Task<string>> operation)
    {
        button.IsEnabled = false;
        try { _commandStatus.Text = await operation(); }
        catch (Exception ex) { _commandStatus.Text = "操作失败：" + ex.Message; }
        finally { if (!_closing.IsCancellationRequested) button.IsEnabled = true; }
    }

    private void FitToWorkArea()
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is null) return;
        var screen = Forms.Screen.FromHandle(new WindowInteropHelper(Owner ?? this).Handle).WorkingArea;
        var transform = source.CompositionTarget.TransformFromDevice;
        var topLeft = transform.Transform(new Point(screen.Left, screen.Top));
        var bottomRight = transform.Transform(new Point(screen.Right, screen.Bottom));
        MaxWidth = Math.Max(1, bottomRight.X - topLeft.X - 24);
        MaxHeight = Math.Max(1, bottomRight.Y - topLeft.Y - 24);
        MinWidth = Math.Min(MinWidth, MaxWidth);
        MinHeight = Math.Min(MinHeight, MaxHeight);
        Width = Math.Min(Width, MaxWidth);
        Height = Math.Min(Height, MaxHeight);
        if (!ShowActivated) return;
        var owner = Owner;
        Left = Math.Clamp(owner is null ? topLeft.X + 12 : owner.Left + (owner.ActualWidth - Width) / 2,
            topLeft.X + 12, Math.Max(topLeft.X + 12, bottomRight.X - Width - 12));
        Top = Math.Clamp(owner is null ? topLeft.Y + 12 : owner.Top + (owner.ActualHeight - Height) / 2,
            topLeft.Y + 12, Math.Max(topLeft.Y + 12, bottomRight.Y - Height - 12));
    }

    private static int CacheSize(ComboBox combo) => int.Parse(((string)combo.SelectedItem).Split(' ')[0],
        System.Globalization.CultureInfo.InvariantCulture);

    private string KeyHint() => _original.AiConnection.EncryptedApiKey is null
        ? "留空表示不使用密钥。" : "已保存密钥；留空会保留，点击“清除密钥”可移除。";

    private static ComboBox Choice(params string[] values)
    {
        var combo = new ComboBox { MinWidth = 140 };
        foreach (var value in values) combo.Items.Add(value);
        return combo;
    }

    private static TextBlock Heading(string value) => new()
    {
        Text = value, FontWeight = FontWeights.SemiBold, FontSize = 15,
        Margin = new Thickness(0, 12, 0, 8)
    };

    private static Grid Row(string label, UIElement control)
    {
        if (control is Control input) UiTheme.FormatControl(input);
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var title = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(title);
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }
}
