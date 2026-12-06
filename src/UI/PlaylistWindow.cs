using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using FileLibrary.Core;
using Microsoft.Win32;

namespace FileLibrary.UI;

internal sealed class PlaylistWindow : Window
{
    private readonly LibraryStore store;
    private readonly Action<string> status;
    private readonly Func<IReadOnlyList<long>, Task<string>>? deliverToFoobar;
    private readonly bool containsPrivateFiles;
    private readonly ObservableCollection<PlaylistRow> rows;
    private readonly ListView list;
    private readonly Button up, down, refresh, export, open;
    private readonly Button? deliver;
    private readonly CheckBox skip, preview;
    private readonly TextBlock summary;
    private readonly TextBlock deliveryStatus = new() { Foreground = UiTheme.Muted, TextWrapping = TextWrapping.Wrap };
    private readonly CancellationTokenSource lifetime = new();
    private int unavailable;
    private bool checking, checkedOnce, sending;

    public PlaylistWindow(Window owner, LibraryStore store, IReadOnlyList<FileItem> files, string range, Action<string> status,
        Func<IReadOnlyList<long>, Task<string>>? deliverToFoobar = null)
    {
        this.store = store;
        this.status = status;
        this.deliverToFoobar = deliverToFoobar;
        rows = new(files.Select(file => new PlaylistRow(file)));
        containsPrivateFiles = files.Any(file => file.IsPrivate);

        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Title = "整理播放列表";
        Width = 780;
        Height = 490;
        MinWidth = 615;
        MinHeight = 350;
        Background = UiTheme.Canvas;
        Foreground = UiTheme.Ink;
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        UiTheme.Install(this);

        var body = new DockPanel { Margin = new Thickness(16) };
        body.SetResourceReference(Panel.BackgroundProperty, UiTheme.CanvasTextureKey);
        Content = body;
        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(toolbar, Dock.Top);
        body.Children.Add(toolbar);
        var sort = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(sort, Dock.Right);
        toolbar.Children.Add(sort);
        up = AddButton(sort, "上移", () => Move(-1));
        down = AddButton(sort, "下移", () => Move(1));
        refresh = AddButton(sort, "重新检查", async () => await CheckAvailability());
        toolbar.Children.Add(new TextBlock
        {
            Text = $"{range} · {rows.Count:N0} 项", VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis
        });

        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        body.Children.Add(footer);
        var options = new WrapPanel();
        footer.Children.Add(options);
        skip = new CheckBox { Content = "跳过不可用项" };
        preview = new CheckBox { Content = "仅显示将跳过的路径", Visibility = Visibility.Collapsed };
        UiTheme.FormatControl(skip, inWrapRow: true);
        UiTheme.FormatControl(preview, inWrapRow: true);
        options.Children.Add(skip);
        options.Children.Add(preview);
        summary = new TextBlock { Foreground = UiTheme.Muted, TextWrapping = TextWrapping.Wrap };
        footer.Children.Add(summary);
        if (deliverToFoobar is not null) footer.Children.Add(deliveryStatus);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        footer.Children.Add(actions);
        open = AddButton(actions, "用系统默认应用打开", () => Export(temporary: true));
        if (containsPrivateFiles) open.Visibility = Visibility.Collapsed;
        export = AddButton(actions, "保存 M3U8…", () => Export(temporary: false));
        export.FontWeight = FontWeights.SemiBold;
        if (deliverToFoobar is not null)
        {
            deliver = AddButton(actions, "发送到「待分类」", async () => await Deliver());
            deliver.FontWeight = FontWeights.SemiBold;
        }
        AddButton(actions, "关闭", Close).IsCancel = true;

        list = new ListView { ItemsSource = rows };
        System.Windows.Automation.AutomationProperties.SetName(list, "播放列表条目");
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        var columns = new GridView();
        columns.Columns.Add(new GridViewColumn { Header = "文件名", DisplayMemberBinding = new Binding(nameof(PlaylistRow.Name)), Width = 170 });
        columns.Columns.Add(new GridViewColumn { Header = "状态", DisplayMemberBinding = new Binding(nameof(PlaylistRow.State)), Width = 90 });
        var path = new FrameworkElementFactory(typeof(TextBlock));
        path.SetBinding(TextBlock.TextProperty, new Binding(nameof(PlaylistRow.Path)));
        path.SetBinding(ToolTipProperty, new Binding(nameof(PlaylistRow.Path)));
        path.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        columns.Columns.Add(new GridViewColumn { Header = "完整路径", CellTemplate = new DataTemplate { VisualTree = path }, Width = 430 });
        list.View = columns;
        body.Children.Add(list);

        list.SelectionChanged += (_, _) => UpdateControls();
        skip.Checked += (_, _) =>
        {
            preview.Visibility = Visibility.Visible;
            preview.IsChecked = true;
            UpdateControls();
        };
        skip.Unchecked += (_, _) =>
        {
            preview.IsChecked = false;
            preview.Visibility = Visibility.Collapsed;
            UpdateControls();
        };
        preview.Checked += (_, _) => FilterPreview();
        preview.Unchecked += (_, _) => FilterPreview();
        Loaded += async (_, _) => await CheckAvailability();
        Closed += (_, _) =>
        {
            lifetime.Cancel();
            lifetime.Dispose();
        };
        UpdateControls();
    }

