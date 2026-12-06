using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using FileLibrary.Core;
using Microsoft.Data.Sqlite;

internal static class IndexExclusionAcceptance
{
    internal static async Task Run(string root)
    {
        var area = Path.Combine(root, "index-exclusions");
        Directory.CreateDirectory(area);
        await Watch(Path.Combine(area, "watch"));
        await Scope(Path.Combine(area, "scope"));
        await RestorePrivacy(Path.Combine(area, "private"));
        await Race(Path.Combine(area, "race"));
        await WatcherMaxDelay(Path.Combine(area, "max-delay"));
    }

    private static async Task WatcherMaxDelay(string area)
    {
        var root = Path.Combine(area, "source");
        var busy = Sample(Path.Combine(root, "busy"), "ongoing.txt");
        var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
        using var store = new LibraryStore(Path.Combine(area, "data"), new Counter());
        var source = store.AddSource(store.AddNode("Continuously changing fixture").Id, root, recursive: true);
        await store.ScanSourceAsync(source.Id);
        using var supervisor = new LibrarySupervisor(store);
        await Task.Delay(3100); // Let the initial watcher reconciliation finish before forcing continuous churn.

        var writer = Task.Run(async () =>
        {
            for (int i = 0; i < 50; i++)
            {
                await File.AppendAllTextAsync(busy, "x");
                await Task.Delay(400);
            }
        });
        var timer = Stopwatch.StartNew();
        var arrived = Sample(other, "arrived.txt");
        try
        {
            bool indexed = Indexed(store, arrived);
            while (!indexed && timer.Elapsed < TimeSpan.FromSeconds(18))
            {
                await Task.Delay(100);
                indexed = Indexed(store, arrived);
            }
            Console.WriteLine($"SUPERVISOR_CONTINUOUS_WRITES indexLatencyMs={timer.Elapsed.TotalMilliseconds:F1}");
            T.True(indexed, "the same source reconciles a sibling addition within 18 seconds of continuous updates");
        }
        finally { await writer; }
    }

