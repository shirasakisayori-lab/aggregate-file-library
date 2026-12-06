using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FileLibrary.Core;

namespace FileLibrary.UI;

internal static class AiEvidenceBuilder
{
    internal static async Task<AiEvidence> BuildAsync(LibraryStore store, ThumbnailCache thumbnails,
        AiTarget target, AiServiceOptions options, CancellationToken token)
    {
        var file = target.File;
        string? parameters = null;
        if (options.LocalMode && file.Kind == "image")
        {
            var preview = await FilePreview.ReadAsync(file, token);
            parameters = preview.Parameters is { Length: > 0 } value ? value[..Math.Min(400, value.Length)] : null;
        }
        string media = file.Kind == "audio" ? string.Join("；", new[] { file.Title, file.Artist, file.Album }.Where(value => !string.IsNullOrWhiteSpace(value))) : "";
        if (file.Video is { } video) media = $"时长 {video.DurationSeconds?.ToString("0.#") ?? "未知"} 秒；画面 {video.Width}×{video.Height}";
        string? thumbnail = null;
        bool storyboard = false;
        if (options.Visual)
        {
            if (file.Kind == "video" && store.VideoTools is { } videoTools)
            {
                var sheet = await videoTools.CreateStoryboardSheetAsync(file, token);
                if (sheet is not null)
                {
                    storyboard = true;
                    thumbnail = "data:image/jpeg;base64," + Convert.ToBase64String(sheet);
                    media += "；视觉证据：按时序多帧故事板（chronological storyboard contact sheet）";
                }
            }
            if (thumbnail is null)
            {
                thumbnail = await ThumbnailDataAsync(thumbnails, file, token);
                if (file.Kind == "video") media += thumbnail is null ? "；无可用视觉证据" : "；视觉证据降级：仅单张封面（fallback single cover）";
            }
        }
        return new(file.Name, Path.GetFileName(Path.GetDirectoryName(file.FullPath)) ?? "", file.Tags, media, parameters, thumbnail)
        { MediaKind = file.Kind, VisualEvidenceDegraded = options.Visual && (thumbnail is null || file.Kind == "video" && !storyboard) };
    }

    internal static async Task<string?> ThumbnailDataAsync(ThumbnailCache thumbnails, FileItem file, CancellationToken token)
    {
        var result = await thumbnails.GetThumbnailForRowAsync(file, token);
        if (result is not { IsThumbnail: true, Image: BitmapSource bitmap }) return null;
        var ratio = Math.Min(1d, Math.Min(240d / bitmap.PixelWidth, 180d / bitmap.PixelHeight));
        var resized = new TransformedBitmap(bitmap, new ScaleTransform(ratio, ratio));
        var encoder = new JpegBitmapEncoder { QualityLevel = 72 };
        encoder.Frames.Add(BitmapFrame.Create(resized));
        using var stream = new MemoryStream(); encoder.Save(stream);
        token.ThrowIfCancellationRequested();
        return "data:image/jpeg;base64," + Convert.ToBase64String(stream.ToArray());
    }
}
