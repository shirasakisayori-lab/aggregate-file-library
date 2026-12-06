using FileLibrary.Core;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class AiJobAcceptance
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly AiServiceOptions Options = new(Enabled: true, Model: "isolated-queue-stub", Visual: true, LocalFastMode: false, LocalMaxOutputTokens: 2048, LocalTimeoutSeconds: 600);
    private static readonly AiVocabulary Vocabulary = new([new("subject", ["queue-tag"])], "snapshot-prompt");

    // Only self-created files and a separate database beneath the caller's test root are used.
    public static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "ai-job-acceptance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(area);
        await ResumeAndRetry(area, check);
        await Privacy(area, check);
        if (OperatingSystem.IsWindows()) await ApplyAndUndo(area, check);
        check(AiJobRunner.ActiveSleepGuards == 0, "queue: no sleep guard survives acceptance");
    }

    private static async Task ResumeAndRetry(string area, Action<bool, string> check)
    {
        var data = Path.Combine(area, "resume-data");
        var calls = new Dictionary<string, int>(StringComparer.Ordinal);
        string jobId;
        string secondName;
        using (var store = new LibraryStore(data))
        {
            var files = await Seed(store, Path.Combine(area, "resume-files"), 101);
            var terms = new List<string> { "queue-tag" };
            var common = new List<string> { "common-snapshot" };
            var vocabulary = new AiVocabulary([new("subject", terms)], "snapshot-prompt");
            var job = store.CreateAiJob(files, AiSuggestionMode.TagsAndGroup, Options, vocabulary, common);
            jobId = job.Id;
            secondName = files[1].Name;
            terms.Add("later-mutation"); common.Add("later-common");
            var snapshot = store.GetAiJobSnapshot(jobId);
            check(snapshot.Options == Options && snapshot.Vocabulary.Prompt == "snapshot-prompt" &&
                snapshot.Vocabulary.Dimensions.Single().Terms.SequenceEqual(["queue-tag"]) &&
                snapshot.CommonTags.SequenceEqual(["common-snapshot"]), "queue: immutable persisted request snapshot");
            var entered = Gate();
            var service = new Fake(async (evidence, token) =>
            {
                Count(calls, evidence.Name);
                if (evidence.Name == secondName)
                {
                    entered.TrySetResult(true);
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                return Suggestion();
            }, check);
            var run = store.AiJobs.Start(jobId, false, options =>
            {
                check(options == Options, "queue: service receives captured options");
                return service;
            }, Evidence);
            try
            {
                await entered.Task.WaitAsync(Deadline);
                using var observer = new LibraryStore(data);
                var staged = observer.GetAiJobItems(jobId);
                check(staged[0].State == "Completed" && staged[1].State == "Pending" &&
                    observer.GetAiJob(jobId)!.Completed == 1, "queue: durable result before next request finishes");
                check(AiJobRunner.ActiveSleepGuards == 1, "queue: exactly one active sleep keeper while running");
                check(!observer.DeleteAiJob(jobId) && observer.GetAiJob(jobId)?.Status == "Running",
                    "queue: deletion cannot remove a running job from another library handle");
            }
            finally { store.AiJobs.Pause(); await run.WaitAsync(Deadline); }
            var paused = store.GetAiJob(jobId)!;
            check(paused.Status == "Paused" && paused.Completed == 1 && paused.Pending == 100,
                "queue: pause in-flight request preserves Pending and completed checkpoint");
            check(AiJobRunner.ActiveSleepGuards == 0, "queue: pause releases sleep keeper");
        }

        using (var reopened = new LibraryStore(data))
        {
            check(reopened.GetAiJobSnapshot(jobId).Options == Options &&
                reopened.GetAiJobSnapshot(jobId).Vocabulary.Dimensions.Single().Terms.SequenceEqual(["queue-tag"]),
                "queue: restart preserves vocabulary and options snapshot");
            var failName = reopened.GetAiJobItems(jobId)[2].Target.File.Name;
            var service = new Fake((evidence, _) =>
            {
                Count(calls, evidence.Name);
                if (evidence.Name == failName) throw new IOException("deterministic stub failure");
                return Task.FromResult(Suggestion());
            }, check);
            await reopened.AiJobs.Start(jobId, false, _ => service, Evidence).WaitAsync(Deadline);
            var completed = reopened.GetAiJob(jobId)!;
            check(completed.Status == "Completed" && completed.Completed == 100 && completed.Failed == 1 && completed.Pending == 0,
                "queue: more than 100 items complete sequentially with exact failure count");
            check(reopened.GetAiJobItems(jobId, state: "Failed").Single().Error == "deterministic stub failure",
                "queue: failed result is durably staged");
            check(AiJobRunner.ActiveSleepGuards == 0, "queue: completion releases sleep keeper");
            var countsBeforeRetry = new Dictionary<string, int>(calls);
            check(reopened.RetryFailedAiJobItems(jobId) == 1, "queue: retry resets only failed item");
            await reopened.AiJobs.Start(jobId, false, _ => new Fake((evidence, _) =>
            {
                Count(calls, evidence.Name); return Task.FromResult(Suggestion());
            }, check), Evidence).WaitAsync(Deadline);
            check(reopened.GetAiJob(jobId) is { Completed: 101, Failed: 0, Pending: 0 }, "queue: retry finishes all staged items");
            check(calls.All(pair => pair.Value == countsBeforeRetry[pair.Key] + (pair.Key == failName ? 1 : 0)),
                "queue: retry never reruns completed items");
            check(calls.Values.Sum() == 103 && calls[secondName] == 2,
                "queue: restart resumes interrupted item exactly once without rerunning checkpoint");
            check(AiJobRunner.ActiveSleepGuards == 0, "queue: retry releases sleep keeper");

            var faultJob = reopened.CreateAiJob(reopened.GetAllResults(new()), AiSuggestionMode.TagsAndGroup, Options, Vocabulary, []);
            await reopened.AiJobs.Start(faultJob.Id, false, _ => throw new IOException("service factory fault"), Evidence).WaitAsync(Deadline);
            check(reopened.GetAiJob(faultJob.Id) is { Status: "Paused", Pending: 101 } && AiJobRunner.ActiveSleepGuards == 0,
                "queue: service creation fault pauses without leaking sleep keeper");
            check(reopened.DeleteAiJob(faultJob.Id) && !reopened.DeleteAiJob(faultJob.Id) &&
                reopened.GetAiJobItems(faultJob.Id).Count == 0 && reopened.GetAiJob(jobId) is { Completed: 101 },
                "queue: removing a paused job is idempotent and preserves other jobs");
            bool rejected = false;
            try
            {
                var file = reopened.GetAllResults(new())[0];
                reopened.CreateAiJob(Enumerable.Repeat(file, 50_001).ToArray(), AiSuggestionMode.TagsAndGroup, Options, Vocabulary, []);
            }
            catch (ArgumentException) { rejected = true; }
            check(rejected, "queue: rejects 50001 input items before deduplication");
        }
    }

    private static async Task Privacy(string area, Action<bool, string> check)
    {
        using var store = new LibraryStore(Path.Combine(area, "privacy-data"));
        var publicFiles = await Seed(store, Path.Combine(area, "public-files"), 1);
        var privateFiles = await Seed(store, Path.Combine(area, "private-files"), 1);
        store.SetSourcePrivate(privateFiles[0].SourceId, true);
        var publicJob = store.CreateAiJob(publicFiles, AiSuggestionMode.TagsAndGroup, Options, Vocabulary, []);
        var privateJob = store.CreateAiJob(privateFiles, AiSuggestionMode.TagsAndGroup, Options, Vocabulary, [], privacyMode: true);
        check(store.GetAiJob(privateJob.Id) is null && store.GetAiJob(publicJob.Id, true) is null &&
            store.GetAiJobs().Select(x => x.Id).SequenceEqual([publicJob.Id]) &&
            store.GetAiJobs(true).Select(x => x.Id).SequenceEqual([privateJob.Id]), "queue: summaries isolate public and private jobs");
        check(store.GetAiJobItems(privateJob.Id).Count == 0 && store.GetAiJobItems(publicJob.Id, true).Count == 0,
            "queue: item paths and results cannot cross privacy scope");
        check(!store.DeleteAiJob(privateJob.Id) && !store.DeleteAiJob(publicJob.Id, privacyMode: true),
            "queue: deletion cannot remove a job owned by another privacy space");
        bool snapshotDenied = false;
        try { store.GetAiJobSnapshot(privateJob.Id); } catch (ArgumentException) { snapshotDenied = true; }
        check(snapshotDenied, "queue: private snapshot blocked in ordinary scope");
        bool createDenied = false;
        try { store.CreateAiJob(privateFiles, AiSuggestionMode.TagsAndGroup, Options, Vocabulary, []); }
        catch (IOException) { createDenied = true; }
        check(createDenied, "queue: private file cannot enter ordinary queue");
        check(store.Search(new()).Items.All(x => x.SourceId == publicFiles[0].SourceId) &&
            store.Search(new(PrivacyMode: true)).Items.All(x => x.SourceId == privateFiles[0].SourceId),
            "queue: source selection query isolates private files");
        await store.AiJobs.Start(privateJob.Id, true, _ => new Fake((_, _) => Task.FromResult(Suggestion()), check), Evidence).WaitAsync(Deadline);
        check(store.GetAiJob(privateJob.Id, true) is { Completed: 1 } && store.GetAiJobItems(privateJob.Id).Count == 0,
            "queue: completed private results remain isolated");
        store.SetSourcePrivate(publicFiles[0].SourceId, true);
        check(store.GetAiJob(publicJob.Id) is null && store.GetAiJobItems(publicJob.Id).Count == 0,
            "queue: privacy change immediately hides previously public queued paths");
        check(!store.DeleteAiJob(publicJob.Id) && store.DeleteAiJob(privateJob.Id, privacyMode: true) &&
            store.GetAiJobs(true).Count == 0 && File.Exists(privateFiles[0].FullPath),
            "queue: only a visible in-scope job can be removed and its source file stays in place");
    }

    private static async Task ApplyAndUndo(string area, Action<bool, string> check)
    {
        using var store = new LibraryStore(Path.Combine(area, "apply-data"));
        var files = await Seed(store, Path.Combine(area, "apply-files"), 503);
        var job = store.CreateAiJob(files, AiSuggestionMode.TagsAndGroup, Options, Vocabulary, []);
        await store.AiJobs.Start(job.Id, false, _ => new Fake((_, _) => Task.FromResult(Suggestion()), check), Evidence).WaitAsync(Deadline);
        var rows = store.GetAiJobItems(job.Id);
        check(rows.Count == 503 && rows.All(x => x.State == "Completed") &&
            store.GetAllResults(new()).All(x => x.Tags.Length == 0), "queue: 503 results stage without applying tags");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            var result = await store.ApplyAiJobItemsAsync(job.Id, rows.Select(x => x.Ordinal).ToArray(), token: cancelled.Token);
            check(result.Cancelled && result.Applied == 0 && result.BatchId is null && result.Conflicts.Count == 0 &&
                store.GetAiJob(job.Id)!.Completed == 503, "queue: cancelled apply reports exact zero committed and preserves staged items");
        }
        File.AppendAllText(rows[^1].Target.File.FullPath, "changed stamp");
        var apply = await store.ApplyAiJobItemsAsync(job.Id, rows.Select(x => x.Ordinal).ToArray());
        check(!apply.Cancelled && apply.Applied == 502 && apply.Conflicts.Count == 1 && apply.BatchId is not null,
            "queue: chunked apply reports 502 committed and one changed-file conflict");
        check(store.GetAiJob(job.Id) is { Applied: 502, Completed: 1 } &&
            store.GetAiBatches().Single().ItemCount == 502 &&
            store.GetAllResults(new()).Count(x => LibraryStore.SplitTags(x.Tags).Contains("queue-tag")) == 502,
            "queue: multiple chunks share one durable root undo batch and exact item states");
        check(File.ReadAllText(rows[^1].Target.File.FullPath).EndsWith("changed stamp") &&
            store.GetAllResults(new()).Single(x => x.FullPath == rows[^1].Target.File.FullPath).Tags.Length == 0,
            "queue: stamp conflict refuses apply and preserves changed source");
        var undo = await store.UndoAiBatchAsync(apply.BatchId!, privacyMode: false);
        check(undo.Restored == 502 && undo.Conflicts.Count == 0 && store.GetAiBatches().Count == 0 &&
            store.GetAllResults(new()).All(x => x.Tags.Length == 0), "queue: one root undo restores every committed chunk");

        // A malformed staged suggestion makes only its transaction fail; later chunks still report real commits.
        var partialFiles = store.GetAllResults(new()).Where(x => x.FullPath != rows[^1].Target.File.FullPath).ToArray();
        var partial = store.CreateAiJob(partialFiles, AiSuggestionMode.TagsAndGroup, Options, Vocabulary, []);
        var invalidName = store.GetAiJobItems(partial.Id, ordinal: 201).Single().Target.File.Name;
        await store.AiJobs.Start(partial.Id, false, _ => new Fake((evidence, _) =>
            Task.FromResult(evidence.Name == invalidName ? Suggestion("bad,split") : Suggestion()), check), Evidence).WaitAsync(Deadline);
        var partialResult = await store.ApplyAiJobItemsAsync(partial.Id, store.GetAiJobItems(partial.Id).Select(x => x.Ordinal).ToArray());
        check(partialResult.Applied == 302 && partialResult.Conflicts.Count == 1 && !partialResult.Cancelled &&
            store.GetAiJob(partial.Id) is { Applied: 302, Completed: 200 },
            "queue: failed middle transaction rolls back 200 items and reports exact 302 committed");
        check(store.DeleteAiJob(partial.Id) && store.GetAiJob(partial.Id) is null &&
            store.GetAiBatches().Single().Id == partialResult.BatchId &&
            store.GetAllResults(new()).Count(file => file.Tags == "queue-tag") == 302,
            "queue: deleting a job removes suggestions while keeping committed edits and undo history");
        var partialUndo = await store.UndoAiBatchAsync(partialResult.BatchId!, privacyMode: false);
        check(partialUndo.Restored == 302 && partialUndo.Conflicts.Count == 0 &&
            store.GetAllResults(new()).All(x => x.Tags.Length == 0), "queue: partial success root undo restores only committed chunks");
    }

    private static async Task<IReadOnlyList<FileItem>> Seed(LibraryStore store, string sourcePath, int count)
    {
        Directory.CreateDirectory(sourcePath);
        for (int i = 0; i < count; i++) File.WriteAllText(Path.Combine(sourcePath, $"sample-{i:D5}.txt"), $"isolated source {i}");
        var node = store.AddNode("queue-fixture-" + Guid.NewGuid().ToString("N"));
        var source = store.AddSource(node.Id, sourcePath);
        await store.ScanSourceAsync(source.Id);
        return store.GetAllResults(new(SourceId: source.Id, Sort: "name"));
    }

    private static Task<AiEvidence> Evidence(AiTarget target, AiServiceOptions _, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(new AiEvidence(target.File.Name, "synthetic", target.File.Tags, "synthetic local evidence") { MediaKind = "document" });
    }

    private static AiSuggestion Suggestion(string tag = "queue-tag") => new(1, [tag], null, null, "local stub", false);
    private static TaskCompletionSource<bool> Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Count(Dictionary<string, int> counts, string key) => counts[key] = counts.GetValueOrDefault(key) + 1;

    private sealed class Fake(Func<AiEvidence, CancellationToken, Task<AiSuggestion>> suggest, Action<bool, string> check) : IAiSuggestionService
    {
        public Task<IReadOnlyList<string>> GetModelsAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<string>>(["isolated-queue-stub"]);
        public async Task<IReadOnlyList<AiSuggestion>> SuggestAsync(AiSuggestionMode mode, AiVocabulary vocabulary,
            IReadOnlyList<string> commonTags, IReadOnlyList<AiEvidence> evidence, CancellationToken token)
        {
            check(evidence.Count == 1, "queue: every model request contains exactly one file");
            check(mode == AiSuggestionMode.TagsAndGroup && vocabulary.Prompt == "snapshot-prompt" &&
                vocabulary.Dimensions.Single().Terms.SequenceEqual(["queue-tag"]),
                "queue: each request uses persisted mode and vocabulary");
            return [await suggest(evidence.Single(), token)];
        }
    }
}
