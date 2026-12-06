using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using FileLibrary.Core;

static class VideoCacheAcceptance
{
    const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static async Task StoryboardsUseTheirOwnBudget(VideoDiskCache manager, string covers, string sheets, Action<bool, string> check)
    {
        var keep = Path.Combine(covers, Hash(800) + ".bmp");
        await File.WriteAllBytesAsync(keep, new byte[16]);
        File.SetLastWriteTimeUtc(keep, DateTime.UtcNow.AddHours(-6));
        var sheetsBySize = new List<string>();
        for (int i = 0; i < 40; i++)
        {
            var path = Path.Combine(sheets, Hash(900 + i) + ".jpg");
            await File.WriteAllBytesAsync(path, new byte[128 * 1024]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-55 + i));
            sheetsBySize.Add(path);
        }
        manager.SetLimitAndTrim(16);
        check(sheetsBySize.Take(8).All(path => !File.Exists(path)) &&
            sheetsBySize.Where(File.Exists).Sum(path => new FileInfo(path).Length) == 4 * 1024 * 1024,
            "the oldest storyboards leave first when their quarter-byte budget fills");
        check(File.Exists(keep), "storyboard byte cap retains older covers");
        await manager.ClearAsync();

        await File.WriteAllBytesAsync(keep, new byte[16]);
        File.SetLastWriteTimeUtc(keep, DateTime.UtcNow.AddHours(-6));
        byte[] bytes = [0xff, 0xd8, 1, 2, 3, 4, 0xff, 0xd9];
        for (int i = 0; i < 513; i++)
        {
            var path = Path.Combine(sheets, Hash(1200 + i) + ".jpg");
            await File.WriteAllBytesAsync(path, bytes);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-4000 + i));
        }
        string hit = Path.Combine(sheets, Hash(1200) + ".jpg");
        string miss = Path.Combine(sheets, Hash(1201) + ".jpg");
        check((await Read(manager, Hash(1200)))?.SequenceEqual(bytes) == true, "the oldest cached storyboard can be read");
        check(File.GetLastWriteTimeUtc(hit) > File.GetLastWriteTimeUtc(miss), "a storyboard hit refreshes its old modification time");
        manager.SetLimitAndTrim(64);
        check(File.Exists(hit) && !File.Exists(miss) && Directory.GetFiles(sheets, "*.jpg").Count(path =>
            Path.GetFileNameWithoutExtension(path).Length == 64) == 512, "the count quota keeps the recently hit storyboard");
        manager.SetLimitAndTrim(16);
        check(File.Exists(keep), "a full storyboard count at the minimum combined cap leaves a cover slot");
        await manager.ClearAsync();
    }
    static string Hash(int value) => value.ToString("x64");

    public static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "review-video-cache");
        var covers = Path.Combine(area, "thumbnails", "video");
        var sheets = Path.Combine(area, "thumbnails", "video-ai");
        Directory.CreateDirectory(covers);
        Directory.CreateDirectory(sheets);
        var manager = new VideoDiskCache(area);
        var unknown = Path.Combine(sheets, "user-note.jpg");
        var wrongExtension = Path.Combine(covers, Hash(999) + ".png");
        var nested = Path.Combine(sheets, "nested", Hash(998) + ".jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(nested)!);
        foreach (var path in new[] { unknown, wrongExtension, nested }) await File.WriteAllTextAsync(path, "unowned fixture");

        var owned = new List<string>();
        for (var index = 0; index < 320; index++)
        {
            var path = Path.Combine(covers, Hash(index) + ".bmp");
            await File.WriteAllBytesAsync(path, new byte[32]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-400 + index));
            owned.Add(path);
        }
        manager.SetLimitAndTrim(256);
        check(owned.All(File.Exists), "256 MiB keeps more than 300 covers when their byte usage fits");
        check(new[] { unknown, wrongExtension, nested }.All(File.Exists), "quota preserves unknown names, extensions and nested files");
        await manager.ClearAsync();
        check(owned.All(path => !File.Exists(path)), "clear removes owned covers and storyboards together");
        check(new[] { unknown, wrongExtension, nested }.All(File.Exists), "clear preserves files outside owned namespace");

        owned.Clear();
        for (var index = 0; index < 20; index++)
        {
            var path = Path.Combine(covers, Hash(index + 400) + ".bmp");
            using (var stream = File.Create(path)) stream.SetLength(1024 * 1024);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-30 + index));
            owned.Add(path);
        }
        manager.SetLimitAndTrim(int.MinValue);
        check(owned.Where(File.Exists).Sum(path => new FileInfo(path).Length) == 16L * 1024 * 1024, "minimum quota clamps to 16 MiB");
        check(owned.Take(4).All(path => !File.Exists(path)), "byte quota evicts oldest entries");
        manager.SetLimitAndTrim(int.MaxValue);
        check((int)typeof(VideoDiskCache).GetField("megabytes", PrivateInstance)!.GetValue(manager)! == 1024, "maximum configured quota clamps to 1024MB without allocating a GB fixture");
        await manager.ClearAsync();

        await StoryboardsUseTheirOwnBudget(manager, covers, sheets, check);

        // The reflection seam fixes the generation captured by work before Clear, without scheduling sleeps.
        var epoch = Generation(manager);
        await manager.ClearAsync();
        check(Generation(manager) > epoch, "clear advances cache generation");
        byte[] payload = [0xff, 0xd8, 1, 2, 3, 4, 0xff, 0xd9];
        await Write(manager, Hash(700), payload, epoch);
        check(!File.Exists(Path.Combine(sheets, Hash(700) + ".jpg")), "writer from earlier generation cannot repopulate cleared cache");
        await Write(manager, Hash(701), payload, Generation(manager));
        check((await Read(manager, Hash(701)))?.SequenceEqual(payload) == true, "new generation writes and reads storyboard cache");
        await File.WriteAllBytesAsync(Path.Combine(sheets, Hash(702) + ".jpg"), new byte[150000]);
        check(await Read(manager, Hash(702)) is null, "oversized cached storyboard is rejected at 150000 bytes");
        await File.WriteAllBytesAsync(Path.Combine(sheets, Hash(703) + ".jpg"), new byte[4]);
        check(await Read(manager, Hash(703)) is null, "truncated cached storyboard is rejected");

        var target = Path.Combine(area, "symlink-target.jpg");
        var link = Path.Combine(sheets, Hash(704) + ".jpg");
        await File.WriteAllBytesAsync(target, payload);
        var linked = false;
        try { File.CreateSymbolicLink(link, target); linked = true; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        { Console.WriteLine("SKIP video-cache reparse fixture: " + ex.GetType().Name + ": " + ex.Message); }
        if (linked)
        {
            check(await Read(manager, Hash(704)) is null, "reparse storyboard is never read");
            manager.SetLimitAndTrim(16);
            await manager.ClearAsync();
            check(File.Exists(link) && File.Exists(target), "trim and clear preserve reparse entry and its target");
            File.Delete(link); // only the self-created link; never recursively traverse it
        }

        using (var tools = new VideoTools(new("absent-ffprobe", "absent-ffmpeg", StoryboardCacheDirectory: sheets)))
        {
            var shared = tools.ConfigureVideoDiskCache(area);
            check(ReferenceEquals(shared, tools.ConfigureVideoDiskCache(area)), "video tools return the same shared cache manager");
            var rejected = false;
            try { tools.ConfigureVideoDiskCache(Path.Combine(area, "other-data")); }
            catch (ArgumentException) { rejected = true; }
            check(rejected, "configured storyboard ownership rejects another data directory");
            var cover = Path.Combine(covers, Hash(705) + ".bmp");
            await File.WriteAllBytesAsync(cover, payload);
            await shared.ClearAsync();
            check(!File.Exists(cover), "attached storyboard manager also owns canonical cover directory");
        }
        using (var tools = new VideoTools(new("absent-ffprobe", "absent-ffmpeg", StoryboardCacheDirectory: Path.Combine(area, "foreign-cache"))))
        {
            var rejected = false;
            try { tools.ConfigureVideoDiskCache(area); } catch (ArgumentException) { rejected = true; }
            check(rejected, "foreign storyboard directory cannot attach to application data");
        }
        await PublicStoryboardRace(area, check);
    }

    static long Generation(VideoDiskCache cache) => (long)typeof(VideoDiskCache).GetProperty("Generation", PrivateInstance)!.GetValue(cache)!;
    static Task Write(VideoDiskCache cache, string hash, byte[] bytes, long epoch) => (Task)typeof(VideoDiskCache).GetMethod("WriteStoryboardAsync", PrivateInstance)!.Invoke(cache, [hash, bytes, epoch, CancellationToken.None])!;
    static Task<byte[]?> Read(VideoDiskCache cache, string hash) => (Task<byte[]?>)typeof(VideoDiskCache).GetMethod("ReadStoryboardAsync", PrivateInstance)!.Invoke(cache, [hash, CancellationToken.None])!;

    static async Task PublicStoryboardRace(string area, Action<bool, string> check)
    {
        var bin = Environment.GetEnvironmentVariable("FILE_LIBRARY_FFMPEG_DIR");
        if (string.IsNullOrWhiteSpace(bin))
            for (var parent = new DirectoryInfo(AppContext.BaseDirectory); parent is not null; parent = parent.Parent)
            {
                var candidate = Path.Combine(parent.FullName, "runtimes", "native", "ffmpeg-9.0.2-gyan-win-x64", "ffmpeg-9.0.2-essentials_build", "bin");
                if (File.Exists(Path.Combine(candidate, "ffmpeg.exe"))) { bin = candidate; break; }
            }
        if (string.IsNullOrWhiteSpace(bin)) throw new FileNotFoundException("Set FILE_LIBRARY_FFMPEG_DIR for video cache public lifecycle regression.");
        var ffmpeg = Path.Combine(bin, "ffmpeg.exe");
        var path = Path.Combine(area, "cache-race-synthetic.mkv");
        using (var process = new Process { StartInfo = new(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true } })
        {
            foreach (var argument in new[] { "-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=5", "-t", "2", "-c:v", "mpeg4", path }) process.StartInfo.ArgumentList.Add(argument);
            process.Start();
            var errors = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch { if (!process.HasExited) process.Kill(true); await process.WaitForExitAsync(); throw; }
            var detail = await errors;
            if (process.ExitCode != 0) throw new IOException("Synthetic cache fixture failed: " + detail);
        }
        var before = SHA256.HashData(await File.ReadAllBytesAsync(path));
        using var tools = new VideoTools(new(Path.Combine(bin, "ffprobe.exe"), ffmpeg, Concurrency: 1));
        var cache = tools.ConfigureVideoDiskCache(Path.Combine(area, "public-lifecycle"));
        var metadata = (await tools.ProbeAsync(path)).Metadata;
        check(metadata is not null, "cache lifecycle synthetic video probes successfully");
        var info = new FileInfo(path);
        var file = new FileItem(1, info.Name, path, info.Name, ".mkv", "video", info.Length, info.LastWriteTimeUtc, "s", "s", "n", "n", "Online", "", "", "", "") { Video = metadata };
        var toolGate = (SemaphoreSlim)typeof(VideoTools).GetField("gate", PrivateInstance)!.GetValue(tools)!;
        await toolGate.WaitAsync();
        Task<byte[]?> work;
        try
        {
            work = tools.CreateStoryboardSheetAsync(file);
            check(!work.IsCompleted, "old storyboard is deterministically blocked before extraction");
            await cache.ClearAsync();
        }
        finally { toolGate.Release(); }
        var jpeg = await work;
        check(jpeg is { Length: > 4 and < 150000 } && jpeg[0] == 0xff && jpeg[1] == 0xd8 && jpeg[^2] == 0xff && jpeg[^1] == 0xd9, "pre-clear storyboard work still returns bounded JPEG evidence");
        var directory = Path.Combine(area, "public-lifecycle", "thumbnails", "video-ai");
        check(!Directory.Exists(directory) || Directory.GetFiles(directory).Length == 0, "pre-clear public storyboard does not repopulate disk cache");
        var again = await tools.CreateStoryboardSheetAsync(file);
        check(again is not null && Directory.GetFiles(directory, "*.jpg").Length == 1, "new public storyboard generation populates canonical cache");
        var after = SHA256.HashData(await File.ReadAllBytesAsync(path));
        check(before.SequenceEqual(after), "cache lifecycle leaves synthetic original unchanged");
        await cache.ClearAsync();
        check(Directory.GetFiles(directory, "*.jpg").Length == 0, "public lifecycle cache clears after regeneration");
    }
}
