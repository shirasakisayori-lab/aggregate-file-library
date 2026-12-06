using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FileLibrary.Core;
using Forms = System.Windows.Forms;

namespace FileLibrary.UI;

internal sealed class SimilarImageWindow : Window
{
    private sealed record Entry(FileItem File, ulong Hash);

    private readonly IReadOnlyList<FileItem> _files;
    private readonly ThumbnailCache _thumbnails;
    private readonly RecycleSelection _recycle;
    private readonly CancellationTokenSource _closing = new();
    private CancellationTokenSource? _work;
    private readonly List<Entry> _entries = [];
    private List<List<Entry>> _groups = [];
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _receipts = new(StringComparer.OrdinalIgnoreCase);
    private readonly StackPanel _results = new() { Margin = new Thickness(16, 8, 16, 12) };
    private readonly TextBlock _status = new() { Foreground = UiTheme.Muted, TextWrapping = TextWrapping.Wrap };
    private readonly Slider _distance = new() { Minimum = 0, Maximum = 16, Value = 8, TickFrequency = 1, IsSnapToTickEnabled = true, Width = 150 };
    private readonly TextBlock _distanceText = new();
    private readonly Button _keepLargest = new() { Content = "每组保留最大文件", MinWidth = 130, MinHeight = 28, Background = UiTheme.Surface, BorderBrush = UiTheme.Border, BorderThickness = new Thickness(1) };
    private readonly Button _keepNewest = new() { Content = "每组保留最新文件", MinWidth = 130, MinHeight = 28, Background = UiTheme.Surface, BorderBrush = UiTheme.Border, BorderThickness = new Thickness(1) };
    private readonly Button _recycleButton = new() { Content = "将勾选项移到回收站", MinWidth = 160, MinHeight = 28, Background = UiTheme.Accent, Foreground = UiTheme.OnAccent, BorderBrush = UiTheme.Accent };
    private readonly Button _cancelButton = new() { Content = "取消查找", MinWidth = 88, MinHeight = 28, Background = UiTheme.Surface, BorderBrush = UiTheme.Border, BorderThickness = new Thickness(1) };
    private int _generation;
    private bool _started;
    private bool _scanComplete;
    private bool _scanning;
    private bool _grouping;
    private bool _recycling;

    internal SimilarImageWindow(Window owner, IReadOnlyList<FileItem> files, ThumbnailCache thumbnails, RecycleSelection recycle)
    {
        Owner = owner;
        _files = files;
        _thumbnails = thumbnails;
        _recycle = recycle;
        Title = "相似图与连拍清理";
        Width = 960;
        Height = 720;
        MinWidth = 520;
        MinHeight = 390;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        UiTheme.Install(this);
        Content = BuildLayout();
        SourceInitialized += (_, _) => FitToWorkArea();
        DpiChanged += (_, _) => FitToWorkArea();
        Loaded += async (_, _) =>
        {
            if (_started) return;
            _started = true;
            await ScanAsync();
        };
        Closed += (_, _) => { _closing.Cancel(); _work?.Cancel(); _closing.Dispose(); };
        _distance.ValueChanged += (_, _) =>
        {
            _distanceText.Text = $"距离 ≤ {(int)_distance.Value}";
            if (_scanComplete && !_grouping && !_scanning && !_recycling && IsLoaded) _ = GroupAsync();
        };
        _distanceText.Text = "距离 ≤ 8";
        _keepLargest.Click += (_, _) => SelectExcept(largest: true);
        _keepNewest.Click += (_, _) => SelectExcept(largest: false);
        _recycleButton.Click += async (_, _) => await RecycleAsync();
        _cancelButton.Click += async (_, _) =>
        {
            if (_work is not null) { _work.Cancel(); return; }
            if (_scanComplete) await GroupAsync();
            else await ScanAsync();
        };
        RefreshControls();
    }

