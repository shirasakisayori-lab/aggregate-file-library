using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileLibrary.UI;

internal static partial class UiIcons
{
    private static readonly Dictionary<(string, Brush), ImageSource> Images = new();
    private static readonly Dictionary<(string, Brush), ImageSource> Vectors = new();
    private static readonly Dictionary<string, BadgeFile> BadgeFiles = new();
    private static readonly Dictionary<string, string> BadgeGlyphs = new()
    {
        ["image"] = "image", ["audio"] = "audio", ["video"] = "video", ["document"] = "document",
        ["folder"] = "folder", ["unknown"] = "unknown", ["empty"] = "folder",
        ["privacy"] = "privacy", ["ai"] = "smart", ["favorite"] = "favorite",
        ["search-empty"] = "search", ["queue-empty"] = "smart", ["person-empty"] = "person-empty", ["audio-empty"] = "audio"
    };
    private sealed record BadgeFile(long CheckedAt, DateTime LastWrite, BitmapImage? Image);

    public static IEnumerable<string> Names => Paths.Keys;

    public static ImageSource Source(string name, Brush brush) =>
        BadgeGlyphs.TryGetValue(name, out var glyph)
            ? LoadBadge(name) ?? (name == "unknown" ? LoadBadge("folder") : null) ?? VectorBadge(glyph, brush)
            : Glyph(name, brush);

    private static ImageSource Glyph(string name, Brush brush)
    {
        if (Images.TryGetValue((name, brush), out var existing)) return existing;
        var shape = Geometry.Parse(Paths.TryGetValue(name, out var path) ? path : "M 4,4 H 20 V 20 H 4 Z");
        shape.Freeze();
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));
        group.Children.Add(new GeometryDrawing(brush, null, shape));
        return Images[(name, brush)] = new DrawingImage(group);
    }

    private static BitmapImage? LoadBadge(string name)
    {
        long now = Environment.TickCount64;
        BadgeFiles.TryGetValue(name, out var previous);
        // Freshly realized cards can pick up a replaced PNG without disk I/O on every binding.
        if (previous != null && now - previous.CheckedAt < 2000) return previous.Image;
        var file = new FileInfo(Path.Combine(AppContext.BaseDirectory, "assets", "badges", name + ".png"));
        if (!file.Exists)
        {
            BadgeFiles[name] = new(now, default, null);
            return null;
        }
        var stamp = file.LastWriteTimeUtc;
        if (previous?.LastWrite == stamp)
        {
            BadgeFiles[name] = previous with { CheckedAt = now };
            return previous.Image;
        }
        BitmapImage? image = null;
        try
        {
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            image = bitmap;
        }
        catch (Exception ex) when (ex is IOException or FileFormatException or UnauthorizedAccessException or NotSupportedException)
        {
            // Allow the next refresh to retry if a replacement was still being written.
            System.Diagnostics.Trace.WriteLine($"Badge '{name}' could not be read ({ex.GetType().Name}).");
            stamp = default;
        }
        BadgeFiles[name] = new(now, stamp, image);
        return image;
    }

    private static ImageSource VectorBadge(string glyph, Brush brush)
    {
        if (Vectors.TryGetValue((glyph, brush), out var existing)) return existing;
        var group = new DrawingGroup();
        using (var drawing = group.Open())
        {
            drawing.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 64, 64));
            drawing.DrawRoundedRectangle(UiTheme.Selection, null, new Rect(9, 15, 46, 41), 11, 11);
            drawing.DrawRoundedRectangle(UiTheme.Surface, new Pen(UiTheme.SelectionBorder, 1.35),
                new Rect(8, 8, 46, 41), 11, 11);
            drawing.DrawEllipse(UiTheme.Selection, null, new Point(31, 28.5), 16, 16);
            var path = glyph switch
            {
                "privacy" => "F0 M 12,2 L 21,6 V 11 Q 21,18 12,22 Q 3,18 3,11 V 6 Z M 8,11 V 16 H 16 V 11 H 15 V 9 A 3,3 0 0 0 9,9 V 11 Z M 11,11 V 9 A 1,1 0 0 1 13,9 V 11 Z",
                "person-empty" => "M 12,2 A 4,4 0 1 1 12,10 A 4,4 0 1 1 12,2 Z M 4,21 V 17 C 4,10 20,10 20,17 V 21 Z",
                _ => Paths[glyph]
            };
            drawing.PushTransform(new TranslateTransform(18, 15));
            drawing.PushTransform(new ScaleTransform(1.1, 1.1));
            drawing.DrawGeometry(brush, null, Geometry.Parse(path));
            drawing.Pop();
            drawing.Pop();
            drawing.DrawEllipse(UiTheme.SelectionBorder, null, new Point(51, 11), 3.5, 3.5);
        }
        return Vectors[(glyph, brush)] = new DrawingImage(group);
    }

    public static Image View(string name, Brush brush, double size = 16) =>
        new() { Source = Glyph(name, brush), Width = size, Height = size, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };

    public static Image Badge(string name, double size)
    {
        var image = new Image { Source = Source(name, UiTheme.AccentText), Width = size, Height = size,
            Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        return image;
    }
}
