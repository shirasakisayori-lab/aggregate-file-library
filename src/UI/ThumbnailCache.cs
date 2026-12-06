using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FileLibrary.Core;

namespace FileLibrary.UI;

internal sealed record ThumbnailResult(ImageSource Image, bool IsThumbnail);

internal sealed class ThumbnailCache
{
    private static readonly HashSet<string> Raster = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".tif", ".tiff" };
    private readonly string _directory;
    private readonly string _videoDirectory;
    private readonly string _playlistDirectory;
    private readonly IVideoTools? _videoTools;
    private readonly VideoDiskCache _videoDiskCache;
    private readonly ViewportGate _lookupSlots = new(8, 96);
    private readonly ViewportGate _decodeSlots = new(Math.Clamp(Environment.ProcessorCount / 2, 4, 8), 96);
    private readonly ViewportGate _videoSlots = new(2, 48);
    private readonly int _decodeCapacity = Math.Clamp(Environment.ProcessorCount / 2, 4, 8);
    private const int SaveCapacity = 2;
    private readonly SemaphoreSlim _saveSlots = new(SaveCapacity);
    private readonly SemaphoreSlim _clearGate = new(1);
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(1500);
    private const int SaveQueueLimit = 128;
    private const int MemoryCapacity = 2048;
    private readonly Dictionary<string, LinkedListNode<(string Key, ThumbnailResult? Result, long RetryAt)>> _memory =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, ThumbnailResult? Result, long RetryAt)> _order = new();
    private readonly Dictionary<string, ThumbnailWork> _work = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _diskCacheReady;
    private int _queuedSaves;

    private sealed class ThumbnailWork
    {
        internal readonly SemaphoreSlim Gate = new(1);
        internal int Users;
    }
    private readonly object _guard = new();
    private CancellationTokenSource _cacheCancel = new();
    private long _generation;
    private bool _clearing;
    private int _savedImages;
    private int _savedVideoCovers;
    public int ImageCacheMegabytes { get; private set; } = 512;
    public int VideoCacheMegabytes { get; private set; } = 64;

    public ThumbnailCache(string dataDirectory, IVideoTools? videoTools)
        : this(dataDirectory, videoTools, null, null) { }

    public ThumbnailCache(string dataDirectory, IVideoTools? videoTools = null,
        int? imageCacheMegabytes = null, int? videoCacheMegabytes = null)
    {
        _directory = Path.Combine(dataDirectory, "thumbnails");
        _videoDirectory = Path.Combine(_directory, "video");
        _playlistDirectory = Path.Combine(dataDirectory, "playlist-cache");
        _videoTools = videoTools;
        _diskCacheReady = PreparePublicDiskCache(dataDirectory);
        _videoDiskCache = videoTools is VideoTools tools ? tools.ConfigureVideoDiskCache(dataDirectory) : new VideoDiskCache(dataDirectory);
        if (imageCacheMegabytes is 256 or 512 or 1024 or 2048) ImageCacheMegabytes = imageCacheMegabytes.Value;
        if (videoCacheMegabytes is { } requested) VideoCacheMegabytes = Math.Clamp(requested, 16, 1024);
        else
        {
            try
            {
                if (int.TryParse(File.ReadAllText(Path.Combine(dataDirectory, "video-cache-limit.txt")), out var limit))
                    VideoCacheMegabytes = Math.Clamp(limit, 16, 1024);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        _videoDiskCache.SetLimit(VideoCacheMegabytes);
        QueueLimitTrim(imageChanged: false, videoChanged: true);
    }

    public async Task SetVideoCacheLimitAsync(int megabytes)
    {
        VideoCacheMegabytes = Math.Clamp(megabytes, 16, 1024);
        _videoDiskCache.SetLimit(VideoCacheMegabytes);
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(_directory)!, "video-cache-limit.txt"),
            VideoCacheMegabytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await _clearGate.WaitAsync().ConfigureAwait(false);
        try { await Task.Run(TrimVideoCache).ConfigureAwait(false); }
        finally { _clearGate.Release(); }
    }

    public void ApplyLimits(int imageMegabytes, int? videoMegabytes)
    {
        var imageLimit = imageMegabytes is 256 or 512 or 1024 or 2048 ? imageMegabytes : 512;
        var imageChanged = ImageCacheMegabytes != imageLimit;
        ImageCacheMegabytes = imageLimit;
        var videoChanged = false;
        if (videoMegabytes is { } video)
        {
            var videoLimit = video is 64 or 256 or 1024 ? video : 64;
            videoChanged = VideoCacheMegabytes != videoLimit;
            VideoCacheMegabytes = videoLimit;
            if (videoChanged) _videoDiskCache.SetLimit(videoLimit);
        }
        if (imageChanged || videoChanged) QueueLimitTrim(imageChanged, videoChanged);
    }

    private void QueueLimitTrim(bool imageChanged, bool videoChanged)
    {
        _ = Task.Run(async () =>
            {
                await _clearGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (imageChanged) Trim(_directory, "*.png", ImageCacheMegabytes, 15_000);
                    if (videoChanged) TrimVideoCache();
                }
                finally { _clearGate.Release(); }
            });
    }

    public Task ClearVideoCacheAsync() => ClearCacheAsync(videoOnly: true);

    public Task ClearAllAsync() => ClearCacheAsync(videoOnly: false);

    public void PurgeMemory()
    {
        CancellationTokenSource old;
        lock (_guard)
        {
            old = _cacheCancel;
            _cacheCancel = new CancellationTokenSource();
            _generation++;
            _memory.Clear(); _order.Clear();
        }
        // Cancellation callbacks can enter a gate; never invoke them under _guard.
        old.Cancel();
        old.Dispose();
    }

    private async Task ClearCacheAsync(bool videoOnly)
    {
        await _clearGate.WaitAsync().ConfigureAwait(false);
        try
        {
            CancellationTokenSource old;
            lock (_guard) { old = _cacheCancel; _generation++; _clearing = true; }
            try { old.Cancel(); } catch (ObjectDisposedException) { }
            for (var i = 0; i < _decodeCapacity; i++) await _decodeSlots.WaitAsync(true, CancellationToken.None).ConfigureAwait(false);
            for (var i = 0; i < 2; i++) await _videoSlots.WaitAsync(true, CancellationToken.None).ConfigureAwait(false);
            if (!videoOnly)
                for (var i = 0; i < SaveCapacity; i++) await _saveSlots.WaitAsync().ConfigureAwait(false);
            try
            {
                await Task.Run(() =>
                {
                    if (!videoOnly)
                    {
                        DeleteCachedFiles(_directory, "*.png");
                        DeleteCachedFiles(_playlistDirectory, "播放列表-*.m3u8");
                    }
                }).ConfigureAwait(false);
                await _videoDiskCache.ClearAsync().ConfigureAwait(false);
                lock (_guard)
                {
                    _memory.Clear();
                    _order.Clear();
                }
            }
            finally
            {
                lock (_guard)
                {
                    if (ReferenceEquals(_cacheCancel, old)) _cacheCancel = new CancellationTokenSource();
                    _clearing = false;
                }
                // PurgeMemory may already have disposed this source.
                old.Dispose();
                for (var i = 0; i < _decodeCapacity; i++) _decodeSlots.Release();
                for (var i = 0; i < 2; i++) _videoSlots.Release();
                if (!videoOnly) _saveSlots.Release(SaveCapacity);
            }
        }
        finally { _clearGate.Release(); }
    }

    private bool PreparePublicDiskCache(string dataDirectory)
    {
        try
        {
            var marker = Path.Combine(dataDirectory, "thumbnail-cache-privacy-v1");
            if (File.Exists(marker))
            {
                SafePath.EnsureNoReparsePoints(marker);
                return true;
            }
            // The previous release used opaque hashes for both scopes in the same directories.
            SafePath.EnsureNoReparsePoints(dataDirectory);
            DeleteCachedFiles(_directory, "*.png");
            DeleteCachedFiles(_videoDirectory, "*.bmp");
            DeleteCachedFiles(Path.Combine(_directory, "video-ai"), "*.jpg");
            DeleteCachedFiles(_playlistDirectory, "播放列表-*.m3u8");
            using var ready = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Legacy thumbnail cleanup: {0}", ex.GetType().Name);
            return false;
        }
    }

    private static void DeleteCachedFiles(string directory, string pattern)
    {
        if (!Directory.Exists(directory)) return;
        SafePath.EnsureNoReparsePoints(directory);
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles(pattern))
        {
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            var name = Path.GetFileNameWithoutExtension(file.Name);
            if (name.Length == 64 && name.All(char.IsAsciiHexDigit) ||
                name.StartsWith("播放列表-", StringComparison.Ordinal) && Guid.TryParseExact(name[5..], "N", out _))
                file.Delete();
        }
    }

    public async Task<ImageSource?> GetAsync(FileItem file, CancellationToken cancellationToken = default)
        => (await GetThumbnailAsync(file, cancellationToken).ConfigureAwait(false)) is { IsThumbnail: true } result
            ? result.Image : null;

    public Task<ThumbnailResult?> GetThumbnailAsync(FileItem file, CancellationToken cancellationToken = default)
        => ReadThumbnailAsync(file, waitForAdmission: false, cancellationToken);

    // Realized containers may wait for capacity. Recycling and unloading cancel their wait.
    internal Task<ThumbnailResult?> GetThumbnailForRowAsync(FileItem file, CancellationToken cancellationToken)
        => ReadThumbnailAsync(file, waitForAdmission: true, cancellationToken);

    public bool TryGetMemoryThumbnail(FileItem file, [NotNullWhen(true)] out ThumbnailResult? result)
    {
        var online = file.Status is "Online" or "Partial";
        var extension = file.Extension.ToLowerInvariant();
        var typeIcon = IsTypeIcon(file, extension);
        var memoryKey = MemoryKey(file, extension, typeIcon);
        lock (_guard)
        {
            if (TryGetMemoryThumbnail(memoryKey, online, out var cached) && (typeIcon || cached?.IsThumbnail == true))
            {
                result = cached;
                return result is not null;
            }
            result = null;
            return false;
        }
    }

    private bool TryGetMemoryThumbnail(string key, bool online, out ThumbnailResult? result)
    {
        result = null;
        if (_clearing || !_memory.TryGetValue(key, out var cached)) return false;
        if (cached.Value.RetryAt != 0 && (!online || Environment.TickCount64 >= cached.Value.RetryAt))
        {
            _memory.Remove(key);
            _order.Remove(cached);
            return false;
        }
        _order.Remove(cached);
        _order.AddFirst(cached);
        result = cached.Value.Result;
        return true;
    }

    private static bool IsTypeIcon(FileItem file, string extension) =>
        file is { Kind: "video", VideoStatus: "Invalid" } || file.Kind is not ("video" or "image" or "audio") && !Raster.Contains(extension) &&
        extension is not (".pdf" or ".docx" or ".pptx" or ".xlsx");

    private static string FileKey(FileItem file) =>
        FormattableString.Invariant($"{file.IsPrivate}|{file.Id}|{file.SourceId}|{file.FullPath}|{file.ModifiedUtc.Ticks}|{file.Size}|{file.Identity}|thumb-v3");

    private static string VideoKey(FileItem file) =>
        FormattableString.Invariant($"{file.IsPrivate}|{file.FullPath.ToUpperInvariant()}|{file.ModifiedUtc.Ticks}|{file.Size}|{file.Identity}|{file.CoverSeconds?.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}|cover-v2|{file.VideoStatus}");

    private static string MemoryKey(FileItem file, string extension, bool typeIcon) => typeIcon ? $"{file.IsPrivate}|{extension}" :
        file.Kind == "video" ? VideoKey(file) : FileKey(file);

    private async Task<ThumbnailResult?> ReadThumbnailAsync(FileItem file, bool waitForAdmission, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var started = PerformanceTrace.Start();
        bool video = file.Kind == "video";
        bool online = file.Status is "Online" or "Partial";
        var extension = file.Extension.ToLowerInvariant();
        bool typeIcon = IsTypeIcon(file, extension);
        if (typeIcon && !online) return null;
        var memoryKey = MemoryKey(file, extension, typeIcon);
        CancellationTokenSource linked;
        ThumbnailWork work;
        long generation;
        lock (_guard)
        {
            if (TryGetMemoryThumbnail(memoryKey, online, out var cached))
            {
                PerformanceTrace.End("thumbnail-memory-hit", started);
                return cached;
            }
            if (_clearing) throw new OperationCanceledException("Thumbnail cache is being cleared.");
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cacheCancel.Token);
            generation = _generation;
            if (!_work.TryGetValue(memoryKey, out work!)) _work.Add(memoryKey, work = new ThumbnailWork());
            work.Users++;
        }

        var token = linked.Token;
        try
        {
            await work.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                lock (_guard)
                {
                    token.ThrowIfCancellationRequested();
                    if (generation != _generation) throw new OperationCanceledException(token);
                    if (TryGetMemoryThumbnail(memoryKey, online, out var cached))
                    {
                        PerformanceTrace.End("thumbnail-memory-hit", started);
                        return cached;
                    }
                }
                return await DecodeAsync().ConfigureAwait(false);
            }
            finally { work.Gate.Release(); }
        }
        finally
        {
            linked.Dispose();
            lock (_guard)
                if (--work.Users == 0)
                {
                    _work.Remove(memoryKey);
                    work.Gate.Dispose();
                }
        }

        async Task<ThumbnailResult?> DecodeAsync()
        {
            bool useDisk = !file.IsPrivate && _diskCacheReady;
            var key = typeIcon ? extension : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(video ? VideoKey(file) : FileKey(file))));
            var path = Path.Combine(video ? _videoDirectory : _directory, key + (video ? ".bmp" : ".png"));
            ThumbnailResult? result = null;
            if (!typeIcon && useDisk)
            {
                if (!await _lookupSlots.WaitAsync(waitForAdmission, token).ConfigureAwait(false)) return null;
                try
                {
                    result = await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (TryLoad(path) is { } saved)
                        {
                            PerformanceTrace.End("thumbnail-disk-hit", started);
                            return new ThumbnailResult(saved, true);
                        }
                        // Image and document decoding also tries the Shell as needed, after validating the source.
                        if (!online || !video || file.CoverSeconds.HasValue) return null;
                        try
                        {
                            SafePath.EnsureNoReparsePoints(file.FullPath);
                            var info = new FileInfo(file.FullPath);
                            if (info.Length != file.Size || info.LastWriteTimeUtc != file.ModifiedUtc) return null;
                            var image = TryShell(file.FullPath, thumbnail: true, cacheOnly: true);
                            info.Refresh();
                            if (info.Length != file.Size || info.LastWriteTimeUtc != file.ModifiedUtc) return null;
                            return image is null ? null : new ThumbnailResult(image, true);
                        }
                        catch (Exception ex) when (ReadFailure(ex)) { return null; }
                    }, token).ConfigureAwait(false);
                }
                finally { _lookupSlots.Release(); }
            }
            if (result is null && (typeIcon || !video && online))
            {
                if (!await _decodeSlots.WaitAsync(waitForAdmission, token).ConfigureAwait(false)) return null;
                try
                {
                    token.ThrowIfCancellationRequested();
                    result = await Task.Run(async () =>
                    {
                        if (typeIcon)
                        {
                            try { return ShellThumbnail.ReadTypeIcon(key) is { } icon ? new ThumbnailResult(icon, false) : null; }
                            catch (Exception ex) when (ReadFailure(ex)) { return null; }
                        }
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            SafePath.EnsureNoReparsePoints(file.FullPath);
                            var info = new FileInfo(file.FullPath);
                            if (info.Length != file.Size || info.LastWriteTimeUtc != file.ModifiedUtc) return null;
                            var image = await ReadVisualAsync(file, token).ConfigureAwait(false);
                            if (image is not null)
                            {
                                info.Refresh();
                                if (info.Length != file.Size || info.LastWriteTimeUtc != file.ModifiedUtc) return null;
                                token.ThrowIfCancellationRequested();
                                if (useDisk) QueueSave(path, image, generation);
                                return new ThumbnailResult(image, true);
                            }
                            token.ThrowIfCancellationRequested();
                            return ShellThumbnail.ReadTypeIcon(extension) is { } icon ? new ThumbnailResult(icon, false) : null;
                        }
                        catch (Exception ex) when (ReadFailure(ex)) { return null; }
                    }, token).ConfigureAwait(false);
                }
                finally { _decodeSlots.Release(); }
            }

            if (video && !typeIcon && result is null && online)
            {
                if (!await _videoSlots.WaitAsync(waitForAdmission, token).ConfigureAwait(false)) return null;
                try
                {
                    result = await Task.Run(async () =>
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            SafePath.EnsureNoReparsePoints(file.FullPath);
                            var info = new FileInfo(file.FullPath);
                            if (info.Length != file.Size || info.LastWriteTimeUtc != file.ModifiedUtc) return null;
                            var image = await ReadVideoAsync(file, useDisk ? path : null, generation, token).ConfigureAwait(false);
                            info.Refresh();
                            if (info.Length != file.Size || info.LastWriteTimeUtc != file.ModifiedUtc) return null;
                            token.ThrowIfCancellationRequested();
                            if (image is not null) return new ThumbnailResult(image, true);
                            return ShellThumbnail.ReadTypeIcon(extension) is { } icon ? new ThumbnailResult(icon, false) : null;
                        }
                        catch (Exception ex) when (ReadFailure(ex)) { return null; }
                    }, token).ConfigureAwait(false);
                }
                finally { _videoSlots.Release(); }
            }
            lock (_guard)
            {
                token.ThrowIfCancellationRequested();
                if (generation != _generation) throw new OperationCanceledException(token);
                if (result is not null || online && !typeIcon)
                {
                    var retryAt = result?.IsThumbnail == true || typeIcon ? 0 :
                        Environment.TickCount64 + (long)RetryDelay.TotalMilliseconds;
                    _memory.Add(memoryKey, _order.AddFirst((memoryKey, result, retryAt)));
                    if (_order.Count > MemoryCapacity)
                    {
                        _memory.Remove(_order.Last!.Value.Key);
                        _order.RemoveLast();
                    }
                }
            }
            PerformanceTrace.End(result == null ? "thumbnail-unavailable" :
                result.IsThumbnail ? "thumbnail-ready" : "thumbnail-icon", started);
            return result;
        }
    }
    private async Task<BitmapSource?> ReadVideoAsync(FileItem file, string? cover, long generation, CancellationToken token)
    {
        if (_videoTools is null) return null;
        var started = PerformanceTrace.Start();
        try
        {
            if (_videoTools is VideoTools tools)
            {
                var prepared = await tools.PrepareCoverAsync(file, file.CoverSeconds, token).ConfigureAwait(false);
                if (prepared is null) return null;
                using var input = new MemoryStream(prepared.Bitmap, writable: false);
                var image = Load(input);
                if (!file.IsPrivate && cover is not null) QueueSave(() => SaveVideoCover(cover, prepared, generation));
                return image;
            }

            // Older injected IVideoTools implementations may only implement the file-based method.
            var bytes = await _videoTools.ReadCoverAsync(file, file.CoverSeconds, token).ConfigureAwait(false);
            if (bytes is not null)
            {
                using var input = new MemoryStream(bytes, writable: false);
                return Load(input);
            }
            if (file.IsPrivate || cover is null) return null;
            EnsureCacheDirectory(_videoDirectory);
            if (!await _videoTools.CreateCoverAsync(file, cover, file.CoverSeconds, token).ConfigureAwait(false)) return null;
            TrimAfterCoverSave();
            return TryLoad(cover);
        }
        finally { PerformanceTrace.End("thumbnail-video-cover", started); }
    }

    private async Task SaveVideoCover(string path, VideoTools.PreparedCover prepared, long generation)
    {
        CancellationToken token;
        lock (_guard)
        {
            if (_clearing || generation != _generation) return;
            token = _cacheCancel.Token;
        }
        try
        {
            EnsureCacheDirectory(_videoDirectory);
            if (await prepared.SaveAsync(path, Commit, token).ConfigureAwait(false)) TrimAfterCoverSave();
        }
        catch (Exception ex) when (ReadFailure(ex) || ex is OperationCanceledException) { }

        bool Commit(Action replace)
        {
            lock (_guard)
            {
                if (_clearing || generation != _generation) return false;
                replace();
                return true;
            }
        }
    }

    private void TrimAfterCoverSave()
    {
        if (Interlocked.Increment(ref _savedVideoCovers) % 32 != 0 || !_clearGate.Wait(0)) return;
        try { TrimVideoCache(); }
        finally { _clearGate.Release(); }
    }

    private async Task<BitmapSource?> ReadVisualAsync(FileItem file, CancellationToken token)
    {
        if (Raster.Contains(file.Extension))
        {
            var started = PerformanceTrace.Start();
            // Read dimensions before requesting a bounded decoded frame.
            try
            {
                using var input = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var (width, height) = ReadRasterSize(input, file.Extension, token);
                if (width <= 0 || height <= 0 || (long)width * height > 40_000_000) return null;
                input.Position = 0;
                token.ThrowIfCancellationRequested();
                if (!file.IsPrivate && file.Size > 1024 * 1024 && TryShell(file.FullPath, thumbnail: true) is { } largeImage) return largeImage;
                return width * 180L >= height * 240L
                    ? Load(input, width: Math.Min(width, 240))
                    : Load(input, height: Math.Min(height, 180));
            }
            catch (Exception ex) when (ReadFailure(ex)) { }
            finally { PerformanceTrace.End("thumbnail-wpf-decode", started); }
        }
        token.ThrowIfCancellationRequested();
        if (!file.IsPrivate && TryShell(file.FullPath, thumbnail: true) is { } thumbnail) return thumbnail;
        token.ThrowIfCancellationRequested();
        if (file.IsPrivate && file.Kind == "audio" && _videoTools is VideoTools audioTools &&
            await audioTools.ReadAudioCoverAsync(file, token).ConfigureAwait(false) is { Length: > 0 } cover)
        {
            using var input = new MemoryStream(cover, writable: false);
            return Load(input);
        }
        if (file.Kind == "image" && _videoTools is VideoTools tools)
        {
            var started = PerformanceTrace.Start();
            try
            {
                if (await tools.ReadImageThumbnailAsync(file, token).ConfigureAwait(false) is { Length: > 0 } bytes)
                {
                    using var input = new MemoryStream(bytes, writable: false);
                    return Load(input);
                }
            }
            finally { PerformanceTrace.End("thumbnail-ffmpeg-decode", started); }
        }
        return null;
    }

    private static (int Width, int Height) ReadRasterSize(Stream input, string extension, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[24];
        switch (extension.ToLowerInvariant())
        {
            case ".png":
                input.ReadExactly(header);
                if (header[0] != 0x89 || !header[1..8].SequenceEqual("PNG\r\n\u001a\n"u8) ||
                    !header[12..16].SequenceEqual("IHDR"u8)) break;
                return (BinaryPrimitives.ReadInt32BigEndian(header[16..]), BinaryPrimitives.ReadInt32BigEndian(header[20..]));
            case ".jpg":
            case ".jpeg":
                if (input.ReadByte() != 0xff || input.ReadByte() != 0xd8) break;
                for (int scan = 0; scan < 1024 && input.Position < input.Length; scan++)
                {
                    token.ThrowIfCancellationRequested();
                    if (input.ReadByte() != 0xff) break;
                    int marker;
                    do marker = input.ReadByte(); while (marker == 0xff);
                    if (marker <= 0 || marker is 0xda or 0xd9) break;
                    if (marker == 0x01) continue;
                    input.ReadExactly(header[..2]);
                    int length = BinaryPrimitives.ReadUInt16BigEndian(header) - 2;
                    if (length < 0 || length > input.Length - input.Position) break;
                    if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc) && length >= 6)
                    {
                        input.ReadExactly(header[..5]);
                        return (BinaryPrimitives.ReadUInt16BigEndian(header[3..]), BinaryPrimitives.ReadUInt16BigEndian(header[1..]));
                    }
                    input.Position += length;
                }
                break;
        }
        input.Position = 0;
        var frame = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand).Frames[0];
        return (frame.PixelWidth, frame.PixelHeight);
    }

    private static BitmapSource? TryShell(string source, bool thumbnail, bool cacheOnly = false)
    {
        var started = PerformanceTrace.Start();
        try { return ShellThumbnail.Read(source, thumbnail, cacheOnly); }
        catch (Exception ex) when (ReadFailure(ex)) { return null; }
        finally { PerformanceTrace.End(cacheOnly ? "thumbnail-shell-cached" : thumbnail ? "thumbnail-shell-decode" : "thumbnail-shell-icon", started); }
    }

    private static bool ReadFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or
        NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException or
        System.Runtime.InteropServices.COMException;

    private BitmapSource? TryLoad(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            SafePath.EnsureNoReparsePoints(path);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (input.Length > 4 * 1024 * 1024) return null;
            var result = Load(input);
            _videoDiskCache.RecordCoverHit(path);
            return result;
        }
        catch (Exception ex) when (ReadFailure(ex)) { return null; }
    }

    private static BitmapSource Load(Stream input, int? width = null, int? height = null)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (width is { } value) bitmap.DecodePixelWidth = value;
        if (height is { } vertical) bitmap.DecodePixelHeight = vertical;
        bitmap.StreamSource = input;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void EnsureCacheDirectory(string directory)
    {
        SafePath.EnsureNoReparsePoints(Path.GetDirectoryName(_directory)!);
        Directory.CreateDirectory(_directory);
        SafePath.EnsureNoReparsePoints(_directory);
        if (directory == _directory) return;
        Directory.CreateDirectory(directory);
        SafePath.EnsureNoReparsePoints(directory);
    }

    private void QueueSave(string path, BitmapSource bitmap, long generation) => QueueSave(() =>
    {
        Save(path, bitmap, generation);
        return Task.CompletedTask;
    });

    private void QueueSave(Func<Task> save)
    {
        if (Interlocked.Increment(ref _queuedSaves) > SaveQueueLimit)
        {
            Interlocked.Decrement(ref _queuedSaves);
            return;
        }
        _ = Task.Run(async () =>
        {
            await _saveSlots.WaitAsync().ConfigureAwait(false);
            try { await save().ConfigureAwait(false); }
            finally
            {
                _saveSlots.Release();
                Interlocked.Decrement(ref _queuedSaves);
            }
        });
    }

    private void Save(string path, BitmapSource bitmap, long generation)
    {
        var started = PerformanceTrace.Start();
        string? temporary = null;
        try
        {
            lock (_guard)
                if (_clearing || generation != _generation) return;
            EnsureCacheDirectory(_directory);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            temporary = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                encoder.Save(output);
            lock (_guard)
            {
                if (_clearing || generation != _generation) return;
                if (File.Exists(path)) SafePath.EnsureNoReparsePoints(path);
                File.Move(temporary, path, overwrite: true);
            }
            temporary = null;
            // Periodic trim avoids a directory sort on every saved thumbnail. A burst can exceed
            // the byte/count limits until the next trim; changing limits schedules an immediate trim.
            if ((Interlocked.Increment(ref _savedImages) - 1) % 256 == 0 && _clearGate.Wait(0))
            {
                try
                {
                    var trimming = PerformanceTrace.Start();
                    try { Trim(_directory, "*.png", ImageCacheMegabytes, 15_000); }
                    finally { PerformanceTrace.End("thumbnail-image-trim", trimming); }
                }
                finally { _clearGate.Release(); }
            }
        }
        catch (Exception ex) when (ReadFailure(ex)) { }
        finally
        {
            PerformanceTrace.End("thumbnail-image-save", started);
            if (temporary is not null)
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private void TrimVideoCache() => _videoDiskCache.TrimIfNeeded();

    private static void Trim(string directory, string pattern, int megabytes, int maxCount)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            SafePath.EnsureNoReparsePoints(directory);
            long bytes = 0;
            int count = 0;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles(pattern)
                .Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint)).OrderByDescending(f => f.LastWriteTimeUtc))
            {
                bytes += file.Length;
                if (++count > maxCount || bytes > megabytes * 1024L * 1024)
                    try { file.Delete(); } catch (IOException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Prefer the latest viewport, but serve the oldest live waiter every eighth turn.
    // Overflow applies cancellable backpressure to realized rows; speculative reads return
    // immediately. Only bounded live requests are retained in the actual scheduling queue.
    private sealed class ViewportGate(int capacity, int pendingLimit)
    {
        private readonly object _sync = new();
        private readonly LinkedList<TaskCompletionSource<bool>> _pending = new();
        private int _available = capacity;
        private int _turn;

        public async Task<bool> WaitAsync(bool wait, CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                LinkedListNode<TaskCompletionSource<bool>>? node = null;
                lock (_sync)
                {
                    if (_available > 0) { _available--; return true; }
                    if (!wait) return false;
                    if (_pending.Count < pendingLimit)
                        node = _pending.AddLast(new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
                }
                if (node is null)
                {
                    await Task.Delay(25, token).ConfigureAwait(false);
                    continue;
                }
                try
                {
                    await node.Value.Task.WaitAsync(token).ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    // Release may already have transferred a permit at the same instant.
                    // In that case return it, otherwise just unlink the cancelled waiter.
                    bool transferred;
                    lock (_sync)
                    {
                        transferred = node.List is null;
                        if (!transferred) _pending.Remove(node);
                    }
                    if (transferred) Release();
                    throw;
                }
            }
        }

        public void Release()
        {
            lock (_sync)
            {
                if (_pending.Count == 0) { _available++; return; }
                var node = ++_turn % 8 == 0 ? _pending.First! : _pending.Last!;
                _pending.Remove(node);
                node.Value.TrySetResult(true);
            }
        }
    }
}