    private UIElement BuildLayout()
    {
        UiTheme.FormatControl(_cancelButton);
        UiTheme.FormatControl(_recycleButton);
        var root = new DockPanel();
        root.SetResourceReference(Panel.BackgroundProperty, UiTheme.CanvasTextureKey);
        var footer = new DockPanel { Background = UiTheme.Toolbar, LastChildFill = true, Margin = new Thickness(0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        footer.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(16, 10, 16, 10),
            Children = { _cancelButton, _recycleButton }
        });
        root.Children.Add(footer);

        var body = new DockPanel();
        var controls = new StackPanel { Margin = new Thickness(16, 14, 16, 4) };
        DockPanel.SetDock(controls, Dock.Top);
        controls.Children.Add(new TextBlock { Text = "相似图片分组", FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = UiTheme.Ink });
        controls.Children.Add(new TextBlock
        {
            Text = "组内图片可能通过中间图片关联。请逐张核对后回收。",
            Foreground = UiTheme.Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 10)
        });
        var options = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        options.Children.Add(_distanceText);
        _distanceText.VerticalAlignment = VerticalAlignment.Center;
        _distanceText.Margin = UiTheme.ToolbarItemMargin;
        options.Children.Add(_distance);
        _distance.Height = UiTheme.ControlHeight;
        _distance.VerticalAlignment = VerticalAlignment.Center;
        _distance.Margin = UiTheme.ToolbarItemMargin;
        UiTheme.FormatControl(_keepLargest, inWrapRow: true);
        UiTheme.FormatControl(_keepNewest, inWrapRow: true);
        options.Children.Add(_keepLargest);
        options.Children.Add(_keepNewest);
        controls.Children.Add(options);
        _status.Margin = new Thickness(0, 4, 0, 0);
        controls.Children.Add(_status);
        body.Children.Add(controls);
        body.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _results
        });
        root.Children.Add(body);
        return root;
    }

    private async Task ScanAsync()
    {
        if (_closing.IsCancellationRequested || _scanning || _grouping || _recycling) return;
        _scanComplete = false;
        _entries.Clear();
        _groups = [];
        _selected.Clear();
        _receipts.Clear();
        _results.Children.Clear();
        _scanning = true;
        RefreshControls();
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _work = work;
        var completed = false;
        try
        {
            var candidates = _files.Where(f => f.Kind == "image" || IsImageExtension(f.Extension))
                .Where(f => f.Status is "Online" or "Partial")
                .DistinctBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
                .OrderBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase).ToArray();
            for (var i = 0; i < candidates.Length; i++)
            {
                work.Token.ThrowIfCancellationRequested();
                var thumbnail = await _thumbnails.GetThumbnailForRowAsync(candidates[i], work.Token);
                if (thumbnail is { IsThumbnail: true, Image: BitmapSource bitmap })
                    _entries.Add(new Entry(candidates[i], Hash(bitmap)));
                if (i % 16 == 0 || i + 1 == candidates.Length)
                    _status.Text = $"正在查找：{i + 1}/{candidates.Length}；可比较 {_entries.Count} 张。";
            }
            work.Token.ThrowIfCancellationRequested();
            _status.Text = $"已读取 {_entries.Count} 张图片缩略图。";
            completed = true;
            _scanComplete = true;
        }
        catch (OperationCanceledException) { if (!_closing.IsCancellationRequested) _status.Text = "查找已取消。"; }
        catch (Exception ex) { if (!_closing.IsCancellationRequested) _status.Text = "查找失败：" + ex.Message; }
        finally
        {
            _scanning = false;
            if (ReferenceEquals(_work, work)) _work = null;
            if (!_closing.IsCancellationRequested)
            {
                RefreshControls();
                if (completed) await GroupAsync();
            }
        }
    }

    private static bool IsImageExtension(string extension) => extension.ToLowerInvariant() is
        ".png" or ".jpg" or ".jpeg" or ".webp" or ".avif" or ".heic" or ".gif" or ".bmp" or ".tif" or ".tiff";

    // ThumbnailCache already bounds source decoding. Render just 72 pixels on the UI thread.
    private static ulong Hash(BitmapSource bitmap)
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen()) drawing.DrawImage(bitmap, new Rect(0, 0, 9, 8));
        var small = new RenderTargetBitmap(9, 8, 96, 96, PixelFormats.Pbgra32);
        small.Render(visual);
        var pixels = new byte[9 * 8 * 4];
        small.CopyPixels(pixels, 9 * 4, 0);
        ulong hash = 0;
        for (var y = 0; y < 8; y++)
            for (var x = 0; x < 8; x++)
            {
                var a = (y * 9 + x) * 4;
                var b = a + 4;
                var left = 299 * pixels[a + 2] + 587 * pixels[a + 1] + 114 * pixels[a];
                var right = 299 * pixels[b + 2] + 587 * pixels[b + 1] + 114 * pixels[b];
                hash = (hash << 1) | (left > right ? 1UL : 0UL);
            }
        return hash;
    }

    private async Task GroupAsync()
    {
        if (_closing.IsCancellationRequested || !_scanComplete || _scanning || _grouping || _recycling) return;
        _work?.Cancel();
        var generation = ++_generation;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _work = work;
        _grouping = true;
        _groups = [];
        _selected.Clear();
        _results.Children.Clear();
        var entries = _entries.ToArray();
        var limit = (int)_distance.Value;
        _status.Text = "正在分组…";
        RefreshControls();
        try
        {
            // Union every matching pair. Each connected component is one deterministic group.
            var groups = await Task.Run(() => BuildGroups(entries, limit, work.Token), work.Token);
            work.Token.ThrowIfCancellationRequested();
            if (generation != _generation || _closing.IsCancellationRequested) return;
            _groups = groups;
            _selected.Clear();
            _receipts.Clear();
            _grouping = false;
            SelectExcept(largest: true);
        }
        catch (OperationCanceledException) { if (!_closing.IsCancellationRequested && generation == _generation) _status.Text = "分组已取消。"; }
        catch (Exception ex) { if (!_closing.IsCancellationRequested && generation == _generation) _status.Text = "分组失败：" + ex.Message; }
        finally
        {
            if (ReferenceEquals(_work, work)) _work = null;
            if (generation == _generation) _grouping = false;
            if (!_closing.IsCancellationRequested) RefreshControls();
        }
    }

    private static List<List<Entry>> BuildGroups(Entry[] entries, int limit, CancellationToken token)
    {
        var parent = Enumerable.Range(0, entries.Length).ToArray();
        int Root(int index)
        {
            while (parent[index] != index) { parent[index] = parent[parent[index]]; index = parent[index]; }
            return index;
        }
        for (var i = 0; i < entries.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            for (var j = i + 1; j < entries.Length; j++)
                if (BitOperations.PopCount(entries[i].Hash ^ entries[j].Hash) <= limit)
                    parent[Root(j)] = Root(i);
        }
        return Enumerable.Range(0, entries.Length).GroupBy(Root)
            .Select(g => g.Select(i => entries[i]).ToList()).Where(g => g.Count > 1)
            .OrderBy(g => g[0].File.FullPath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void SelectExcept(bool largest)
    {
        if (_grouping || _scanning || _recycling) return;
        _selected.Clear();
        foreach (var group in _groups)
        {
            var keep = largest
                ? group.OrderByDescending(e => e.File.Size).ThenByDescending(e => e.File.ModifiedUtc).ThenBy(e => e.File.FullPath, StringComparer.OrdinalIgnoreCase).First()
                : group.OrderByDescending(e => e.File.ModifiedUtc).ThenByDescending(e => e.File.Size).ThenBy(e => e.File.FullPath, StringComparer.OrdinalIgnoreCase).First();
            foreach (var entry in group)
                if (!ReferenceEquals(entry, keep)) _selected.Add(entry.File.FullPath);
        }
        RenderGroups();
    }

    private void RenderGroups()
    {
        _results.Children.Clear();
        foreach (var (group, index) in _groups.Select((g, i) => (g, i)))
        {
            var section = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            section.Children.Add(new TextBlock { Text = $"第 {index + 1} 组 · {group.Count} 张", FontWeight = FontWeights.SemiBold, Foreground = UiTheme.Ink, Margin = new Thickness(0, 0, 0, 6) });
            var cards = new WrapPanel();
            foreach (var entry in group)
            {
                var card = new StackPanel { Width = 150, Margin = new Thickness(0, 0, 10, 10) };
                var image = new Image { Width = 144, Height = 100, Stretch = Stretch.Uniform };
                card.Children.Add(new Border { Child = image, Background = UiTheme.Surface, BorderBrush = UiTheme.Border, BorderThickness = new Thickness(1), Padding = new Thickness(3) });
                var box = new CheckBox { Content = entry.File.Name, IsChecked = _selected.Contains(entry.File.FullPath), ToolTip = entry.File.FullPath, Margin = new Thickness(0, 5, 0, 2) };
                box.Checked += (_, _) => { _selected.Add(entry.File.FullPath); RefreshControls(); };
                box.Unchecked += (_, _) => { _selected.Remove(entry.File.FullPath); RefreshControls(); };
                card.Children.Add(box);
                card.Children.Add(new TextBlock { Text = $"{entry.File.Size / 1024d / 1024d:F1} MB · {entry.File.ModifiedUtc.ToLocalTime():yyyy-MM-dd}", Foreground = UiTheme.Muted, FontSize = 11 });
                if (_receipts.TryGetValue(entry.File.FullPath, out var receipt))
                    card.Children.Add(new TextBlock { Text = receipt, Foreground = UiTheme.Muted, TextWrapping = TextWrapping.Wrap });
                cards.Children.Add(card);
                _ = LoadCardAsync(entry.File, image, _closing.Token);
            }
            section.Children.Add(cards);
            _results.Children.Add(section);
        }
        _status.Text = _groups.Count == 0
            ? $"已比较 {_entries.Count} 张图片，未找到相似组。"
            : $"找到 {_groups.Count} 组；已勾选 {_selected.Count} 张。保留规则仅预选，可逐张调整。";
        RefreshControls();
    }

    private async Task LoadCardAsync(FileItem file, Image image, CancellationToken token)
    {
        try
        {
            var result = await _thumbnails.GetThumbnailForRowAsync(file, token);
            if (!token.IsCancellationRequested && result is { IsThumbnail: true }) image.Source = result.Image;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) image.ToolTip = "缩略图读取失败：" + ex.Message; }
    }

    private async Task RecycleAsync()
    {
        if (_grouping || _scanning || _recycling || !_scanComplete) return;
        var chosen = _groups.SelectMany(g => g).Where(e => _selected.Contains(e.File.FullPath)).Select(e => e.File).ToArray();
        if (chosen.Length == 0) return;
        _recycling = true;
        RefreshControls();
        try
        {
            var receipts = await _recycle(this, chosen, false);
            if (receipts is null || _closing.IsCancellationRequested) return;
            var succeeded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var receipt in receipts)
            {
                if (receipt.Status == FileWriteStatus.Succeeded) succeeded.Add(receipt.Path);
                else _receipts[receipt.Path] = receipt.Message ?? receipt.Status.ToString();
            }
            _entries.RemoveAll(e => succeeded.Contains(e.File.FullPath));
            foreach (var group in _groups) group.RemoveAll(e => succeeded.Contains(e.File.FullPath));
            _groups.RemoveAll(g => g.Count == 0);
            _selected.ExceptWith(succeeded);
            RenderGroups();
            _status.Text = $"已移到回收站 {succeeded.Count} 张；其余保留在列表中。";
        }
        catch (Exception ex) { if (!_closing.IsCancellationRequested) _status.Text = "回收失败：" + ex.Message; }
        finally { _recycling = false; if (!_closing.IsCancellationRequested) RefreshControls(); }
    }

    private void RefreshControls()
    {
        _distance.IsEnabled = _scanComplete && !_scanning && !_grouping && !_recycling;
        _keepLargest.IsEnabled = !_scanning && !_grouping && !_recycling && _groups.Count > 0;
        _keepNewest.IsEnabled = _keepLargest.IsEnabled;
        _recycleButton.IsEnabled = !_scanning && !_grouping && !_recycling && _selected.Count > 0;
        _cancelButton.Content = _work is not null ? _grouping ? "取消分组" : "取消查找"
            : _scanComplete ? "重新分组" : "重新查找";
        _cancelButton.IsEnabled = IsLoaded && !_recycling;
    }

    private void FitToWorkArea()
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is null || Owner is not { } owner) return;
        var screen = Forms.Screen.FromHandle(new WindowInteropHelper(owner).Handle).WorkingArea;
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
        Left = Math.Clamp(owner.Left + (owner.ActualWidth - Width) / 2, topLeft.X + 12, Math.Max(topLeft.X + 12, bottomRight.X - Width - 12));
        Top = Math.Clamp(owner.Top + (owner.ActualHeight - Height) / 2, topLeft.Y + 12, Math.Max(topLeft.Y + 12, bottomRight.Y - Height - 12));
    }
}