    private static async Task Watch(string area)
    {
        var root = Path.Combine(area, "synthetic-parent");
        var hidden = Path.Combine(root, "IgnoredSubfolder");
        var sibling = Path.Combine(root, "IgnoredSubfolder-Backup");
        var initial = Sample(hidden, "initial.mp4");
        var outside = Sample(sibling, "outside.txt");
        var tools = new Counter();
        using var store = new LibraryStore(Path.Combine(area, "data"), tools);
        var node = store.AddNode("Synthetic watch");
        var source = store.AddSource(node.Id, root, recursive: true);
        await store.ScanSourceAsync(source.Id);
        T.Eq(2, store.GetAllResults(new()).Count, "both folders are present before exclusion");
        var outsideId = store.GetAllResults(new()).Single(file => file.FullPath == outside).Id;
        T.Eq(1, store.AddIndexExclusion(source.Id, "IgnoredSubfolder"), "case-insensitive rule clears the indexed media");
        T.True(File.Exists(initial), "exclusion leaves the existing media on disk");
        T.Eq(outsideId, store.GetAllResults(new()).Single().Id, "same-prefix sibling keeps its existing index id");

        using var supervisor = new LibrarySupervisor(store);
        var scans = new ConcurrentQueue<ScanReport>();
        supervisor.Scanned += scans.Enqueue;
        var monitorType = supervisor.GetType();
        var queue = (IDictionary)monitorType.GetField("pending", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(supervisor)!;
        var gate = monitorType.GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(supervisor)!;
        await Task.Delay(3300);
        int scanStart = scans.Count, probeStart = tools.Probes;
        int osEvents = 0, queuedIntervals = 0, operations = 0;
        using var os = new FileSystemWatcher(hidden) { IncludeSubdirectories = true, EnableRaisingEvents = true };
        os.Created += (_, _) => Interlocked.Increment(ref osEvents);
        os.Changed += (_, _) => Interlocked.Increment(ref osEvents);
        os.Deleted += (_, _) => Interlocked.Increment(ref osEvents);
        os.Renamed += (_, _) => Interlocked.Increment(ref osEvents);
        var timer = Stopwatch.StartNew();
        for (int burst = 0; burst < 3; burst++)
        {
            for (int n = 0; n < 40; n++)
            {
                File.WriteAllText(Path.Combine(hidden, $"fake-{burst}-{n}.mp4"), "synthetic created");
                operations++;
            }
            for (int n = 0; n < 30; n++)
            {
                File.AppendAllText(Path.Combine(hidden, $"fake-{burst}-{n}.mp4"), "-changed");
                File.Delete(Path.Combine(hidden, $"fake-{burst}-{n}.mp4"));
                operations += 2;
            }
            for (int slot = 0; slot < 24; slot++)
            {
                lock (gate) if (queue.Contains(source.Id)) queuedIntervals++;
                await Task.Delay(130);
            }
        }
        var result = new { operations, osEvents, queuedIntervals, scanReports = scans.Count - scanStart,
            videoProbes = tools.Probes - probeStart, indexEntries = store.GetAllResults(new()).Count, elapsedMs = timer.Elapsed.TotalMilliseconds };
        Console.WriteLine("EXCLUSION_WATCHER " + JsonSerializer.Serialize(result));
        File.WriteAllText(Path.Combine(area, "WATCHER_AFTER.json"), JsonSerializer.Serialize(result));
        T.True(result.osEvents > 0, "separate OS watcher observed events in the excluded subtree");
        T.Eq(0, result.queuedIntervals, "excluded changes never enter sampled application debounce intervals");
        T.Eq(0, result.scanReports, "excluded mutations trigger no application scans");
        T.Eq(0, result.videoProbes, "excluded mutations trigger zero video analyses");
        T.Eq(1, result.indexEntries, "high-frequency changes leave the visible sibling index unchanged");

        var siblingTimer = Stopwatch.StartNew();
        var added = Sample(sibling, "sibling-arrived.txt");
        var concurrentNoise = Task.Run(async () =>
        {
            for (int i = 0; i < 100; i++)
            {
                File.AppendAllText(initial, "x");
                await Task.Delay(30);
            }
        });
        await Until(() => Indexed(store, added), "unexcluded sibling is indexed under continued excluded writes");
        Console.WriteLine("EXCLUSION_SIBLING_LATENCY_MS " + siblingTimer.Elapsed.TotalMilliseconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
        await concurrentNoise;
        T.Eq(outsideId, store.GetAllResults(new()).Single(file => file.FullPath == outside).Id, "unrelated existing index id remains stable after sibling scan");

        await Task.Delay(2600);
        using (var parentEvents = new FileSystemWatcher(root) { IncludeSubdirectories = true, EnableRaisingEvents = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size })
        {
            var events = new ConcurrentQueue<string>();
            parentEvents.Changed += (_, item) => events.Enqueue("change " + item.Name);
            parentEvents.Created += (_, item) => events.Enqueue("create " + item.Name);
            parentEvents.Deleted += (_, item) => events.Enqueue("delete " + item.Name);
            parentEvents.Renamed += (_, item) => events.Enqueue($"rename {item.OldName} => {item.Name}");
            int beforeRename = scans.Count;
            Sample(Path.Combine(hidden, "internal-a"), "inside.txt");
            Directory.Move(Path.Combine(hidden, "internal-a"), Path.Combine(hidden, "internal-b"));
            await Task.Delay(2800);
            Console.WriteLine("EXCLUSION_RENAME_EVENTS " + JsonSerializer.Serialize(events.ToArray()));
            T.Eq(beforeRename, scans.Count, "rename entirely within the exclusion stays out of reconciliation");
        }

        var moving = Path.Combine(root, "boundary-visible");
        var original = Sample(moving, "boundary.txt");
        await Until(() => Indexed(store, original), "visible directory indexed before moving");
        var within = Path.Combine(hidden, "boundary-in");
        Directory.Move(moving, within);
        await Until(() => !Indexed(store, original), "move into exclusion removes previous visible path");
        T.True(store.GetAllResults(new()).All(file => file.Name != "boundary.txt"), "move into exclusion creates no replacement entry");
        var outward = Path.Combine(root, "boundary-out");
        Directory.Move(within, outward);
        await Until(() => Indexed(store, Path.Combine(outward, "boundary.txt")), "move out of exclusion becomes visible again");

        var renamedRoot = Path.Combine(root, "renamed-as-visible");
        Directory.Move(hidden, renamedRoot);
        await Until(() => Indexed(store, Path.Combine(renamedRoot, "initial.mp4")), "renaming the ruled folder out of its absolute path makes it eligible");
        T.True(store.GetIndexExclusions(source.Id).Single().EndsWith("IgnoredSubfolder", StringComparison.OrdinalIgnoreCase),
            "the rule remains attached to its original path after a directory rename");
    }
    private static async Task Scope(string area)
    {
        var parent = Path.Combine(area, "synthetic-parent");
        var excluded = Path.Combine(parent, "IgnoredSubfolder");
        var direct = Sample(excluded, "retained.mp4");
        var nested = Sample(Path.Combine(excluded, "keep-rule"), "inner.txt");
        var sibling = Sample(Path.Combine(parent, "IgnoredSubfolder-Backup"), "sibling.txt");
        var otherRoot = Path.Combine(area, "unrelated-root");
        var unrelated = Sample(Path.Combine(otherRoot, "IgnoredSubfolder"), "unrelated.txt");
        string data = Path.Combine(area, "data");
        var tools = new Counter();
        using var store = new LibraryStore(data, tools);
        var node = store.AddNode("Synthetic source coverage");
        var source = store.AddSource(node.Id, parent, recursive: true);
        var aliasNode = store.AddNode("Explicit second source");
        var alias = store.AddSource(aliasNode.Id, excluded, recursive: true);
        var other = store.AddSource(node.Id, otherRoot, recursive: true);
        await store.ScanSourceAsync(source.Id);
        await store.ScanSourceAsync(alias.Id);
        await store.ScanSourceAsync(other.Id);
        T.Eq(4, store.GetAllResults(new()).Count, "old index deduplicates the same physical media across aliases");

        store.SetTags(direct, "retained-user-tag");
        store.SetFavorite([direct], true);
        var media = store.Search(new(SourceId: source.Id)).Items.Single(item => item.FullPath == direct);
        var job = store.CreateAiJob([media], AiSuggestionMode.TagsAndGroup, new(Enabled:true,Model:"synthetic"),
            new([new("subject", ["fixture"])], ""), []);
        T.Eq(1, store.GetAiJobItems(job.Id).Count, "pre-existing synthetic job has an indexed target");
        var oldBackup = store.CreateBackup();
        var snapshotHash = SnapshotHash(oldBackup);
        var siblingId = store.GetAllResults(new()).Single(item => item.FullPath == sibling).Id;
        var outsideId = store.GetAllResults(new()).Single(item => item.FullPath == unrelated).Id;
        string[] malformed = ["", ".", @"..\unrelated-root", @"IgnoredSubfolder\..\IgnoredSubfolder-Backup", @"\not-full", @"C:drive-relative",
            @"\\?\C:\device", "wild*card", "trailing.", parent, otherRoot, direct];
        foreach (var invalid in malformed)
            Expect<ArgumentException>(() => store.AddIndexExclusion(source.Id, invalid), "reject invalid target " + invalid);
        T.Eq(0, store.GetIndexExclusions(source.Id).Count, "invalid input leaves rules untouched");

        T.Eq(2, store.AddIndexExclusion(source.Id, "IgnoredSubfolder/keep-rule"), "a nested exclusion affects all indexed owners");
        T.Eq(2, store.AddIndexExclusion(source.Id, "IgnoredSubfolder"), "an outer exclusion clears both copies of existing entries");
        T.Eq(0, store.AddIndexExclusion(source.Id, "IgnoredSubfolder"), "reapplying the same path is idempotent");
        T.True(store.IsIndexPathExcluded(excluded.ToUpperInvariant()) && store.IsIndexPathExcluded(nested), "canonical path comparison is case-insensitive");
        T.True(!store.IsIndexPathExcluded(sibling) && !store.IsIndexPathExcluded(unrelated), "complete directory boundary and different volume paths remain eligible");
        T.True(!store.GetSourceFolders(source.Id).Any(folder => folder.Name == "IgnoredSubfolder"), "excluded subtree disappears from indexed folder tree");
        T.Eq(0, store.Search(new(Query:"retained")).Total, "FTS no longer serves the prior media or its user tag");
        T.Eq(0, store.GetAiJobItems(job.Id).Count, "existing AI queue hides excluded file without new scheduling");
        T.True(File.Exists(direct) && File.Exists(nested) && snapshotHash.SequenceEqual(SnapshotHash(oldBackup)),
            "source files and the old SQLite snapshot are intact");
        T.Eq(siblingId, store.GetAllResults(new()).Single(item => item.FullPath == sibling).Id, "same-prefix sibling index data stays intact");
        T.Eq(outsideId, store.GetAllResults(new()).Single(item => item.FullPath == unrelated).Id, "other source index data stays intact");
        T.True(store.GetSources().Single(item => item.Id == alias.Id).IndexExcluded, "existing explicit source reports its inherited exclusion");
        var newAlias = store.AddSource(store.AddNode("New alias under the excluded path").Id, excluded, recursive:true);
        T.True(newAlias.IndexExcluded, "new explicit source cannot silently resume indexing");
        int before = tools.Probes;
        T.Eq("Excluded", (await store.ScanSourceAsync(newAlias.Id)).Status, "manual scan of new explicit source is blocked");
        await store.ScanSourceAsync(source.Id);
        T.Eq(before, tools.Probes, "normal recursive scan and manual excluded scan perform no excluded video probes");
        T.True(store.GetIndexExclusions(alias.Id).Contains(excluded, StringComparer.OrdinalIgnoreCase), "explicit source can inspect its covering rule");

        using (var reopened = new LibraryStore(data, tools))
        {
            T.Eq(2, reopened.GetIndexExclusions(source.Id).Count, "persisted rules survive reopening before a scan");
            T.Eq("Excluded", (await reopened.ScanSourceAsync(alias.Id)).Status, "reopened explicit alias stays excluded");
            T.True(!Indexed(reopened, direct) && Indexed(reopened, sibling) && Indexed(reopened, unrelated), "reopened visible index retains its scope");
        }
        store.RemoveSource(newAlias.Id);
        T.Eq(2, store.GetIndexExclusions(source.Id).Count, "deleting one source alias does not remove the shared paths");

        var extraSibling = Sample(Path.Combine(parent, "IgnoredSubfolder-Backup"), "untouched.mp4");
        var lastScan = store.GetSources().Single(item => item.Id == source.Id).LastScanUtc;
        T.True(store.RemoveIndexExclusion(source.Id, excluded), "restore accepts equivalent path casing");
        var restored = await store.ScanRestoredIndexFolderAsync(excluded);
        T.Eq(2, restored.Count, "restore touches only the two intersecting sources");
        T.True(restored.All(report => report.Status == "Online"), "local rescans succeed");
        var recovered = store.GetAllResults(new()).Single(item => item.FullPath == direct);
        T.True(recovered.Favorite && recovered.Tags.Contains("retained-user-tag"), "restore makes existing favorites and user tags visible again");
        T.Eq(1, store.GetAiJobItems(job.Id).Count, "stored AI job item is retained for possible later use");
        T.True(!Indexed(store, nested) && !Indexed(store, extraSibling), "restoring outer directory leaves inner rule and unrelated branch untouched");
        T.Eq(lastScan, store.GetSources().Single(item => item.Id == source.Id).LastScanUtc, "partial scan does not replace parent's last full scan");
        T.Eq(siblingId, store.GetAllResults(new()).Single(item => item.FullPath == sibling).Id, "local restore preserves unrelated sibling entry id");
    }

    private static async Task RestorePrivacy(string area)
    {
        var root = Path.Combine(area, "public");
        var container = Path.Combine(root, "sub");
        var secret = Path.Combine(container, "secret");
        var privateContent = Path.Combine(secret, "contents");
        var initial = Sample(root, "ordinary.txt");
        var privateVideo = Sample(privateContent, "private-video.mp4");
        var privateAudio = Sample(privateContent, "private-audio.wav");
        for (int i = 0; i < 3; i++) Sample(privateContent, $"private-{i}.txt");

        var data = Path.Combine(area, "data");
        var tools = new Counter();
        using var store = new LibraryStore(data, tools);
        var ordinary = store.AddSource(store.AddNode("Ordinary coverage").Id, root, recursive: true);
        store.SetAudioInboxSource(ordinary.Id, enabled: true);
        await store.ScanSourceAsync(ordinary.Id);
        var hidden = store.AddSource(store.AddNode("Private coverage", isPrivate: true).Id, secret, recursive: true);
        store.SetSourcePrivate(hidden.Id, true);
        await store.ScanSourceAsync(hidden.Id);
        var privateRequest = new SearchRequest(PrivacyMode: true);
        var privateIds = store.GetAllResults(privateRequest).Select(file => file.Id).Order().ToArray();
        T.Eq(5, privateIds.Length, "overlapping private source has five synthetic entries");
        try
        {
            store.AddIndexExclusion(ordinary.Id, container);
            throw new InvalidOperationException("public exclusion covering a private root must be refused");
        }
        catch (ArgumentException ex)
        {
            T.Eq("请选择当前空间中的目录。", ex.Message, "public exclusion uses the generic out-of-space error");
        }
        T.True(privateIds.SequenceEqual(store.GetAllResults(privateRequest).Select(file => file.Id).Order()),
            "refusing a public ancestor exclusion preserves all private index entries");

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(data, "library.db"), Pooling = false
        }.ToString());
        db.Open();
        using (var stale = db.CreateCommand())
        {
            stale.CommandText = "UPDATE video_info SET status='MissingTool' WHERE path_key=$path";
            stale.Parameters.AddWithValue("$path", privateVideo.ToUpperInvariant());
            T.Eq(1, stale.ExecuteNonQuery(), "private public alias is eligible for a video probe without filtering");
        }
        string AudioState()
        {
            using var query = db.CreateCommand();
            query.CommandText = "SELECT present || '|' || modified || '|' || seen_mark FROM audio_inbox WHERE path_key=$path";
            query.Parameters.AddWithValue("$path", privateAudio.ToUpperInvariant());
            return query.ExecuteScalar() as string ?? "";
        }
        var priorAudio = AudioState();
        T.True(priorAudio.StartsWith("1|", StringComparison.Ordinal), "private audio alias is present before the public restore");
        var added = Sample(container, "restored.mp4");
        int beforeProbes = tools.Probes;
        var reports = await store.ScanRestoredIndexFolderAsync(container, privacyMode: false);
        var report = reports.Single();
        T.Eq(ordinary.Id, report.SourceId, "mixed restore reconciles only the public parent source");
        T.Eq(1, report.Added, "public mixed restore reports only the added public video");
        T.Eq(0, report.Updated + report.Removed, "mixed restore does not update or delete private aliases");
        T.Eq(2, report.Count, "public restore totals do not include the private aliases");
        T.True(Indexed(store, added) && Indexed(store, initial), "public content is immediately available");
        T.Eq(beforeProbes + 1, tools.Probes, "only the new public video is probed");
        T.Eq(added, tools.Paths.Last(), "video metadata probes stay outside the private subtree");
        T.Eq(priorAudio, AudioState(), "the private audio alias state and presence marker are preserved");
        T.True(privateIds.SequenceEqual(store.GetAllResults(privateRequest).Select(file => file.Id).Order()),
            "all private rows survive the mixed restore");

        // A legacy exclusion can precede the transition to a private source.
        store.SetSourcePrivate(hidden.Id, false);
        store.AddIndexExclusion(ordinary.Id, container);
        store.SetSourcePrivate(hidden.Id, true);
        T.True(store.RemoveIndexExclusion(ordinary.Id, container), "restore the legacy overlapping rule");
        beforeProbes = tools.Probes;
        var legacy = (await store.ScanRestoredIndexFolderAsync(container, privacyMode: false)).Single();
        T.Eq(1, legacy.Added, "legacy mixed restore immediately indexes the ordinary file only");
        T.Eq(0, store.GetAllResults(privateRequest).Count, "ordinary restore did not recreate any private index rows");
        T.True(tools.Paths.Skip(beforeProbes).All(path => path == added), "legacy recovery never probes a private video");

        store.AddIndexExclusion(hidden.Id, privateContent);
        T.True(store.RemoveIndexExclusion(hidden.Id, privateContent), "remove the private rule in the private source");
        beforeProbes = tools.Probes;
        T.Eq(0, (await store.ScanRestoredIndexFolderAsync(privateContent, privacyMode: false)).Count,
            "public recovery skips a branch inside the private root");
        T.Eq(beforeProbes, tools.Probes, "public recovery has no contact with private video files");
        var privateReports = await store.ScanRestoredIndexFolderAsync(privateContent, privacyMode: true);
        T.Eq(hidden.Id, privateReports.Single().SourceId, "private recovery scans only the private source");
        T.Eq(5, store.GetAllResults(privateRequest).Count, "private recovery restores all private entries");
    }