    private static Button AddButton(Panel group, string label, Action action)
    {
        var button = new Button { Content = label };
        UiTheme.FormatControl(button, inWrapRow: group is WrapPanel);
        button.Click += (_, _) => action();
        group.Children.Add(button);
        return button;
    }

    private void FilterPreview()
    {
        CollectionViewSource.GetDefaultView(rows).Filter = preview.IsChecked == true
            ? item => ((PlaylistRow)item).IsUnavailable
            : null;
        UpdateControls();
    }

    private void Move(int direction)
    {
        int selected = list.SelectedIndex;
        int next = selected + direction;
        if (preview.IsChecked == true || selected < 0 || next < 0 || next >= rows.Count) return;
        var row = rows[selected];
        rows.Move(selected, next);
        list.SelectedItem = row;
        list.ScrollIntoView(row);
        UpdateControls();
    }

    private void UpdateControls()
    {
        bool skipping = skip.IsChecked == true;
        int count = rows.Count - (skipping ? unavailable : 0);
        up.IsEnabled = preview.IsChecked != true && list.SelectedIndex > 0;
        down.IsEnabled = preview.IsChecked != true && list.SelectedIndex >= 0 && list.SelectedIndex < rows.Count - 1;
        refresh.IsEnabled = rows.Count > 0 && !checking;
        skip.IsEnabled = !checking && unavailable > 0;
        export.IsEnabled = open.IsEnabled = count > 0 && !(skipping && checking);
        if (deliver is not null) deliver.IsEnabled = rows.Count is > 0 and <= LibraryStore.MaxFoobarBatchSize && !checking && !sending &&
            checkedOnce && unavailable == 0;
        summary.Text = rows.Count == 0 ? "没有音视频条目可以导出。"
            : checking ? "正在检查文件状态…"
            : !checkedOnce ? "尚未检查文件状态。"
            : skipping ? $"原有 {rows.Count:N0} 项，跳过 {unavailable:N0} 项，导出 {count:N0} 项。其余条目的顺序不变。"
            : unavailable > 0 ? $"{unavailable:N0} 项不可用，默认保留原路径和顺序。"
            : $"将导出 {count:N0} 项。";
    }

    private async Task Deliver()
    {
        if (deliverToFoobar is null || deliver is null || !deliver.IsEnabled) return;
        sending = true;
        UpdateControls();
        try
        {
            // Inbox FileItem IDs are negative; preserve this editable row order.
            deliveryStatus.Text = await deliverToFoobar(rows.Select(row => -row.File.Id).ToArray());
        }
        finally { sending = false; UpdateControls(); }
    }

