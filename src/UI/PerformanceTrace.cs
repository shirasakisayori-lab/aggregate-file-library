using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace FileLibrary.UI;

internal static class PerformanceTrace
{
    private const int Limit = 25_000;
    private static readonly string? Output = Environment.GetEnvironmentVariable("FILE_LIBRARY_PERF_LOG");
    private static readonly ConcurrentQueue<Sample> Samples = new();
    private static readonly long Origin = Stopwatch.GetTimestamp();
    private static int _count;

    static PerformanceTrace()
    {
        if (Enabled) AppDomain.CurrentDomain.ProcessExit += (_, _) => Save();
    }

    internal static bool Enabled => !string.IsNullOrWhiteSpace(Output);
    internal static long Start() => Enabled ? Stopwatch.GetTimestamp() : 0;

    internal static void End(string phase, long start, int? count = null)
    {
        if (start == 0 || Interlocked.Increment(ref _count) > Limit) return;
        var now = Stopwatch.GetTimestamp();
        Samples.Enqueue(new(phase, Stopwatch.GetElapsedTime(start, now).TotalMilliseconds,
            Stopwatch.GetElapsedTime(Origin, now).TotalMilliseconds, count));
    }

    private static void Save()
    {
        try
        {
            using var writer = new StreamWriter(Output!, append: true);
            foreach (var sample in Samples) writer.WriteLine(JsonSerializer.Serialize(sample));
            if (_count > Limit)
                writer.WriteLine(JsonSerializer.Serialize(new Sample("trace-overflow", 0, 0, _count - Limit)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"Performance trace: {ex.Message}");
        }
    }

    private sealed record Sample(string phase, double ms, double atMs, int? count);
}
