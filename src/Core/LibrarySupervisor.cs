namespace FileLibrary.Core;

/// <summary>Bounded event reconciliation; watchers are hints, successful scans own index state.</summary>
public sealed class LibrarySupervisor : IDisposable
{
    private readonly LibraryStore store;
    private readonly CancellationTokenSource stop=new();
    private readonly Dictionary<string,FileSystemWatcher> watchers=new();
    private readonly Dictionary<string,(DateTime Due, bool FullScan, DateTime FirstQueuedUtc)> pending=new();
    private readonly Dictionary<string, DateTime> watcherErrors = new();
    private readonly object gate=new();
    private readonly Task loop;
    private DateTime nextReconcile=DateTime.UtcNow;
    private DateTime nextAudioCheck=DateTime.UtcNow;
    public event Action<ScanReport>? Scanned;
    public event Action? AudioInboxChanged;
    public LibrarySupervisor(LibraryStore store)
    {
        this.store=store;loop=Task.Run(Run);
    }
    private void Queue(string id, bool debounce = true, bool fullScan = true, bool watcherError = false)
    {
        lock (gate)
        {
            var now = DateTime.UtcNow;
            if (watcherError)
            {
                if (watcherErrors.TryGetValue(id, out var previousError) && now < previousError.AddSeconds(10))
                    return;
                watcherErrors[id] = now;
            }
            var due = now.AddSeconds(2);
            if (pending.TryGetValue(id, out var previous))
            {
                var deadline = previous.FirstQueuedUtc.AddSeconds(15);
                if (due > deadline) due = deadline;
                pending[id] = (debounce ? due : previous.Due, fullScan || previous.FullScan, previous.FirstQueuedUtc);
            }
            else pending.Add(id, (due, fullScan, now));
        }
    }
    private void QueuePath(string sourceId, FileSystemEventArgs change)
    {
        // A rename crossing the boundary must reconcile the visible side.
        if (store.IsIndexPathExcluded(change.FullPath) &&
            (change is not RenamedEventArgs moved || store.IsIndexPathExcluded(moved.OldFullPath))) return;
        Queue(sourceId);
    }

    public void RequestScan(string sourceId) => Queue(sourceId);
    private bool RemoveWatcher(string id)
    {
        if (!watchers.Remove(id, out var watcher)) return false;
        watcher.Dispose();
        return true;
    }

    private async Task Run()
    {
        try
        {
            bool starting = true;
            while(!stop.IsCancellationRequested)
            {
                var sources = store.GetSourcesForSupervisor().Where(source => !store.IsIndexPathExcluded(source.RootPath)).ToArray();
                var ids = sources.Select(source => source.Id).ToHashSet();
                foreach(var id in watchers.Keys.Where(id=>!ids.Contains(id)).ToArray()) RemoveWatcher(id);
                foreach(var source in sources)
                {
                    try
                    {
                        var attributes = File.GetAttributes(source.RootPath);
                        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                        {
                            if (RemoveWatcher(source.Id) || source.Status != "Inaccessible") Queue(source.Id, debounce: false);
                            continue;
                        }
                        if(watchers.TryGetValue(source.Id,out var old))
                        {
                            if(old.IncludeSubdirectories==source.Recursive&&string.Equals(old.Path,source.RootPath,StringComparison.OrdinalIgnoreCase))
                            {
                                if (source.Status is "Offline" or "Inaccessible") Queue(source.Id, debounce: false);
                                continue;
                            }
                            RemoveWatcher(source.Id);
                            Queue(source.Id);
                        }
                        var watcher=new FileSystemWatcher(source.RootPath){IncludeSubdirectories=source.Recursive,NotifyFilter=NotifyFilters.FileName|NotifyFilters.DirectoryName|NotifyFilters.LastWrite|NotifyFilters.Size,InternalBufferSize=65536};
                        watcher.Created += (_, change) => QueuePath(source.Id, change);
                        watcher.Deleted += (_, change) => QueuePath(source.Id, change);
                        watcher.Changed += (_, change) => QueuePath(source.Id, change);
                        watcher.Renamed += (_, change) => QueuePath(source.Id, change);
                        // Overflow or loss has no trustworthy file path. Reconcile through the pruned scan.
                        watcher.Error += (_, _) => Queue(source.Id, debounce: false, watcherError: true);
                        try { watcher.EnableRaisingEvents=true;watchers.Add(source.Id,watcher); }
                        catch { watcher.Dispose(); throw; }
                        if (source.Status is "Offline" or "Inaccessible") Queue(source.Id, debounce: false);
                    }
                    catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        if (RemoveWatcher(source.Id) || source.Status is "Online" or "Partial")
                            Queue(source.Id, debounce: false);
                    }
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        RemoveWatcher(source.Id);
                        Queue(source.Id, debounce: false);
                    }
                }
                if(DateTime.UtcNow>=nextReconcile)
                {
                    foreach (var source in sources) Queue(source.Id, debounce: false, fullScan: !starting);
                    starting = false;
                    nextReconcile = DateTime.UtcNow.AddMinutes(5);
                }
                KeyValuePair<string, (DateTime Due, bool FullScan, DateTime FirstQueuedUtc)>[] due;
                lock (gate)
                {
                    foreach (var removed in pending.Keys.Where(id => !ids.Contains(id)).ToArray()) pending.Remove(removed);
                    foreach (var removed in watcherErrors.Keys.Where(id => !ids.Contains(id)).ToArray()) watcherErrors.Remove(removed);
                    due = pending.Where(p => p.Value.Due <= DateTime.UtcNow).ToArray();
                    foreach (var entry in due) pending.Remove(entry.Key);
                }
                foreach (var entry in due)
                {
                    var id = entry.Key;
                    if(!ids.Contains(id))continue;
                    try
                    {
                        var report = await store.ReconcileSourceAsync(id, stop.Token, entry.Value.FullScan);
                        if (stop.IsCancellationRequested) return;
                        if (report is not null) Scanned?.Invoke(report);
                    }
                    catch(OperationCanceledException)when(stop.IsCancellationRequested){return;}
                    catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or ArgumentException){ /* A source may be removed during reconciliation. */ }
                }
                if (DateTime.UtcNow >= nextAudioCheck)
                {
                    if (await store.CheckPendingAudioAsync(stop.Token)) AudioInboxChanged?.Invoke();
                    nextAudioCheck = DateTime.UtcNow.AddSeconds(2);
                }
                await Task.Delay(500,stop.Token);
            }
        }
        catch(OperationCanceledException)when(stop.IsCancellationRequested){}
        finally
        {
            foreach (var watcher in watchers.Values) watcher.Dispose();
            watchers.Clear();
        }
    }
    public void Dispose()
    {
        stop.Cancel();
        try
        {
            if (!loop.Wait(TimeSpan.FromSeconds(3)))
            {
                _ = loop.ContinueWith(task =>
                {
                    _ = task.Exception;
                    stop.Dispose();
                }, TaskScheduler.Default);
                return;
            }
        }
        catch
        {
            stop.Dispose();
            throw;
        }
        stop.Dispose();
    }
}
