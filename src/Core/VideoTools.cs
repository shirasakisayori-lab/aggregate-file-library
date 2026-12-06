using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FileLibrary.Core;

/// <summary>Bounded local-file access to an explicitly supplied FFmpeg tool pair.</summary>
public sealed class VideoTools : IVideoTools, IDisposable
{
    private const int OutputLimit = 2 * 1024 * 1024;
    private readonly VideoToolOptions options;
    private readonly SemaphoreSlim gate;
    private readonly object cacheGuard = new();
    private VideoDiskCache? diskCache;

    public VideoTools(VideoToolOptions options)
    {
        this.options = options;
        gate = new SemaphoreSlim(Math.Clamp(options.Concurrency, 1, 2));
        if (options.StoryboardCacheDirectory is { } directory) diskCache = new(directory,true);
    }

    public VideoDiskCache ConfigureVideoDiskCache(string dataDirectory)
    {
        lock(cacheGuard)
        {
            diskCache ??= new VideoDiskCache(dataDirectory);
            diskCache.Attach(dataDirectory);
            return diskCache;
        }
    }

    public static VideoToolOptions? Discover(string? toolsDirectory = null)
    {
        try
        {
            var directory = Path.GetFullPath(toolsDirectory ?? Path.Combine(AppContext.BaseDirectory, "tools"));
            var probe = Path.Combine(directory, "ffprobe.exe");
            var encoder = Path.Combine(directory, "ffmpeg.exe");
            return File.Exists(probe) && File.Exists(encoder) ? new(probe, encoder) : null;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    public async Task<VideoProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryStamp(path, out var stamp)) return new("Offline", Error: "Local file is unavailable or unsafe.");
        if (!File.Exists(options.FfprobePath)) return new("MissingTool", Error: "Video probe tool is unavailable.");
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!SameStamp(stamp)) return new("Offline", Error: "Local file changed or became unavailable.");
            var result = await RunAsync(options.FfprobePath,
                ["-v", "error", "-protocol_whitelist", "file,pipe", "-show_streams", "-show_format", "-print_format", "json", stamp.Path], cancellationToken).ConfigureAwait(false);
            if (!SameStamp(stamp)) return new("Offline", Error: "Local file changed or became unavailable.");
            if (result.Timeout) return new("Timeout", Error: "Video probe timed out.");
            if (result.Missing) return new("MissingTool", Error: "Video probe tool could not start.");
            if (result.ExitCode != 0 || result.Output is null) return new("Invalid", Error: "Video probe could not read this file.");
            try
            {
                using var json = JsonDocument.Parse(result.Output, new JsonDocumentOptions { MaxDepth = 32 });
                var root = json.RootElement;
                if (!root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
                    return new("Invalid", Error: "No video stream was found.");
                JsonElement? video = null;
                var audio = new List<MediaTrack>();
                var subtitles = new List<MediaTrack>();
                foreach (var stream in streams.EnumerateArray())
                {
                    var type = String(stream, "codec_type");
                    if (type == "video" && video is null && !(stream.TryGetProperty("disposition", out var disposition) && Integer(disposition, "attached_pic") == 1)) video = stream;
                    var tracks = type == "audio" ? audio : type == "subtitle" ? subtitles : null;
                    if (tracks is not null && tracks.Count < 128 && Integer(stream, "index") is int index && index >= 0)
                    {
                        stream.TryGetProperty("tags", out var tags);
                        tracks.Add(new(index, String(stream, "codec_name"), String(tags, "language"), String(tags, "title"), PositiveInteger(stream, "channels")));
                    }
                }
                if (video is not JsonElement selected || Integer(selected, "index") is not int videoIndex || videoIndex < 0)
                    return new("Invalid", Error: "No video stream was found.");
                var duration = PositiveDouble(String(selected, "duration"));
                if (duration is null && root.TryGetProperty("format", out var format)) duration = PositiveDouble(String(format, "duration"));
                var fps = FrameRate(String(selected, "avg_frame_rate")) ?? FrameRate(String(selected, "r_frame_rate"));
                return new("Ready", new(duration, PositiveInteger(selected, "width"), PositiveInteger(selected, "height"), fps, String(selected, "codec_name"), videoIndex, audio, subtitles));
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or OverflowException)
            { return new("Invalid", Error: "Video probe returned invalid metadata."); }
        }
        finally { gate.Release(); }
    }

    public async Task<bool> CreateCoverAsync(FileItem file, string destination, double? manualSeconds = null, CancellationToken cancellationToken = default)
    {
        if (file.IsPrivate) return false;
        var cover = await ExtractCoverAsync(file, manualSeconds, cancellationToken).ConfigureAwait(false);
        return cover is { } result && await PersistAsync(destination, result.Bytes, result.Stamp, cancellationToken).ConfigureAwait(false);
    }

    public async Task<byte[]?> ReadCoverAsync(FileItem file, double? manualSeconds = null, CancellationToken cancellationToken = default)
    {
        var cover = await ExtractCoverAsync(file, manualSeconds, cancellationToken).ConfigureAwait(false);
        return cover?.Bytes;
    }

    public sealed class PreparedCover
    {
        private readonly Func<string, Func<Action, bool>, CancellationToken, Task<bool>>? persist;
        public byte[] Bitmap { get; }

        internal PreparedCover(byte[] bitmap, Func<string, Func<Action, bool>, CancellationToken, Task<bool>>? persist)
        {
            Bitmap = bitmap;
            this.persist = persist;
        }

        public Task<bool> SaveAsync(string destination, Func<Action, bool> commit, CancellationToken token) =>
            persist is null ? Task.FromResult(false) : persist(destination, commit, token);
    }

    public async Task<PreparedCover?> PrepareCoverAsync(FileItem file, double? manualSeconds, CancellationToken token)
    {
        var cover = await ExtractCoverAsync(file, manualSeconds, token).ConfigureAwait(false);
        if (cover is not { } result) return null;
        return new PreparedCover(result.Bytes, file.IsPrivate ? null :
            (path, commit, saveToken) => PersistAsync(path, result.Bytes, result.Stamp, saveToken, commit));
    }

    private async Task<(byte[] Bytes, FileStamp Stamp)?> ExtractCoverAsync(FileItem file, double? manualSeconds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (file.Video is null || file.Video.VideoStreamIndex < 0 || !File.Exists(options.FfmpegPath)
            || !TryStamp(file.FullPath, out var stamp) || stamp.Size != file.Size || stamp.ModifiedUtc != file.ModifiedUtc) return null;
        if (manualSeconds.HasValue && (!double.IsFinite(manualSeconds.Value) || manualSeconds.Value < 0)) return null;
        var duration = file.Video.DurationSeconds is double d && double.IsFinite(d) && d > 0 ? d : 0;
        var last = Math.Max(0, duration - 0.05);
        var times = manualSeconds.HasValue ? new[] { duration > 0 ? Math.Min(manualSeconds.Value, last) : manualSeconds.Value }
            : duration > 0 ? new[] { .10 * duration, .35 * duration, .65 * duration }.Select(t => Math.Min(t, last)).Distinct().ToArray() : new[] { 0d };
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[]? best = null;
            var bestBrightness = 8d;
            void Consider(byte[] bmp)
            {
                if (Brightness(bmp) is double brightness && brightness > bestBrightness)
                {
                    best = bmp;
                    bestBrightness = brightness;
                }
            }

            if (!SameStamp(stamp)) return null;
            var batch = times.Length > 1
                ? await ReadCoverSamplesAsync(stamp, file.Video.VideoStreamIndex, times, cancellationToken).ConfigureAwait(false)
                : null;
            if (batch is not null)
            {
                if (!SameStamp(stamp)) return null;
                foreach (var frame in batch) Consider(frame);
            }
            else
            {
                foreach (var seconds in times)
                {
                    if (!SameStamp(stamp)) return null;
                    var result = await RunAsync(options.FfmpegPath,
                        ["-v", "error", "-nostdin", "-threads", "1", "-filter_threads", "1", "-protocol_whitelist", "file,pipe", "-ss", seconds.ToString("0.######", CultureInfo.InvariantCulture), "-i", stamp.Path,
                         "-map", "0:" + file.Video.VideoStreamIndex.ToString(CultureInfo.InvariantCulture), "-frames:v", "1", "-an", "-sn", "-vf", "scale=320:180:force_original_aspect_ratio=decrease", "-pix_fmt", "bgr24", "-c:v", "bmp", "-f", "image2pipe", "pipe:1"], cancellationToken).ConfigureAwait(false);
                    if (!SameStamp(stamp)) return null;
                    if (result.ExitCode == 0 && result.Output is byte[] bmp) Consider(bmp);
                }
            }
            if (best is null) return null;
            cancellationToken.ThrowIfCancellationRequested();
            return (best, stamp);
        }
        finally { gate.Release(); }
    }

    private async Task<IReadOnlyList<byte[]>?> ReadCoverSamplesAsync(FileStamp stamp, int stream, double[] times, CancellationToken token)
    {
        var arguments = new List<string> { "-v", "error", "-nostdin", "-filter_complex_threads", "1" };
        var graph = new StringBuilder();
        var inputs = new StringBuilder();
        for (var i = 0; i < times.Length; i++)
        {
            arguments.AddRange(["-threads", "1", "-protocol_whitelist", "file,pipe", "-ss",
                times[i].ToString("0.######", CultureInfo.InvariantCulture), "-i", stamp.Path]);
            graph.Append(FormattableString.Invariant(
                $"[{i}:{stream}]scale=320:180:force_original_aspect_ratio=decrease,format=bgr24,trim=end_frame=1,setpts=PTS-STARTPTS[c{i}];"));
            inputs.Append(FormattableString.Invariant($"[c{i}]"));
        }
        graph.Append(inputs).Append(FormattableString.Invariant($"concat=n={times.Length}:v=1:a=0[out]"));
        arguments.AddRange(["-filter_complex", graph.ToString(), "-map", "[out]", "-frames:v",
            times.Length.ToString(CultureInfo.InvariantCulture), "-fps_mode", "passthrough",
            "-c:v", "bmp", "-f", "image2pipe", "pipe:1"]);

        var result = await RunAsync(options.FfmpegPath, arguments, token).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.Output is not { } bytes) return null;
        var frames = new List<byte[]>(times.Length);
        var offset = 0;
        for (int i = 0; i < times.Length; i++)
        {
            if (bytes.Length - offset < 54 || bytes[offset] != (byte)'B' || bytes[offset + 1] != (byte)'M') return null;
            int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 2, 4));
            if (length < 54 || length > bytes.Length - offset) return null;
            frames.Add(bytes.AsSpan(offset, length).ToArray());
            offset += length;
        }
        // Unsupported or partial output falls back to independent seeks.
        return offset == bytes.Length ? frames : null;
    }

    public async Task<byte[]?> ReadImageThumbnailAsync(FileItem file, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var format = file.Extension.ToLowerInvariant() switch
        {
            ".webp" => "webp_pipe",
            ".avif" or ".heic" or ".heif" => "mov",
            ".svg" => "svg_pipe",
            _ => null
        };
        if (format is null || !File.Exists(options.FfmpegPath) || !TryStamp(file.FullPath, out var stamp)
            || stamp.Size != file.Size || stamp.ModifiedUtc != file.ModifiedUtc) return null;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!SameStamp(stamp)) return null;
            var result = await RunAsync(options.FfmpegPath,
                ["-v", "error", "-nostdin", "-threads", "1", "-filter_threads", "1", "-protocol_whitelist", "file,pipe",
                 "-max_pixels", "40000000", "-f", format, "-i", stamp.Path, "-map", "0:v:0", "-frames:v", "1",
                 "-an", "-sn", "-vf", "scale=240:180:force_original_aspect_ratio=decrease", "-c:v", "png",
                 "-f", "image2pipe", "pipe:1"], cancellationToken).ConfigureAwait(false);
            return result.ExitCode == 0 && SameStamp(stamp) ? result.Output : null;
        }
        finally { gate.Release(); }
    }

    public async Task<byte[]?> ReadAudioCoverAsync(FileItem file, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var format = file.Extension.ToLowerInvariant() switch
        {
            ".mp3" => "mp3",
            ".flac" => "flac",
            ".m4a" => "mov",
            ".wma" => "asf",
            _ => null
        };
        if (format is null || !File.Exists(options.FfmpegPath) || !TryStamp(file.FullPath, out var stamp) ||
            stamp.Size != file.Size || stamp.ModifiedUtc != file.ModifiedUtc) return null;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!SameStamp(stamp)) return null;
            var result = await RunAsync(options.FfmpegPath,
                ["-v", "error", "-nostdin", "-threads", "1", "-filter_threads", "1", "-protocol_whitelist", "file,pipe",
                 "-max_pixels", "40000000", "-f", format, "-i", stamp.Path, "-map", "0:v:disp:attached_pic", "-frames:v", "1",
                 "-an", "-sn", "-vf", "scale=240:180:force_original_aspect_ratio=decrease", "-c:v", "png",
                 "-f", "image2pipe", "pipe:1"], cancellationToken).ConfigureAwait(false);
            return result.ExitCode == 0 && SameStamp(stamp) ? result.Output : null;
        }
        finally { gate.Release(); }
    }

    public async Task<bool> HasAudioStreamAsync(string path, CancellationToken cancellationToken = default)
    {
        var format = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".wav" => "wav",
            ".mp3" => "mp3",
            ".flac" => "flac",
            ".m4a" => "mov",
            ".aac" => "aac",
            ".ogg" or ".opus" => "ogg",
            ".wma" => "asf",
            ".aiff" => "aiff",
            ".ape" => "ape",
            _ => null
        };
        if (format is null || !File.Exists(options.FfprobePath) || !TryStamp(path,out var stamp)) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            await gate.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (!SameStamp(stamp)) return false;
                var result = await RunAsync(options.FfprobePath,
                    ["-v","error","-protocol_whitelist","file,pipe","-probesize","1000000","-analyzeduration","1000000",
                     "-f",format,"-select_streams","a:0","-show_entries","stream=codec_type","-of","csv=p=0",stamp.Path],timeout.Token).ConfigureAwait(false);
                return result.ExitCode == 0 && result.Output is { } bytes &&
                    System.Text.Encoding.ASCII.GetString(bytes).Trim() == "audio" && SameStamp(stamp);
            }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }

    public async Task<byte[]?> CreateStoryboardSheetAsync(FileItem file, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        VideoDiskCache? cacheOwner;
        lock (cacheGuard) cacheOwner = file.IsPrivate ? null : diskCache;
        long cacheGeneration=cacheOwner?.Generation ?? 0;
        if (!File.Exists(options.FfmpegPath) || !TryStamp(file.FullPath, out var stamp)
            || stamp.Size != file.Size || stamp.ModifiedUtc != file.ModifiedUtc) return null;
        var metadata = file.Video ?? (await ProbeAsync(file.FullPath, cancellationToken).ConfigureAwait(false)).Metadata;
        if (metadata is null || metadata.VideoStreamIndex < 0 || !SameStamp(stamp)) return null;
        var duration = metadata.DurationSeconds is double d && double.IsFinite(d) && d > 0 ? d : 0;
        var ratios = duration <= 12 ? new[] { .10, .35, .60, .85 }
            : duration <= 300 ? new[] { .08, .24, .40, .56, .72, .88 } : new[] { .06, .22, .38, .54, .70, .86 };
        var last = Math.Max(0, duration - .1);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "storyboard-v3|" + file.IsPrivate + "|" + stamp.Path.ToUpperInvariant() + "|" + stamp.Size + "|" + stamp.ModifiedUtc.Ticks + "|" + stamp.Identity + "|" + JsonSerializer.Serialize(metadata))));
        try
        {
            if (cacheOwner is not null)
            {
                var bytes=await cacheOwner.ReadStoryboardAsync(fingerprint,cancellationToken).ConfigureAwait(false);
                if(bytes is not null && ValidStoryboardJpeg(bytes) && SameStamp(stamp)) return bytes;
            }
            byte[]? sheet = null;
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var columns = ratios.Length / 2;
                var width = columns * 240;
                var pixels = new byte[width * 270 * 3];
                var frames = new List<(byte[] Pixels, double Seconds)>();
                for (var index = 0; index < ratios.Length; index++)
                {
                    var seconds = Math.Min(duration * ratios[index], last);
                    byte[]? frame = null;
                    var frameSeconds = seconds;
                    for (var attempt = 0; attempt < 2; attempt++)
                    {
                        if (!SameStamp(stamp)) return null;
                        var result = await RunAsync(options.FfmpegPath,
                            ["-v", "error", "-nostdin", "-threads", "1", "-filter_threads", "1", "-protocol_whitelist", "file,pipe",
                             "-ss", seconds.ToString("0.######", CultureInfo.InvariantCulture), "-i", stamp.Path,
                             "-map", "0:" + metadata.VideoStreamIndex.ToString(CultureInfo.InvariantCulture), "-frames:v", "1", "-an", "-sn",
                             "-vf", "scale=240:135:force_original_aspect_ratio=decrease,pad=240:135:(ow-iw)/2:(oh-ih)/2:black", "-pix_fmt", "bgr24", "-c:v", "bmp", "-f", "image2pipe", "pipe:1"], cancellationToken).ConfigureAwait(false);
                        if (result.ExitCode != 0 || result.Output is not byte[] candidate || Brightness(candidate) is not double brightness)
                        {
                            // Retain the first valid dark frame if the brighter-frame retry is beyond
                            // the last actual sample or otherwise unusable. Cancellation still propagates.
                            if (frame is not null) break;
                            // A one-frame clip may have no frame after a fractional seek.
                            if (attempt == 0 && duration is > 0 and <= 1) { seconds = 0; continue; }
                            return null;
                        }
                        frame = candidate;
                        frameSeconds = seconds;
                        if (brightness >= 8 || duration <= 5 || attempt == 1) break;
                        seconds = Math.Min(seconds + 1.5, last);
                    }
                    if (frame is null) return null;
                    frames.Add((frame, frameSeconds));
                }
                // A low-light retry can cross the next nominal sample in short videos.
                var chronological = frames.OrderBy(frame => frame.Seconds).ToArray();
                for (var index = 0; index < chronological.Length; index++)
                {
                    var (frame, seconds) = chronological[index];
                    if (!CopyStoryboardFrame(frame, pixels, width, index % columns * 240, index / columns * 135)) return null;
                    DrawTimestamp(pixels, width, index % columns * 240 + 5, index / columns * 135 + 119,
                        "#" + (index + 1) + " " + ((long)seconds / 60).ToString("00", CultureInfo.InvariantCulture) + ":" + ((long)seconds % 60).ToString("00", CultureInfo.InvariantCulture));
                }
                var bmp = StoryboardBmp(pixels, width, 270);
                // FFmpeg's MJPEG qscale is inverted; q=5 is approximately the quality-75 starting point.
                foreach (var quality in new[] { 5, 8, 12, 18, 25, 31 })
                {
                    if (!SameStamp(stamp)) return null;
                    var encoded = await RunAsync(options.FfmpegPath,
                        ["-v", "error", "-threads", "1", "-filter_threads", "1", "-protocol_whitelist", "file,pipe", "-f", "image2pipe", "-c:v", "bmp", "-i", "pipe:0", "-frames:v", "1", "-an", "-sn", "-c:v", "mjpeg", "-q:v", quality.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuvj420p", "-f", "image2pipe", "pipe:1"], cancellationToken, bmp).ConfigureAwait(false);
                    if (encoded.ExitCode != 0 || encoded.Output is not byte[] jpeg) return null;
                    if (!ValidStoryboardJpeg(jpeg)) continue;
                    if (!SameStamp(stamp)) return null;
                    sheet = jpeg;
                    break;
                }
            }
            finally { gate.Release(); }

            if (sheet is null || !SameStamp(stamp)) return null;
            if (cacheOwner is not null)
                await cacheOwner.WriteStoryboardAsync(fingerprint, sheet, cacheGeneration, cancellationToken).ConfigureAwait(false);
            return sheet;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static bool ValidStoryboardJpeg(byte[] bytes) => bytes.Length is > 4 and < 150000
        && 23L + ((bytes.Length + 2L) / 3) * 4 <= 200000 && bytes[0] == 255 && bytes[1] == 216 && bytes[^2] == 255 && bytes[^1] == 217;

    public async Task<IReadOnlyList<PersonVideoFrame>> ReadPersonFramesAsync(FileItem file, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryStamp(file.FullPath, out var stamp) || stamp.Size != file.Size || stamp.ModifiedUtc != file.ModifiedUtc ||
            file.Identity.Length != 0 && stamp.Identity != file.Identity)
            throw new IOException("视频已变化，请刷新来源。");
        var metadata = file.Video ?? (await ProbeAsync(file.FullPath, cancellationToken).ConfigureAwait(false)).Metadata;
        if (metadata is null || metadata.VideoStreamIndex < 0) throw new IOException("无法读取视频轨道。");
        double duration = metadata.DurationSeconds is double d && double.IsFinite(d) && d > 0 ? d : 0;
        int count = duration <= 60 ? 6 : 8;
        var samples = Enumerable.Range(0, count)
            .Select(index => Math.Min(duration * index / count, Math.Max(0, duration - .05))).Distinct().ToList();
        var frames = new List<PersonVideoFrame>(count);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (int index = 0; index < samples.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double seconds = samples[index];
                if (!SameStamp(stamp)) throw new IOException("视频已变化，请刷新来源。");
                var result = await RunAsync(options.FfmpegPath,
                    ["-v", "error", "-nostdin", "-threads", "1", "-filter_threads", "1", "-protocol_whitelist", "file,pipe",
                     "-ss", seconds.ToString("0.######", CultureInfo.InvariantCulture), "-i", stamp.Path,
                     "-map", "0:" + metadata.VideoStreamIndex.ToString(CultureInfo.InvariantCulture), "-frames:v", "1", "-an", "-sn",
                     "-vf", "scale=640:640:force_original_aspect_ratio=decrease", "-pix_fmt", "bgr24", "-c:v", "bmp",
                     "-f", "image2pipe", "pipe:1"], cancellationToken).ConfigureAwait(false);
                if (result.ExitCode == 0 && result.Output is byte[] bytes && Brightness(bytes, 640, 640) is not null)
                    frames.Add(new(bytes, seconds));
                if (result.Timeout || result.Missing) throw new IOException("视频抽帧超时或工具不可用。");
            }
            if (frames.Count == 0 || !SameStamp(stamp)) throw new IOException("视频无法读取或已变化。");
            return frames;
        }
        finally { gate.Release(); }
    }

    private static bool CopyStoryboardFrame(byte[] bmp, byte[] target, int targetWidth, int left, int top)
    {
        if (Brightness(bmp) is null) return false;
        var offset = BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(10));
        var width = BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(18));
        var height = BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(22));
        var bits = BinaryPrimitives.ReadUInt16LittleEndian(bmp.AsSpan(28));
        if (width != 240 || Math.Abs(height) != 135) return false;
        var stride = ((width * bits + 31) / 32) * 4;
        for (var y = 0; y < 135; y++)
            for (var x = 0; x < 240; x++)
            {
                var source = offset + (height > 0 ? 134 - y : y) * stride + x * (bits / 8);
                var destination = ((top + y) * targetWidth + left + x) * 3;
                bmp.AsSpan(source, 3).CopyTo(target.AsSpan(destination, 3));
            }
        return true;
    }

    private static byte[] StoryboardBmp(byte[] pixels, int width, int height)
    {
        var bmp = new byte[54 + pixels.Length];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), -height);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28), 24);
        pixels.CopyTo(bmp, 54);
        return bmp;
    }

    private static void DrawTimestamp(byte[] pixels, int width, int left, int top, string text)
    {
        // Tiny fixed 3x5 glyphs avoid platform drawing dependencies and installed fonts.
        string[] digits = ["111101101101111", "010110010010111", "111001111100111", "111001111001111", "101101111001001", "111100111001111", "111100111101111", "111001001001001", "111101111101111", "111101111001111"];
        for (var y = 0; y < 14; y++)
            for (var x = 0; x < text.Length * 8 + 4; x++)
                pixels.AsSpan(((top - 2 + y) * width + left - 2 + x) * 3, 3).Clear();
        for (var i = 0; i < text.Length; i++)
        {
            var glyph = text[i] is >= '0' and <= '9' ? digits[text[i] - '0'] : text[i] == ':' ? "000010000010000" : text[i] == '#' ? "101111101111101" : "000000000000000";
            for (var y = 0; y < 5; y++) for (var x = 0; x < 3; x++)
                if (glyph[y * 3 + x] == '1')
                    for (var yy = 0; yy < 2; yy++) for (var xx = 0; xx < 2; xx++)
                        pixels.AsSpan(((top + y * 2 + yy) * width + left + i * 8 + x * 2 + xx) * 3, 3).Fill(255);
        }
    }

    private async Task<ProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken, byte[]? input = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 1, 120)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        using var process = new Process { StartInfo = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input is not null } };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        try
        {
            if (!process.Start()) return new(-1, null, Missing: true);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { return new(-1, null, Missing: true); }
        using var registration = linked.Token.Register(() => Kill(process));
        var output = ReadBoundedAsync(process.StandardOutput.BaseStream, process, linked.Token);
        var errors = DrainAsync(process.StandardError.BaseStream, linked.Token);
        var writing = input is null ? Task.CompletedTask : WriteInputAsync(process, input, linked.Token);
        try
        {
            await Task.WhenAll(output, errors, writing, process.WaitForExitAsync(linked.Token)).ConfigureAwait(false);
            return new(process.ExitCode, await output.ConfigureAwait(false));
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException)
        {
            Kill(process);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            // Both pipe readers must finish before process disposal, including overflow cases.
            try { await Task.WhenAll(output, errors, writing).ConfigureAwait(false); } catch (Exception readError) when (readError is IOException or OperationCanceledException or InvalidOperationException) { }
            cancellationToken.ThrowIfCancellationRequested();
            return new(-1, null, Timeout: timeout.IsCancellationRequested);
        }
    }

    private static async Task WriteInputAsync(Process process, byte[] input, CancellationToken token)
    {
        try { await process.StandardInput.BaseStream.WriteAsync(input.AsMemory(), token).ConfigureAwait(false); }
        finally { process.StandardInput.Close(); }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, Process process, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        while (true)
        {
            var count = await stream.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false);
            if (count == 0) return buffer.ToArray();
            if (buffer.Length + count > OutputLimit) { Kill(process); throw new IOException("Tool output limit exceeded."); }
            buffer.Write(chunk, 0, count);
        }
    }

    private static async Task DrainAsync(Stream stream, CancellationToken token)
    {
        var chunk = new byte[8192];
        while (await stream.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false) != 0) { }
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }

    private static async Task<bool> PersistAsync(string destination, byte[] bytes, FileStamp source, CancellationToken token,
        Func<Action, bool>? commit = null)
    {
        string? temporary = null;
        try
        {
            var target = Path.GetFullPath(destination);
            var parent = Path.GetDirectoryName(target);
            if (parent is null || !Directory.Exists(parent) || !SafeAncestors(parent) || string.Equals(target, source.Path, StringComparison.OrdinalIgnoreCase)) return false;
            if (File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) return false;
            temporary = Path.Combine(parent, ".cover-" + Guid.NewGuid().ToString("N") + ".bmp");
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.Asynchronous))
            {
                await output.WriteAsync(bytes.AsMemory(), token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (!SafeAncestors(parent) || !SameStamp(source)) return false;
            var ready = temporary;
            void Replace() => File.Move(ready, target, overwrite: true);
            if (commit is null) Replace();
            else if (!commit(Replace)) return false;
            temporary = null;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
        finally { if (temporary is not null) { try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } } }
    }

    private static bool TryStamp(string path, out FileStamp stamp)
    {
        stamp = default;
        try
        {
            var full = Path.GetFullPath(path);
            if (!SafeAncestors(full)) return false;
            var info = new FileInfo(full);
            if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
            stamp = new(full, info.Length, info.LastWriteTimeUtc, SafePath.FileIdentity(full));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    private static bool SafeAncestors(string path)
    {
        for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    private static bool SameStamp(FileStamp stamp) => TryStamp(stamp.Path, out var current) && current == stamp;
    private static string String(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? (value.GetString() ?? "")[..Math.Min(value.GetString()?.Length ?? 0, 1024)] : "";
    private static int? Integer(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    private static int? PositiveInteger(JsonElement element, string name) => Integer(element, name) is int number && number > 0 ? number : null;
    private static double? PositiveDouble(string value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) && number > 0 ? number : null;
    private static double? FrameRate(string value)
    {
        var parts = value.Split('/');
        if (parts.Length == 1) return PositiveDouble(value);
        if (parts.Length != 2 || PositiveDouble(parts[0]) is not double numerator || PositiveDouble(parts[1]) is not double denominator) return null;
        var rate = numerator / denominator;
        return double.IsFinite(rate) && rate > 0 ? rate : null;
    }

    private static double? Brightness(byte[] bmp, int maxWidth = 320, int maxHeight = 180)
    {
        if (bmp.Length < 54 || bmp[0] != 'B' || bmp[1] != 'M') return null;
        var span = bmp.AsSpan();
        var offset = BinaryPrimitives.ReadInt32LittleEndian(span[10..]);
        var dib = BinaryPrimitives.ReadInt32LittleEndian(span[14..]);
        var width = BinaryPrimitives.ReadInt32LittleEndian(span[18..]);
        var height = BinaryPrimitives.ReadInt32LittleEndian(span[22..]);
        var bits = BinaryPrimitives.ReadUInt16LittleEndian(span[28..]);
        if (dib < 40 || dib > bmp.Length - 14 || offset < 14 + dib || width < 1 || width > maxWidth ||
            height == 0 || height < -maxHeight || height > maxHeight
            || BinaryPrimitives.ReadUInt16LittleEndian(span[26..]) != 1 || bits is not (24 or 32) || BinaryPrimitives.ReadInt32LittleEndian(span[30..]) != 0) return null;
        var rows = Math.Abs(height);
        var stride = ((width * bits + 31) / 32) * 4;
        if (offset > bmp.Length || (long)offset + (long)stride * rows > bmp.Length) return null;
        double sum = 0;
        for (var y = 0; y < rows; y++)
            for (var x = 0; x < width; x++)
            {
                var index = offset + y * stride + x * (bits / 8);
                sum += .0722 * bmp[index] + .7152 * bmp[index + 1] + .2126 * bmp[index + 2];
            }
        return sum / (width * rows);
    }

    public void Dispose() => gate.Dispose();
    private readonly record struct FileStamp(string Path, long Size, DateTime ModifiedUtc, string Identity);
    private sealed record ProcessResult(int ExitCode, byte[]? Output, bool Timeout = false, bool Missing = false);
}