    private static async Task Race(string area)
    {
        var root = Path.Combine(area, "synthetic-parent");
        var hidden = Path.Combine(root, "IgnoredSubfolder");
        var visible = Sample(Path.Combine(root, "sibling"), "visible.txt");
        for (int n = 0; n < 220; n++) Sample(hidden, $"generated-{n:000}.txt");
        using var store = new LibraryStore(Path.Combine(area, "data"), new Counter());
        var source = store.AddSource(store.AddNode("Concurrent synthetic scan").Id, root, recursive: true);
        T.Eq(221, (await store.ScanSourceAsync(source.Id)).Count, "initial large fixture is indexed");
        long keptId = store.GetAllResults(new()).Single(file => file.FullPath == visible).Id;
        using (var progress = new BarrierProgress())
        {
            var stale = store.ScanSourceAsync(source.Id, progress);
            try
            {
                await progress.Entered.WaitAsync(TimeSpan.FromSeconds(12));
                T.Eq(220, await Task.Run(() => store.AddIndexExclusion(source.Id, hidden)), "rule cleanup commits while an old scan is gathering results");
            }
            finally { progress.Release(); }
            T.Eq("ScopeChanged", (await stale).Status, "old scan detects changed rules and drops its stale results");
        }
        T.Eq(keptId, store.GetAllResults(new()).Single().Id, "stale scan cannot reinsert hidden entries or disturb sibling index");

        using (var alreadyCancelled = new CancellationTokenSource())
        {
            alreadyCancelled.Cancel();
            Expect<OperationCanceledException>(() => store.RemoveIndexExclusion(source.Id, hidden, alreadyCancelled.Token),
                "cancel before restoring leaves persisted rule intact");
            T.True(store.IsIndexPathExcluded(hidden), "cancelled rule removal preserves exclusion");
            Expect<OperationCanceledException>(() => store.AddIndexExclusion(source.Id, "another", alreadyCancelled.Token),
                "cancel before adding does not start a transaction");
            T.Eq(1, store.GetIndexExclusions(source.Id).Count, "cancelled addition leaves the rule list unchanged");
        }

        T.True(store.RemoveIndexExclusion(source.Id, hidden), "rule can be removed after a cancelled attempt");
        using (var progress = new BarrierProgress())
        using (var cancellation = new CancellationTokenSource())
        {
            var restoring = store.ScanRestoredIndexFolderAsync(hidden, progress, cancellation.Token);
            try
            {
                await progress.Entered.WaitAsync(TimeSpan.FromSeconds(12));
                cancellation.Cancel();
            }
            finally { progress.Release(); }
            try { await restoring; throw new InvalidOperationException("Restore enumeration completed after cancellation."); }
            catch (OperationCanceledException) { T.True(true, "in-progress restore scan observes cancellation"); }
        }
        T.True(!store.IsIndexPathExcluded(hidden), "cancelling the scan preserves the already confirmed rule removal");
        T.Eq(keptId, store.GetAllResults(new()).Single().Id, "cancelled enumeration writes no partial results");
        T.Eq(220, (await store.ScanRestoredIndexFolderAsync(hidden)).Single().Added, "retry restores all excluded files");
        T.Eq(221, store.GetAllResults(new()).Count, "retry preserves original sibling and all recovered items");
    }

