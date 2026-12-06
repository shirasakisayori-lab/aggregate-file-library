namespace FileLibrary.Core;

/// <summary>One quota and generation for application-owned video covers and AI storyboards.</summary>
public sealed class VideoDiskCache
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly string storyboardDirectory;
    private string? coverDirectory;
    private long generation;
    private int megabytes = 64;
    private int storyboardWrites;

    public VideoDiskCache(string dataDirectory) : this(Path.Combine(Path.GetFullPath(dataDirectory), "thumbnails", "video-ai"), true)
        => coverDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "thumbnails", "video");

    internal VideoDiskCache(string storyboardDirectory, bool storyboardOnly)
        => this.storyboardDirectory = Path.GetFullPath(storyboardDirectory);

    internal long Generation => Interlocked.Read(ref generation);

    internal void Attach(string dataDirectory)
    {
        var expected = Path.Combine(Path.GetFullPath(dataDirectory), "thumbnails", "video-ai");
        if (!StringComparer.OrdinalIgnoreCase.Equals(expected, storyboardDirectory)) throw new ArgumentException("视频缓存不属于此资料目录。");
        gate.Wait();
        try { coverDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "thumbnails", "video"); }
        finally { gate.Release(); }
    }

    public void SetLimit(int limit) => Volatile.Write(ref megabytes, Math.Clamp(limit, 16, 1024));

    public void SetLimitAndTrim(int limit)
    {
        gate.Wait();
        try { SetLimit(limit); TrimCore(); }
        finally { gate.Release(); }
    }

    public void TrimIfNeeded()
    {
        gate.Wait();
        try { TrimCore(); }
        finally { gate.Release(); }
    }

    public async Task ClearAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Interlocked.Increment(ref generation);
            storyboardWrites = 0;
            foreach (var file in Files()) TryDelete(file);
        }
        finally { gate.Release(); }
    }

    internal async Task<byte[]?> ReadStoryboardAsync(string hash, CancellationToken token)
    {
        var path = Path.Combine(storyboardDirectory, hash + ".jpg");
        byte[] bytes;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path)) return null;
            SafePath.EnsureNoReparsePoints(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 4 or >= 150000) return null;
            bytes = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        finally { gate.Release(); }

        TouchRecent(path);
        return bytes;
    }

    internal async Task WriteStoryboardAsync(string hash, byte[] bytes, long epoch, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        string? temporary = null;
        try
        {
            if (epoch != Generation) return;
            var ancestor = storyboardDirectory;
            while (!Directory.Exists(ancestor)) ancestor = Path.GetDirectoryName(ancestor) ?? throw new IOException("缓存目录无效。");
            SafePath.EnsureNoReparsePoints(ancestor);
            Directory.CreateDirectory(storyboardDirectory);
            SafePath.EnsureNoReparsePoints(storyboardDirectory);
            var path = Path.Combine(storyboardDirectory, hash + ".jpg");
            if (File.Exists(path)) SafePath.EnsureNoReparsePoints(path);
            temporary = Path.Combine(storyboardDirectory, Guid.NewGuid().ToString("N") + ".tmp");
            await File.WriteAllBytesAsync(temporary, bytes, token).ConfigureAwait(false);
            File.Move(temporary, path, true);
            temporary = null;
            if (++storyboardWrites % 16 == 0) TrimCore();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        finally
        {
            if (temporary is not null)
                try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            gate.Release();
        }
    }

    public void RecordCoverHit(string path)
    {
        if (coverDirectory is not null && StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(path), coverDirectory))
            TouchRecent(path);
    }

    private static void TouchRecent(string path)
    {
        try
        {
            var now = DateTime.UtcNow;
            if (File.GetLastWriteTimeUtc(path) < now - TimeSpan.FromMinutes(10)) File.SetLastWriteTimeUtc(path, now);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private IEnumerable<FileInfo> Files() => Files(coverDirectory, ".bmp").Concat(Files(storyboardDirectory, ".jpg"));

    private static IEnumerable<FileInfo> Files(string? directory, string extension)
    {
        if (directory is null || !Directory.Exists(directory)) yield break;
        FileInfo[] files;
        try
        {
            SafePath.EnsureNoReparsePoints(directory);
            files = new DirectoryInfo(directory).GetFiles("*" + extension, SearchOption.TopDirectoryOnly);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var file in files)
        {
            var stem = Path.GetFileNameWithoutExtension(file.Name);
            if (stem.Length == 64 && stem.All(char.IsAsciiHexDigit) && !file.Attributes.HasFlag(FileAttributes.ReparsePoint)) yield return file;
        }
    }

    private void TrimCore()
    {
        int limit = Volatile.Read(ref megabytes);
        long maxBytes = limit * 1024L * 1024;
        int maxFiles = Math.Clamp(limit * 16, 512, 15_000);
        // Leave a cover slot even when the minimum combined count cap equals the storyboard cap.
        TrimFiles(Files(storyboardDirectory, ".jpg"), maxBytes / 4, Math.Min(512, maxFiles - 1));
        TrimFiles(Files(), maxBytes, maxFiles);
    }

    private static void TrimFiles(IEnumerable<FileInfo> files, long maxBytes, int maxFiles)
    {
        long bytes = 0;
        int count = 0;
        foreach (var file in files.OrderByDescending(file => file.LastWriteTimeUtc))
        {
            try
            {
                bytes += file.Length;
                if (++count > maxFiles || bytes > maxBytes) TryDelete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void TryDelete(FileInfo file)
    {
        try { SafePath.EnsureNoReparsePoints(file.FullName); file.Delete(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
