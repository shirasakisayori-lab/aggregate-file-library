using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FileLibrary.Core;

namespace FileLibrary.UI;

public sealed partial class MainWindow
{
    private readonly Popup _tileHoverPopup = new()
    {
        Placement = PlacementMode.Right, HorizontalOffset = 6, AllowsTransparency = true, IsHitTestVisible = false
    };
    private CancellationTokenSource? _tileHoverCancel;
    private FrameworkElement? _tileHoverTarget;

    private async void OnTilePreviewEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FileRow row } target ||
            row.Item.Kind is not ("image" or "video") || row.Item.Status is not ("Online" or "Partial") ||
            _presentedLocation?.Request != Request()) return;

        CloseTileHoverPreview();
        _tileHoverTarget = target;
        target.DataContextChanged += OnTilePreviewItemChanged;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_thumbnailCancel.Token);
        _tileHoverCancel = work;
        var token = work.Token;
        var file = row.Item;
        var privacyRevision = _store.PrivacyRevision;
        bool IsCurrent() => !token.IsCancellationRequested && privacyRevision == _store.PrivacyRevision &&
            ReferenceEquals(_tileHoverTarget, target) && ReferenceEquals(target.DataContext, row) && target.IsLoaded && IsVisible;

        try
        {
            await Task.Delay(350, token);
            if (!IsCurrent()) return;
            ImageSource? image = null;
            string? summary = null;
            if (file.Kind == "video")
            {
                summary = VideoSummary(file);
                if (row.HasRealThumbnail && row.Thumbnail is { } cover)
                    ShowTileHoverPreview(target, row, cover, summary);
                if (_store.VideoTools is { } tools)
                    image = await Task.Run(async () =>
                    {
                        var bytes = await tools.CreateStoryboardSheetAsync(file, token).ConfigureAwait(false);
                        if (bytes is null) return null;
                        token.ThrowIfCancellationRequested();
                        using var stream = new MemoryStream(bytes, writable: false);
                        var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                        frame.Freeze();
                        return frame;
                    }, token);
                if (image is null && _tileHoverPopup.IsOpen && IsCurrent()) return;
            }
            else
            {
                var preview = await Task.Run(() => ReadHoverImage(file, token), token);
                if (preview is { } loaded)
                {
                    image = loaded.Image;
                    summary = $"{loaded.Width} × {loaded.Height}";
                }
            }
            if (image is null) image = await _thumbs.GetAsync(file, token);
            if (image is not null && IsCurrent()) ShowTileHoverPreview(target, row, image, summary);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Trace.TraceWarning("Tile hover preview: {0}", ex.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(_tileHoverCancel, work))
            {
                _tileHoverCancel = null;
                if (!_tileHoverPopup.IsOpen || !IsCurrent()) CloseTileHoverPreview();
            }
        }
    }

    private static (BitmapSource Image, int Width, int Height)? ReadHoverImage(FileItem file, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            SafePath.EnsureNoReparsePoints(file.FullPath);
            var info = new FileInfo(file.FullPath);
            if (info.Length != file.Size || info.LastWriteTimeUtc != file.ModifiedUtc) return null;
            using var input = info.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var frame = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand).Frames[0];
            int width = frame.PixelWidth, height = frame.PixelHeight;
            if ((long)width * height > 40_000_000) return null;
            token.ThrowIfCancellationRequested();
            input.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = input;
            image.CacheOption = BitmapCacheOption.OnLoad;
            if ((long)width * 270 >= (long)height * 360) image.DecodePixelWidth = Math.Min(width, 360);
            else image.DecodePixelHeight = Math.Min(height, 270);
            image.EndInit();
            image.Freeze();
            info.Refresh();
            return info.Length == file.Size && info.LastWriteTimeUtc == file.ModifiedUtc ? (image, width, height) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return null; }
    }

    private void ShowTileHoverPreview(FrameworkElement target, FileRow row, ImageSource image, string? summary)
    {
        double width = row.Item.Kind == "video" ? 480 : 360;
        var content = new StackPanel { MaxWidth = width };
        content.Children.Add(Text(row.Name, 13, Ink, FontWeights.SemiBold));
        if (summary is not null) content.Children.Add(Text(summary, 12, Muted));
        content.Children.Add(Text($"修改时间　{row.DateLabel}", 12, Muted));
        content.Children.Add(Text($"创建时间　{row.CreatedDateLabel}", 12, Muted));
        content.Children.Add(new Image
        {
            Source = image, MaxWidth = width, MaxHeight = 270,
            Stretch = Stretch.Uniform, Margin = new Thickness(0, 6, 0, 0)
        });
        if (row.TileTags.Count > 0) content.Children.Add(Text(string.Join("  ", row.TileTags), 12, Muted));
        _tileHoverPopup.Child = new Border
        {
            Background = Surface, BorderBrush = UiTheme.Border, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(8), Child = content
        };
        _tileHoverPopup.PlacementTarget = target;
        _tileHoverPopup.IsOpen = true;
    }

    private void OnTilePreviewLeave(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(_tileHoverTarget, sender)) CloseTileHoverPreview();
    }

    private void OnTilePreviewItemChanged(object sender, DependencyPropertyChangedEventArgs e) => CloseTileHoverPreview();

    private void CloseTileHoverPreview()
    {
        _tileHoverCancel?.Cancel();
        _tileHoverCancel = null;
        if (_tileHoverTarget is not { } target) return;
        target.DataContextChanged -= OnTilePreviewItemChanged;
        _tileHoverTarget = null;
        _tileHoverPopup.IsOpen = false;
        _tileHoverPopup.PlacementTarget = null;
        _tileHoverPopup.Child = null;
    }
}
