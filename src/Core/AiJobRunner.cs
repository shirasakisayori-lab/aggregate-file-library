using System.Runtime.InteropServices;

namespace FileLibrary.Core;

/// <summary>One owner and one file per request. No UI or credentials are persisted.</summary>
public sealed class AiJobRunner : IDisposable
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, AiJobRunner> owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly LibraryStore store;
    private readonly object guard = new();
    private CancellationTokenSource? cancel;
    private Task? running;
    private bool active;
    private bool activePrivacyMode;
    public event Action<AiJobProgress>? ProgressChanged;
    public event Action? StateChanged;
    public bool? ActivePrivacyMode { get { lock (guard) return active ? activePrivacyMode : null; } }
    public string? ActiveJobId { get; private set; }
    public bool IsRunning { get { lock (guard) return active; } }
    public Task Completion { get { lock (guard) return running ?? Task.CompletedTask; } }
    public static int ActiveSleepGuards => SleepGuard.Active;
    internal static bool IsDataRunning(string path) => owners.ContainsKey(Path.GetFullPath(path));

    internal AiJobRunner(LibraryStore store) => this.store = store;

    public Task Start(string id, bool privacyMode, Func<AiServiceOptions, IAiSuggestionService> createService,
        Func<AiTarget, AiServiceOptions, CancellationToken, Task<AiEvidence>> evidence)
    {
        Task result;
        lock (guard)
        {
            if (running is { IsCompleted: false }) throw new InvalidOperationException("已有 AI 队列正在运行，请先暂停。");
            var job = store.GetAiJob(id, privacyMode) ?? throw new ArgumentException("任务不存在或不属于当前空间。");
            var snapshot = store.GetAiJobSnapshot(id, privacyMode);
            if (!owners.TryAdd(store.DataDirectory, this)) throw new InvalidOperationException("此资料库已有 AI 队列正在运行。");
            try
            {
                // Reserve the job in SQLite before starting the worker. A concurrent delete either wins
                // first or finds the Running status and leaves the job available for checkpointing.
                if (!store.SetAiJobStatus(id, "Running")) throw new InvalidOperationException("任务已删除，请刷新任务列表。");
                cancel?.Dispose(); cancel = new(); ActiveJobId = id; activePrivacyMode = privacyMode; active = true;
                var token = cancel.Token;
                running = Task.Run(() => RunAsync(job, snapshot, createService, evidence, token));
                result = running;
            }
            catch
            {
                owners.TryRemove(store.DataDirectory, out _);
                throw;
            }
        }
        PublishState();
        return result;
    }

    public void Pause() { lock (guard) cancel?.Cancel(); }

    private async Task RunAsync(AiJobSummary job, AiJobSnapshot snapshot,
        Func<AiServiceOptions, IAiSuggestionService> createService,
        Func<AiTarget, AiServiceOptions, CancellationToken, Task<AiEvidence>> build, CancellationToken token)
    {
        string? failure = null;
        try
        {
            using var sleep = new SleepGuard();
            var service = createService(snapshot.Options);
            using var disposable = service as IDisposable;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var item = store.GetAiJobItems(job.Id, job.PrivacyMode, "Pending", limit: 1).FirstOrDefault();
                if (item is null) break;
                try
                {
                    store.ValidateAiJobTarget(item, job.PrivacyMode);
                    var evidence = await build(item.Target, snapshot.Options, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var result = await service.SuggestAsync(job.Mode, snapshot.Vocabulary, snapshot.CommonTags, [evidence], token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    store.ValidateAiJobTarget(item, job.PrivacyMode);
                    var suggestion = result.SingleOrDefault() ?? throw new InvalidDataException("服务没有返回本文件的建议。");
                    if (suggestion.ItemIndex != 1) throw new InvalidDataException("单文件响应编号无效。");
                    store.CompleteAiJobItem(item, suggestion, null, job.PrivacyMode);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                { store.CompleteAiJobItem(item, null, ex.Message[..Math.Min(ex.Message.Length, 1000)], job.PrivacyMode); }
                Publish(job, item.Ordinal);
            }
            store.SetAiJobStatus(job.Id, "Completed");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { store.SetAiJobStatus(job.Id, "Paused"); }
        catch (Exception ex) { failure = ex.Message; store.SetAiJobStatus(job.Id, "Paused"); }
        finally
        {
            owners.TryRemove(store.DataDirectory, out _);
            lock (guard) active = false;
            try { Publish(job, error: failure); } finally { PublishState(); }
        }
    }

    internal void PublishState()
    {
        foreach (var handler in StateChanged?.GetInvocationList() ?? [])
            try { ((Action)handler)(); } catch { }
    }

    private void Publish(AiJobSummary job, int? ordinal = null, string? error = null)
    {
        var current = store.GetAiJob(job.Id, job.PrivacyMode);
        if (current is null) return;
        // Subscriber faults must never interrupt checkpointing or leave the sleep guard active.
        foreach (var handler in ProgressChanged?.GetInvocationList() ?? [])
            try { ((Action<AiJobProgress>)handler)(new(current, ordinal, error)); } catch { }
    }

    public void Dispose()
    {
        Pause();
        try { Completion.GetAwaiter().GetResult(); } finally { cancel?.Dispose(); }
    }

    private sealed class SleepGuard : IDisposable
    {
        private readonly ManualResetEventSlim release = new();
        private readonly ManualResetEventSlim ready = new();
        private readonly Thread thread;
        internal static int Active;
        internal SleepGuard()
        {
            thread = new Thread(() =>
            {
                try
                {
                    if (OperatingSystem.IsWindows()) _ = SetThreadExecutionState(0x80000001);
                    Interlocked.Increment(ref Active); ready.Set(); release.Wait();
                }
                finally
                {
                    if (OperatingSystem.IsWindows()) _ = SetThreadExecutionState(0x80000000);
                    Interlocked.Decrement(ref Active); ready.Set();
                }
            }) { IsBackground = true, Name = "AI queue sleep prevention" };
            thread.Start(); ready.Wait();
        }
        public void Dispose() { release.Set(); thread.Join(); release.Dispose(); ready.Dispose(); }
        [DllImport("kernel32.dll")]
        private static extern uint SetThreadExecutionState(uint flags);
    }
}