    private async Task CheckAvailability()
    {
        if (checking || rows.Count == 0) return;
        checking = true;
        UpdateControls();
        var token = lifetime.Token;
        var snapshot = rows.ToArray();
        try
        {
            var states = await Task.Run(() =>
            {
                var sourceStates = store.GetSources().ToDictionary(source => source.Id, source => source.Status);
                var paths = new Dictionary<(string Path, string SourceState), string>();
                var results = new string[snapshot.Length];
                for (int i = 0; i < snapshot.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var file = snapshot[i].File;
                    var key = (Path: file.FullPath, SourceState: sourceStates.GetValueOrDefault(file.SourceId, file.Status));
                    if (!paths.TryGetValue(key, out var state))
                        paths.Add(key, state = Availability(key.Path, key.SourceState));
                    results[i] = state;
                }
                return results;
            }, token);
            token.ThrowIfCancellationRequested();
            unavailable = 0;
            for (int i = 0; i < snapshot.Length; i++)
            {
                snapshot[i].State = states[i];
                if (snapshot[i].IsUnavailable) unavailable++;
            }
            checkedOnce = true;
            if (unavailable == 0) skip.IsChecked = false;
            else if (preview.IsChecked == true) CollectionViewSource.GetDefaultView(rows).Refresh();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                MessageBox.Show(this, ex.Message, "无法检查文件状态", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            checking = false;
            if (!token.IsCancellationRequested) UpdateControls();
        }
    }

    private static string Availability(string path, string sourceState)
    {
        if (sourceState == "Offline") return "来源离线";
        if (sourceState == "Inaccessible") return "来源不可读";
        try
        {
            SafePath.EnsureNoReparsePoints(path);
            return (File.GetAttributes(path) & FileAttributes.Directory) != 0 ? "文件已缺失" : "可用";
        }
        catch (FileNotFoundException) { return "文件已缺失"; }
        catch (DirectoryNotFoundException) { return "路径不可用"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            return "无法访问";
        }
    }

    private void Export(bool temporary)
    {
        if (temporary && containsPrivateFiles) return;
        var paths = rows.Where(row => skip.IsChecked != true || !row.IsUnavailable).Select(row => row.Path).ToArray();
        if (paths.Length == 0 || skip.IsChecked == true && checking) return;
        try
        {
            string destination;
            if (temporary)
            {
                destination = Path.Combine(store.DataDirectory, "playlist-cache", $"播放列表-{Guid.NewGuid():N}.m3u8");
            }
            else
            {
                var dialog = new SaveFileDialog
                {
                    Filter = "M3U8 播放列表 (*.m3u8)|*.m3u8", DefaultExt = ".m3u8", AddExtension = true,
                    FileName = "播放列表", CheckPathExists = true, OverwritePrompt = false
                };
                if (dialog.ShowDialog(this) != true) return;
                destination = dialog.FileName;
            }

            destination = Path.GetFullPath(destination);
            if (!string.Equals(Path.GetExtension(destination), ".m3u8", StringComparison.OrdinalIgnoreCase))
                throw new IOException("请选择扩展名为 .m3u8 的文件。");
            RejectSourceDestination(destination);
            var directory = Path.GetDirectoryName(destination)!;
            SafePath.EnsureNoReparsePoints(temporary ? store.DataDirectory : directory);
            var playlist = new MediaPlaylist(destination, paths);
            if (playlist.AbsolutePathCount > 0 && MessageBox.Show(this,
                $"{playlist.AbsolutePathCount:N0} 项跨盘符或共享，列表将包含本机绝对路径。它可能无法在其他设备上使用。是否继续？",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;

            bool overwrite = false;
            if (temporary)
            {
                Directory.CreateDirectory(directory);
                SafePath.EnsureNoReparsePoints(directory);
            }
            else if (HasExistingTarget(destination))
            {
                SafePath.EnsureNoReparsePoints(destination);
                overwrite = MessageBox.Show(this, "已有同名文件。是否替换？", Title, MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
                if (!overwrite) return;
            }
            playlist.Write(overwrite);
            status(temporary ? $"已生成临时播放列表（{paths.Length:N0} 项）。" : $"已保存播放列表（{paths.Length:N0} 项）：{destination}");
            if (temporary)
            {
                try
                {
                    using var process = Process.Start(new ProcessStartInfo(destination) { UseShellExecute = true });
                    status($"已请求系统打开播放列表（{paths.Length:N0} 项）。");
                }
                catch (Win32Exception ex)
                {
                    MessageBox.Show(this, $"临时播放列表已生成，但系统无法打开：{ex.Message}\n\n{destination}",
                        Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            MessageBox.Show(this, ex.Message, "无法导出播放列表", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static bool HasExistingTarget(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("无法替换重解析点。请选择其他位置。");
        if ((attributes & FileAttributes.Directory) != 0)
            throw new IOException("已有同名文件夹。请选择其他文件名。");
        return true;
    }

    private void RejectSourceDestination(string destination)
    {
        // Normalize alternate Win32 syntax before comparing complete path components.
        static string Comparable(string path)
        {
            var full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                full = @"\\" + full[8..];
            else if (full.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                full = full[4..];
            var root = Path.GetPathRoot(full)!;
            return Path.TrimEndingDirectorySeparator(root + string.Join("\\",
                full[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Select(part => part.TrimEnd(' ', '.'))));
        }
        if (destination.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) ||
            destination.StartsWith(@"\\.\", StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择普通的文件保存路径。");

        var target = Comparable(destination);
        foreach (var source in store.GetSources())
        {
            var root = Comparable(source.RootPath);
            var prefix = Path.EndsInDirectorySeparator(root) ? root : root + "\\";
            if (target.Equals(root, StringComparison.OrdinalIgnoreCase) || target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new IOException("请选择资料库来源文件夹之外的位置。");
        }
    }

    private sealed class PlaylistRow(FileItem file) : INotifyPropertyChanged
    {
        private string state = file.Status == "Offline" ? "来源离线" : "待检查";
        public FileItem File { get; } = file;
        public string Name => File.Name;
        public string Path => File.FullPath;
        public bool IsUnavailable => State is not ("可用" or "待检查");
        public string State
        {
            get => state;
            set
            {
                if (state == value) return;
                state = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
