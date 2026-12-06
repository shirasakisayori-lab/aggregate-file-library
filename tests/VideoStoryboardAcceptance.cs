using System.Diagnostics;
using System.Security.Cryptography;
using FileLibrary.Core;

static class VideoStoryboardAcceptance
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "storyboard-acceptance");
        Directory.CreateDirectory(area);
        var bin = Environment.GetEnvironmentVariable("FILE_LIBRARY_FFMPEG_DIR");
        if (string.IsNullOrWhiteSpace(bin))
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, "runtimes", "native", "ffmpeg-9.0.2-gyan-win-x64", "ffmpeg-9.0.2-essentials_build", "bin");
                if (File.Exists(Path.Combine(candidate, "ffmpeg.exe"))) { bin = candidate; break; }
            }
        if (bin is null) throw new FileNotFoundException("Set FILE_LIBRARY_FFMPEG_DIR to the pinned FFmpeg bin directory.");
        var ffmpeg = Path.Combine(bin, "ffmpeg.exe");
        var cache = Path.Combine(area, "cache");
        using var tools = new VideoTools(new(Path.Combine(bin, "ffprobe.exe"), ffmpeg, StoryboardCacheDirectory: cache));
        foreach (var duration in new[] { .2, 8d, 12d, 16d, 310d })
        {
            var path = Path.Combine(area, "synthetic-" + duration.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".mkv");
            await Process(ffmpeg, ["-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=5", "-t", duration.ToString(System.Globalization.CultureInfo.InvariantCulture), "-c:v", "mpeg4", "-q:v", "4", path]);
            var before = SHA256.HashData(await File.ReadAllBytesAsync(path));
            var info = new FileInfo(path);
            var file = new FileItem(1, info.Name, path, info.Name, ".mkv", "video", info.Length, info.LastWriteTimeUtc, "s", "s", "n", "n", "Online", "", "", "", "");
            // Missing metadata exercises the initial probe, which must determine actual duration.
            var jpeg = await tools.CreateStoryboardSheetAsync(file);
            check(jpeg is not null, "storyboard generated for synthetic duration " + duration);
            if (jpeg is null) continue;
            check(jpeg.Length < 150000 && 23 + ((jpeg.Length + 2) / 3) * 4 <= 200000, "JPEG and data URL limits " + duration);
            var sheet = Path.Combine(area, "sheet-" + duration.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".jpg");
            await File.WriteAllBytesAsync(sheet, jpeg);
            var dimensions = await Process(Path.Combine(bin, "ffprobe.exe"), ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0", sheet]);
            check(dimensions.Trim() == (duration <= 12 ? "480,270" : "720,270"), "4/6 frame dimensions " + duration);
            var again = await tools.CreateStoryboardSheetAsync(file);
            check(again is not null && jpeg.SequenceEqual(again), "cache stable " + duration);
            var after = SHA256.HashData(await File.ReadAllBytesAsync(path));
            check(before.SequenceEqual(after), "original media unchanged " + duration);
            check(await tools.CreateStoryboardSheetAsync(file with { Size = file.Size + 1 }) is null, "stale identity rejected " + duration);
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            bool cancelled = false;
            try { await tools.CreateStoryboardSheetAsync(file, cancel.Token); } catch (OperationCanceledException) { cancelled = true; }
            check(cancelled, "storyboard pre-cancellation propagates " + duration);
            var metadata = (await tools.ProbeAsync(path)).Metadata!;
            using var noCache = new VideoTools(new(Path.Combine(bin, "ffprobe.exe"), ffmpeg));
            var unknown = await noCache.CreateStoryboardSheetAsync(file with { Video = metadata with { DurationSeconds = null } });
            check(unknown is not null, "unknown duration safely samples at zero " + duration);
        }
        var corrupt = Path.Combine(area, "corrupt.mp4");
        await File.WriteAllTextAsync(corrupt, "synthetic invalid video");
        var corruptInfo = new FileInfo(corrupt);
        var invalid = new FileItem(99, corruptInfo.Name, corrupt, corruptInfo.Name, ".mp4", "video", corruptInfo.Length, corruptInfo.LastWriteTimeUtc, "s", "s", "n", "n", "Online", "", "", "", "");
        check(await tools.CreateStoryboardSheetAsync(invalid) is null, "invalid media safely returns null for cover fallback");
        check(Directory.GetFiles(cache, "*.jpg").Length == 5, "one cache per source fingerprint");
        var black = Path.Combine(area, "black-eight-seconds.mkv");
        await Process(ffmpeg, ["-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", "color=black:size=320x180:rate=5:duration=8", "-c:v", "mpeg4", black]);
        var blackInfo = new FileInfo(black);
        var blackItem = invalid with { FullPath = black, Size = blackInfo.Length, ModifiedUtc = blackInfo.LastWriteTimeUtc };
        check(await tools.CreateStoryboardSheetAsync(blackItem) is not null, "black frames retry once and remain valid storyboard evidence");
        var shortPath = Path.Combine(area, "black-intro-5.2-seconds.mkv");
        await Process(ffmpeg, ["-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", "color=white:size=320x180:rate=10:duration=5.2", "-vf", "drawbox=color=black:t=fill:enable='lt(t,1.5)'", "-c:v", "mpeg4", shortPath]);
        var shortInfo = new FileInfo(shortPath);
        var shortItem = invalid with { FullPath = shortPath, Size = shortInfo.Length, ModifiedUtc = shortInfo.LastWriteTimeUtc };
        var shortJpeg = await tools.CreateStoryboardSheetAsync(shortItem);
        check(shortJpeg is not null, "short black intro retry generates storyboard");
        if (shortJpeg is not null)
        {
            var sheetPath = Path.Combine(area, "short-ordered.jpg");
            await File.WriteAllBytesAsync(sheetPath, shortJpeg);
            var raw = await Decode(ffmpeg, sheetPath);
            check(raw.Length == 480 * 270 * 3, "short storyboard raw dimensions");
            if (raw.Length == 480 * 270 * 3)
                for (var cell = 0; cell < 4; cell++)
                    check(TimestampSecondsDigit(raw, cell) == cell + 1, "actual timestamp order after low-light retry cell " + cell);
        }
        using var noCacheTools = new VideoTools(new(Path.Combine(bin, "ffprobe.exe"), ffmpeg));
        using var inFlight = new CancellationTokenSource(TimeSpan.FromMilliseconds(10));
        var observedCancellation = false;
        try { await noCacheTools.CreateStoryboardSheetAsync(blackItem, inFlight.Token); }
        catch (OperationCanceledException) { observedCancellation = true; }
        check(observedCancellation, "in-flight probe or extraction cancellation propagates");
        using var missingTools = new VideoTools(new(Path.Combine(area, "absent.exe"), Path.Combine(area, "absent.exe")));
        check(await missingTools.CreateStoryboardSheetAsync(blackItem) is null, "missing tool returns null for cover fallback");
        if (OperatingSystem.IsWindows())
        {
            var priorIdentity = SafePath.FileIdentity(black);
            var cachedCount = Directory.GetFiles(cache, "*.jpg").Length;
            var replacement = Path.Combine(area, "black-replacement.mkv");
            await File.WriteAllBytesAsync(replacement, await File.ReadAllBytesAsync(black));
            File.SetLastWriteTimeUtc(replacement, blackInfo.LastWriteTimeUtc);
            File.Move(replacement, black, overwrite: true);
            check(SafePath.FileIdentity(black) != priorIdentity, "synthetic same-path replacement changes file identity");
            check(await tools.CreateStoryboardSheetAsync(blackItem) is not null, "same size and timestamp replacement regenerated");
            check(Directory.GetFiles(cache, "*.jpg").Length == cachedCount + 1, "cache fingerprint includes file identity");
        }
    }

    static int TimestampSecondsDigit(byte[] pixels, int cell)
    {
        string[] digits = ["111101101101111", "010110010010111", "111001111100111", "111001111001111", "101101111001001", "111100111001111", "111100111101111", "111001001001001", "111101111101111", "111101111001111"];
        var left = cell % 2 * 240 + 5 + 7 * 8;
        var top = cell / 2 * 135 + 119;
        var observed = new char[15];
        for (var y = 0; y < 5; y++) for (var x = 0; x < 3; x++)
        {
            var offset = ((top + y * 2) * 480 + left + x * 2) * 3;
            observed[y * 3 + x] = (pixels[offset] + pixels[offset + 1] + pixels[offset + 2]) / 3 > 128 ? '1' : '0';
        }
        return Array.IndexOf(digits, new string(observed));
    }

    static async Task<byte[]> Decode(string ffmpeg, string path)
    {
        using var process = new System.Diagnostics.Process { StartInfo = new(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
        foreach (var arg in new[] { "-v", "error", "-nostdin", "-i", path, "-frames:v", "1", "-pix_fmt", "bgr24", "-f", "rawvideo", "pipe:1" }) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        using var output = new MemoryStream();
        var reading = process.StandardOutput.BaseStream.CopyToAsync(output);
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await Task.WhenAll(reading, process.WaitForExitAsync(timeout.Token)); }
        catch { if (!process.HasExited) process.Kill(true); await process.WaitForExitAsync(); throw; }
        var detail = await errors;
        if (process.ExitCode != 0) throw new IOException("Synthetic storyboard decode failed: " + detail);
        return output.ToArray();
    }

    static async Task<string> Process(string executable, string[] arguments)
    {
        using var process = new System.Diagnostics.Process { StartInfo = new(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
        foreach (var arg in arguments) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { if (!process.HasExited) process.Kill(true); await process.WaitForExitAsync(); throw; }
        var detail = await errors;
        var result = await output;
        if (process.ExitCode != 0) throw new IOException("Synthetic storyboard tool failed: " + process.ExitCode + " " + detail);
        return result;
    }
}
