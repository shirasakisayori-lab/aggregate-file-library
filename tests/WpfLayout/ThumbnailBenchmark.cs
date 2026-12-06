using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using FileLibrary.Core;

internal static class ThumbnailBenchmark
{
    private const BindingFlags Methods = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static int Run(string appRoot, string output)
    {
        Directory.CreateDirectory(output);
        var assembly = Assembly.LoadFrom(Path.Combine(appRoot, "AggregateFileLibrary.dll"));
        var cacheType = assembly.GetType("FileLibrary.UI.ThumbnailCache", true)!;
        var windowType = assembly.GetType("FileLibrary.UI.MainWindow", true)!;
        var traceType = assembly.GetType("FileLibrary.UI.PerformanceTrace", true)!;
        var traceStart = traceType.GetMethod("Start", BindingFlags.Static | BindingFlags.NonPublic)!;
        var traceEnd = traceType.GetMethod("End", BindingFlags.Static | BindingFlags.NonPublic)!;
        var tools = VideoTools.Discover(Path.Combine(appRoot, "tools")) ?? throw new InvalidOperationException("Missing packaged FFmpeg");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var report = new List<object>();
        Exception? error = null;
        app.Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                var fixture = Path.Combine(output, "media");
                using var video = new VideoTools(tools);
                var metadata = (await video.ProbeAsync(Path.Combine(fixture, "sample.mp4"))).Metadata
                    ?? throw new InvalidOperationException("Synthetic video has no metadata");
                var kinds = new[] { (Extension: ".jpg", Kind: "image"), (Extension: ".mp4", Kind: "video"), (Extension: ".mp3", Kind: "audio") };
                FileItem FileFor(string directory, string extension, string kind, int index)
                {
                    Directory.CreateDirectory(directory);
                    var path = Path.Combine(directory, $"{index:D2}-{kind}{extension}");
                    File.Copy(Path.Combine(fixture, "sample" + extension), path);
                    var info = new FileInfo(path);
                    return new(index + 1, info.Name, path, info.Name, extension, kind, info.Length,
                        info.LastWriteTimeUtc, "source", "Synthetic", "node", "", "Online", "", "", "", "",
                        kind == "video" ? metadata : null, "Ready");
                }
                object Cache(string name, IVideoTools instance)
                {
                    var path = Path.Combine(output, name);
                    Directory.CreateDirectory(path);
                    return Activator.CreateInstance(cacheType, path, instance)!;
                }
                async Task<bool> Read(object cache, FileItem item)
                {
                    var task = (Task)cacheType.GetMethod("GetThumbnailForRowAsync", Methods)!
                        .Invoke(cache, new object[] { item, CancellationToken.None })!;
                    await task;
                    var result = task.GetType().GetProperty("Result")!.GetValue(task);
                    return result?.GetType().GetProperty("IsThumbnail")?.GetValue(result) is true;
                }
                async Task Batch(string phase, string kind, int run, object cache, FileItem[] files)
                {
                    var trace = (long)traceStart.Invoke(null, null)!;
                    var clock = Stopwatch.StartNew();
                    double? first = null;
                    var values = await Task.WhenAll(files.Select(async file =>
                    {
                        var real = await Read(cache, file);
                        if (real) first ??= clock.Elapsed.TotalMilliseconds;
                        return real;
                    }));
                    traceEnd.Invoke(null, new object?[] { $"probe-{phase}-{kind}", trace, files.Length });
                    report.Add(new { phase, kind, run, count = files.Length, real = values.Count(v => v), firstMs = first, completeMs = clock.Elapsed.TotalMilliseconds });
                }

                for (int run = 0; run < 5; run++)
                {
                    foreach (var (extension, kind) in kinds)
                    {
                        var area = $"round-{run}-{kind}";
                        var files = Enumerable.Range(0, 8)
                            .Select(index => FileFor(Path.Combine(output, area, "source"), extension, kind, index)).ToArray();
                        using var roundVideo = new VideoTools(tools);
                        var cold = Cache(area, roundVideo);
                        await Batch("cold", kind, run, cold, files);
                        await Batch("memory", kind, run, cold, files);
                        await Task.Delay(350);
                        await Batch("disk-reopen", kind, run, Cache(area, roundVideo), files);
                    }
                }

                foreach (var (extension, kind) in kinds)
                {
                    var file = FileFor(Path.Combine(output, "duplicates", kind), extension, kind, 0);
                    var counter = new CountingTools(video);
                    using var duplicateVideo = new VideoTools(tools);
                    var cache = Cache("duplicate-cache-" + kind, kind == "video" ? counter : duplicateVideo);
                    await Batch("duplicate", kind, 0, cache, Enumerable.Repeat(file, 12).ToArray());
                    if (kind == "video") report.Add(new { phase = "duplicate-cover-calls", calls = counter.Covers });
                }

                var repair = FileFor(Path.Combine(output, "retry-source"), ".mp4", "video", 0);
                var flaky = new CountingTools(video) { FailFirst = true };
                var retry = Cache("retry-cache", flaky);
                bool firstTry = await Read(retry, repair);
                bool immediate = await Read(retry, repair);
                int immediateCalls = flaky.Covers;
                await Task.Delay(1750);
                bool retryTry = await Read(retry, repair);
                report.Add(new { phase = "retry-same-stamp", firstTry, immediate, immediateCalls, retryTry, calls = flaky.Covers });

                for (int run = 0; run < 5; run++)
                {
                    var sourcePath = Path.Combine(output, $"screen-media-{run}");
                    for (int index = 0; index < 18; index++)
                    {
                        var (extension, kind) = kinds[index % kinds.Length];
                        FileFor(sourcePath, extension, kind, index);
                    }
                    using var screenVideo = new VideoTools(tools);
                    using var store = new LibraryStore(Path.Combine(output, $"screen-db-{run}"), screenVideo);
                    var category = store.AddNode("Synthetic");
                    var source = store.AddSource(category.Id, sourcePath);
                    var scan = await store.ScanSourceAsync(source.Id);
                    if (scan.Count != 18) throw new InvalidOperationException($"Expected 18 indexed files, found {scan.Count}");
                    var clock = Stopwatch.StartNew();
                    var window = (Window)Activator.CreateInstance(windowType, store, true)!;
                    try
                    {
                        window.Width = 1380;
                        window.Height = 850;
                        window.WindowStartupLocation = WindowStartupLocation.Manual;
                        window.Left = -20000;
                        window.Top = -20000;
                        window.ShowActivated = false;
                        window.ShowInTaskbar = false;
                        windowType.GetMethod("SetViewMode", Methods)!.Invoke(window, new object[] { "large" });
                        double? render = null;
                        window.ContentRendered += (_, _) => render ??= clock.Elapsed.TotalMilliseconds;
                        var observedRows = (IEnumerable)windowType.GetField("_rows", Methods)!.GetValue(window)!;
                        window.Show();
                        double? first = null;
                        double? bound = null;
                        int real = 0;
                        while (clock.Elapsed < TimeSpan.FromSeconds(4))
                        {
                            var rows = observedRows.Cast<object>().Take(6).ToArray();
                            if (rows.Length == 6) bound ??= clock.Elapsed.TotalMilliseconds;
                            real = rows.Count(row => row.GetType().GetProperty("HasRealThumbnail")!.GetValue(row) is true);
                            if (real > 0) first ??= clock.Elapsed.TotalMilliseconds;
                            if (rows.Length == 6 && real == 6) break;
                            await Task.Delay(10);
                        }
                        report.Add(new { phase = "first-screen", run, renderMs = render, boundMs = bound, firstMs = first,
                            completeMs = real == 6 ? (double?)clock.Elapsed.TotalMilliseconds : null, count = 6, real });
                    }
                    finally { window.Close(); }
                }
            }
            catch (Exception ex) { error = ex; }
            finally
            {
                File.WriteAllText(Path.Combine(output, "BENCHMARK.json"),
                    JsonSerializer.Serialize(new { status = error is null ? "pass" : "fail", error = error?.ToString(), cases = report }, new JsonSerializerOptions { WriteIndented = true }));
                app.Shutdown(error is null ? 0 : 1);
            }
        });
        return app.Run();
    }

    private sealed class CountingTools(IVideoTools inner) : IVideoTools
    {
        private int covers;
        internal bool FailFirst { get; init; }
        internal int Covers => Volatile.Read(ref covers);
        public Task<VideoProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default) =>
            inner.ProbeAsync(path, cancellationToken);

        public async Task<bool> CreateCoverAsync(FileItem file, string destination, double? manualSeconds = null,
            CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref covers);
            await Task.Delay(40, cancellationToken);
            if (FailFirst && call == 1) return false;
            return await inner.CreateCoverAsync(file, destination, manualSeconds, cancellationToken);
        }
    }
}