    private static byte[] SnapshotHash(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return SHA256.HashData(stream);
    }

    private static bool Indexed(LibraryStore store, string path) =>
        store.GetAllResults(new()).Any(item => string.Equals(item.FullPath, path, StringComparison.OrdinalIgnoreCase));

    private static string Sample(string folder, string name)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, "synthetic fixture");
        return path;
    }

    private static async Task Until(Func<bool> condition, string message)
    {
        var stop = Stopwatch.StartNew();
        while (!condition())
        {
            if (stop.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException(message);
            await Task.Delay(65);
        }
        T.True(true, message);
    }

    private static void Expect<TException>(Action action, string message) where TException : Exception
    {
        try { action(); }
        catch (TException) { T.True(true, message); return; }
        throw new InvalidOperationException(message);
    }

    private sealed class BarrierProgress : IProgress<ScanProgress>, IDisposable
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim released = new();
        public Task Entered => entered.Task;

        public void Report(ScanProgress value)
        {
            if (value.Visited != 100 || !entered.TrySetResult()) return;
            if (!released.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Test did not release the scan barrier.");
        }

        public void Release() => released.Set();
        public void Dispose() => released.Dispose();
    }

    private sealed class Counter : IVideoTools
    {
        private int probes;
        public int Probes => Volatile.Read(ref probes);
        public ConcurrentQueue<string> Paths { get; } = new();
        public Task<VideoProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Paths.Enqueue(path);
            Interlocked.Increment(ref probes);
            return Task.FromResult(new VideoProbeResult("Ready", new(1, 16, 16, 1, "synthetic", 0, [], [])));
        }
        public Task<bool> CreateCoverAsync(FileItem file, string destination, double? manualSeconds = null,
            CancellationToken cancellationToken = default) => Task.FromResult(false);
    }
}
