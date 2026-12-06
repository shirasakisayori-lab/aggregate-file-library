using FileLibrary.Core;
using Microsoft.Data.Sqlite;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class ReviewFixAcceptance
{
    private static readonly AiServiceOptions Options = new(Enabled: true, Model: "review-fix-local-stub");
    private static readonly AiVocabulary Vocabulary = new([new("fixture", ["keep", "new"])], "generated fixtures only");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    public static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "review-fixes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(area);
        await RenameLocators(area, check);
        await NoOpsAndChunks(area, check);
        await GroupOwnership(area, check);
        await MixedAndLegacyGroups(area, check);
        await InvisibleRunner(area, check);
        check(AiJobRunner.ActiveSleepGuards == 0, "review: all runner sleep guards released");
    }

    private static async Task RenameLocators(string area, Action<bool, string> check)
    {
        using var store = await Seed(area, "rename", 1);
        var file = Files(store)[0];
        var pending = store.CreateAiJob([file], AiSuggestionMode.Rename, Options, Vocabulary, []);
        var other = await Stage(store, [file], AiSuggestionMode.Rename, _ => new(1, [], null, "other.txt", "stub", false));
        var own = await Stage(store, [file], AiSuggestionMode.Rename, _ => new(1, [], null, "renamed.txt", "stub", false));
        string snapshot = Scalar(store, "SELECT file_stamp_json FROM ai_job_items WHERE job_id=$id", own);
        var result = await store.ApplyAiJobItemsAsync(own, [1]);
        string renamed = Path.Combine(Path.GetDirectoryName(file.FullPath)!, "renamed.txt");
        check(result.Applied == 1 && result.Skipped == 0 && result.Conflicts.Count == 0 && File.Exists(renamed), "review: AI rename commits exactly one file");
        check(store.GetAiJob(own) is { Applied: 1 } && store.GetAiJobItems(own).Single().State == "Applied", "review: renamed job remains visible and applied");
        check(Scalar(store, "SELECT full_path FROM ai_job_items WHERE job_id=$id", own) == renamed && Scalar(store, "SELECT file_stamp_json FROM ai_job_items WHERE job_id=$id", own) == snapshot, "review: rename relocates queue locator without rewriting immutable snapshot");
        check(store.GetAiJob(pending.Id) is { Skipped: 1, Pending: 0 } && store.GetAiJob(other) is { Skipped: 1, Completed: 0 }, "review: rename invalidates pending and foreign completed suggestions");
        var undo = await store.UndoAiBatchAsync(result.BatchId!, privacyMode: false);
        check(undo.Restored == 1 && undo.Conflicts.Count == 0 && File.Exists(file.FullPath) && !File.Exists(renamed), "review: AI rename undo restores generated original");
        check(store.GetAiJob(own) is { Applied: 0, Skipped: 1 } && Scalar(store, "SELECT full_path FROM ai_job_items WHERE job_id=$id", own) == file.FullPath && Scalar(store, "SELECT file_stamp_json FROM ai_job_items WHERE job_id=$id", own) == snapshot, "review: undo restores locator, skips old suggestion and keeps snapshot");

        file = Files(store)[0];
        var generic = store.CreateAiJob([file], AiSuggestionMode.TagsAndGroup, Options, Vocabulary, []);
        var genericDone = await Stage(store, [file], AiSuggestionMode.TagsAndGroup, _ => Tags("new"));
        var renamedResult = await store.RenameFileAsync(store.PrepareRecycleBatch([file]).Single(), "manual.txt");
        check(renamedResult.Status == FileWriteStatus.Succeeded && store.GetAiJob(generic.Id) is { Skipped: 1 } && store.GetAiJob(genericDone) is { Skipped: 1 }, "review: manual rename relocates and invalidates pending and completed queues");
        check(Scalar(store, "SELECT full_path FROM ai_job_items WHERE job_id=$id", generic.Id).EndsWith("manual.txt", StringComparison.Ordinal), "review: manual rename updates pending locator");
        var relocatedJob=store.CreateAiJob(Files(store),AiSuggestionMode.TagsAndGroup,Options,Vocabulary,[]);
        var root=store.GetSources().Single();
        string movedRoot=root.RootPath+"-relocated";
        Directory.Move(root.RootPath,movedRoot);
        var preview=await store.PreviewRelocationAsync(root.Id,movedRoot);
        check(preview.Conflicts.Count==0,"review: generated same-volume relocation preview is safe");
        await store.ApplyRelocationAsync(preview);
        check(store.GetAiJob(relocatedJob.Id) is {Skipped:1,Pending:0} && Scalar(store,"SELECT full_path FROM ai_job_items WHERE job_id=$id",relocatedJob.Id).StartsWith(movedRoot,StringComparison.Ordinal),
            "review: source relocation also tracks locator and invalidates pending analysis");
    }

    private static async Task NoOpsAndChunks(string area, Action<bool, string> check)
    {
        using var store = await Seed(area, "counts", 405);
        var files = Files(store);
        for (int i = 0; i < files.Count; i += 2) store.SetTags(files[i].FullPath, "keep");
        files = Files(store);
        var job = await Stage(store, files, AiSuggestionMode.TagsAndGroup, _ => Tags("keep"));
        var result = await store.ApplyAiJobItemsAsync(job, store.GetAiJobItems(job).Select(x => x.Ordinal).ToArray());
        check(result.Applied == 202 && result.Skipped == 203 && result.Conflicts.Count == 0 && !result.Cancelled, "review: mixed changes and no-ops count accurately across three chunks");
        check(store.GetAiJob(job) is { Applied: 202, Skipped: 203, Completed: 0 } && store.GetAiBatches().Single().ItemCount == 202, "review: queue state and undo count contain actual changes only");
        var undo = await store.UndoAiBatchAsync(result.BatchId!, privacyMode: false);
        check(undo.Restored == 202 && undo.Conflicts.Count == 0 && store.GetAiBatches().Count == 0 && Files(store).Count(x => x.Tags == "keep") == 203 && store.GetAiJob(job) is { Skipped: 405 }, "review: mixed chunk undo restores only changed rows");

        var file = Files(store).First(x => x.Tags == "keep");
        var manual = store.CreateFileGroup("existing-manual");
        store.AddToFileGroup(manual.Id, [file.FullPath]);
        file = Files(store).Single(x => x.FullPath == file.FullPath);
        var noOp = await Stage(store, [file], AiSuggestionMode.TagsAndGroup, _ => new(1, ["KEEP", "keep"], manual.Name, null, "stub", false));
        var noOpResult = await store.ApplyAiJobItemsAsync(noOp, [1]);
        check(noOpResult is { Applied: 0, Skipped: 1, BatchId: null } && noOpResult.Conflicts.Count == 0 && store.GetAiBatches().Count == 0 && Files(store).Single(x => x.FullPath == file.FullPath).Tags == "keep", "review: duplicate tags and existing membership create no batch or metadata change");
        var sameName = await Stage(store, [file], AiSuggestionMode.Rename, e => new(1, [], null, e.Name, "stub", false));
        var sameResult = await store.ApplyAiJobItemsAsync(sameName, [1]);
        check(sameResult is { Applied: 0, Skipped: 1, BatchId: null } && store.GetAiBatches().Count == 0, "review: identical filename is skipped without empty undo batch");
        check(store.GetFileGroups().Any(x => x.Id == manual.Id), "review: no-op preserves existing manual group");
    }

    private static async Task GroupOwnership(string area, Action<bool, string> check)
    {
        using var store = await Seed(area, "groups", 2);
        var files = Files(store);
        var hidden = store.CreateFileGroup("hidden-empty", true);
        var collision = await Stage(store, [files[0]], AiSuggestionMode.TagsAndGroup, _ => new(1, ["new"], hidden.Name, null, "stub", false));
        var conflict = await store.ApplyAiJobItemsAsync(collision, [1]);
        check(conflict.Applied == 0 && conflict.Skipped == 0 && conflict.BatchId is null && conflict.Conflicts.Count == 1 && !conflict.Conflicts[0].Contains(hidden.Name, StringComparison.Ordinal), "review: foreign-scope empty name collision is generic and does not disclose group name");
        check(Files(store).All(x => x.Tags.Length == 0) && store.GetGroupMemberships().Count == 0 && store.GetFileGroups().Count == 0 && store.GetFileGroups(true).Single() == hidden && store.GetAiBatches().Count == 0, "review: hidden collision rolls back tags, memberships, scope and undo metadata");

        foreach (string touch in new[] { "pristine", "rename", "manual-add-remove", "other-ai", "partial-conflict", "manual-existing" })
        {
            files = Files(store);
            string name = "group-" + touch;
            string? existing = touch == "manual-existing" ? store.CreateFileGroup(name).Id : null;
            var job = await Stage(store, touch == "partial-conflict" ? files : [files[0]], AiSuggestionMode.TagsAndGroup, _ => new(1, [], name, null, "stub", false));
            var apply = await store.ApplyAiJobItemsAsync(job, touch == "partial-conflict" ? [1, 2] : [1]);
            check(apply.Applied == (touch == "partial-conflict" ? 2 : 1) && apply.Conflicts.Count == 0, "review: group fixture applies " + touch);
            string id = store.GetFileGroups().Single(x => x.Name == name).Id;
            if (touch == "rename") store.RenameFileGroup(id, name + "-user");
            if (touch == "manual-add-remove") { store.AddToFileGroup(id, [files[1].FullPath]); store.RemoveFromFileGroup(id, [files[1].FullPath]); }
            string? otherBatch = null;
            if (touch == "other-ai")
            {
                var second = await Stage(store, [Files(store).Single(x => x.FullPath == files[1].FullPath)], AiSuggestionMode.TagsAndGroup, _ => new(1, [], name, null, "stub", false));
                otherBatch = (await store.ApplyAiJobItemsAsync(second, [1])).BatchId;
                var secondUndo = await store.UndoAiBatchAsync(otherBatch!, privacyMode: false);
                check(secondUndo.Restored == 1, "review: later AI use can undo its own membership");
            }
            if (touch == "partial-conflict") store.SetTags(files[0].FullPath, "user-edit");
            var undo = await store.UndoAiBatchAsync(apply.BatchId!, privacyMode: false);
            if (touch == "pristine") check(undo.Restored == 1 && !store.GetFileGroups().Any(x => x.Id == id), "review: pristine newly-created empty group removed on undo");
            else if (touch == "partial-conflict")
            {
                check(undo.Restored == 1 && undo.Conflicts.Count == 1 && store.GetFileGroups().Any(x => x.Id == id && x.FileCount == 1) && Files(store).Single(x => x.FullPath == files[0].FullPath).Tags == "user-edit" && store.GetAiBatches().Any(x => x.Id == apply.BatchId && x.ItemCount == 1), "review: partial undo restores safe item and preserves user metadata, group and unresolved undo record");
                store.SetTags(files[0].FullPath, "");
                await store.UndoAiBatchAsync(apply.BatchId!, privacyMode: false);
            }
            else check(undo.Restored == 1 && undo.Conflicts.Count == 0 && store.GetFileGroups().Any(x => x.Id == id && x.FileCount == 0) && (existing is null || existing == id), "review: undo preserves touched or pre-existing empty group " + touch);
        }
    }

    private static async Task MixedAndLegacyGroups(string area, Action<bool, string> check)
    {
        using var store = await Seed(area, "mixed-groups", 2);
        var ordinary = Files(store);
        string sourcePath = Path.Combine(area, "mixed-groups", "private-files");
        Directory.CreateDirectory(sourcePath);
        File.WriteAllText(Path.Combine(sourcePath, "generated-private.txt"), "Generated private fixture only.");
        var node = store.AddNode("generated-private-review");
        var source = store.AddSource(node.Id, sourcePath);
        await store.ScanSourceAsync(source.Id);
        store.SetSourcePrivate(source.Id, true);
        var privateFile = store.GetAllResults(new(PrivacyMode: true)).Single();
        var mixed = store.CreateFileGroup("mixed-visible");
        store.AddToFileGroup(mixed.Id, [ordinary[0].FullPath, privateFile.FullPath]);
        check(store.GetFileGroups().Single().FileCount == 1 && store.GetFileGroups(true).Single().FileCount == 1,
            "review: mixed group counts isolate each visible scope");
        var job = await Stage(store, [ordinary[1]], AiSuggestionMode.TagsAndGroup,
            _ => new(1, [], mixed.Name, null, "stub", false));
        var apply = await store.ApplyAiJobItemsAsync(job, [1]);
        check(apply.Applied == 1 && apply.Conflicts.Count == 0 && store.GetFileGroups().Single().Id == mixed.Id &&
            store.GetFileGroups().Single().FileCount == 2 && store.GetFileGroups(true).Single().FileCount == 1,
            "review: visible mixed group is reused while private membership count stays isolated");
        var undo = await store.UndoAiBatchAsync(apply.BatchId!, privacyMode: false);
        check(undo.Restored == 1 && undo.Conflicts.Count == 0 && store.GetFileGroups().Single().FileCount == 1 &&
            store.GetFileGroups(true).Single().FileCount == 1 &&
            store.GetGroupMemberships().Any(x => x.GroupId == mixed.Id && x.FullPath == privateFile.FullPath),
            "review: ordinary undo preserves original public and private mixed memberships");

        var target = store.PrepareAiTargets([privateFile]).Single();
        var legacy = await store.ApplyAiBatchAsync(AiSuggestionMode.TagsAndGroup,
            [new(target, ["new"], "legacy-private-created", null)]);
        var created = store.GetFileGroups(true).Single(x => x.Name == "legacy-private-created");
        check(created.IsPrivate && created.FileCount == 1 && store.GetFileGroups().All(x => x.Id != created.Id) &&
            store.GetAllResults(new()).All(x => x.Tags.Length == 0) &&
            store.GetAllResults(new(PrivacyMode: true)).Single().Tags == "new" &&
            store.GetAiBatches().All(x => x.Id != legacy.Id) && store.GetAiBatches(true).Any(x => x.Id == legacy.Id),
            "review: legacy batch infers private scope for group, metadata and undo history");
        var legacyUndo = await store.UndoAiBatchAsync(legacy.Id, privacyMode: true);
        check(legacyUndo.Restored == 1 && legacyUndo.Conflicts.Count == 0 &&
            store.GetFileGroups(true).All(x => x.Id != created.Id) &&
            store.GetAllResults(new(PrivacyMode: true)).Single().Tags.Length == 0 &&
            store.GetFileGroups(true).Single().Id == mixed.Id,
            "review: legacy private undo removes pristine new group and preserves mixed group");
    }

    private static async Task InvisibleRunner(string area, Action<bool, string> check)
    {
        using var store = await Seed(area, "runner", 1);
        var file = Files(store)[0];
        var job = store.CreateAiJob([file], AiSuggestionMode.TagsAndGroup, Options, Vocabulary, []);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int finalStates = 0;
        store.AiJobs.StateChanged += () => { if (!store.AiJobs.IsRunning && store.AiJobs.ActivePrivacyMode is null) Interlocked.Increment(ref finalStates); };
        var run = store.AiJobs.Start(job.Id, false, _ => new Fake(async (_, token) => { entered.TrySetResult(true); await release.Task.WaitAsync(token); return Tags("new"); }), Evidence);
        try
        {
            await entered.Task.WaitAsync(Deadline);
            check(store.AiJobs.IsRunning && store.AiJobs.ActivePrivacyMode == false, "review: runner exposes active ordinary scope");
            store.SetSourcePrivate(file.SourceId, true);
            check(store.GetAiJob(job.Id) is null && store.GetAiJobItems(job.Id).Count == 0, "review: scope change hides every active job item");
            release.TrySetResult(true);
            await run.WaitAsync(Deadline);
            check(finalStates >= 1 && !store.AiJobs.IsRunning && store.AiJobs.ActivePrivacyMode is null && AiJobRunner.ActiveSleepGuards == 0, "review: invisible job still emits completion state and releases sleep guard");
            check(store.GetAiJobs().Count == 0 && Files(store).Count == 0 && store.GetAllResults(new(PrivacyMode: true)).Single().Tags.Length == 0, "review: late model result never publishes private path or applies metadata");
        }
        finally { release.TrySetResult(true); store.AiJobs.Pause(); await run.WaitAsync(Deadline); }
    }

    private static async Task<LibraryStore> Seed(string area, string name, int count)
    {
        string source = Path.Combine(area, name, "files");
        Directory.CreateDirectory(source);
        for (int i = 0; i < count; i++) File.WriteAllText(Path.Combine(source, $"generated-{i:D4}.txt"), "Synthetic review fixture " + i);
        var store = new LibraryStore(Path.Combine(area, name, "data"));
        var node = store.AddNode("generated-review");
        var root = store.AddSource(node.Id, source);
        store.SetSourceAllowRecycle(root.Id, true);
        await store.ScanSourceAsync(root.Id);
        return store;
    }
    private static IReadOnlyList<FileItem> Files(LibraryStore store) => store.GetAllResults(new(Sort: "name"));
    private static async Task<string> Stage(LibraryStore store, IReadOnlyList<FileItem> files, AiSuggestionMode mode, Func<AiEvidence, AiSuggestion> suggest)
    {
        var job = store.CreateAiJob(files, mode, Options, Vocabulary, []);
        await store.AiJobs.Start(job.Id, false, _ => new Fake((e, _) => Task.FromResult(suggest(e))), Evidence).WaitAsync(Deadline);
        if (store.GetAiJob(job.Id)?.Completed != files.Count) throw new InvalidOperationException("Generated review fixture did not stage every item.");
        return job.Id;
    }
    private static AiSuggestion Tags(string tag) => new(1, [tag], null, null, "stub", false);
    private static Task<AiEvidence> Evidence(AiTarget target, AiServiceOptions _, CancellationToken token)
    { token.ThrowIfCancellationRequested(); return Task.FromResult(new AiEvidence(target.File.Name, "generated", target.File.Tags, "synthetic only")); }
    private static string Scalar(LibraryStore store, string sql, string id)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(store.DataDirectory, "library.db"), Mode = SqliteOpenMode.ReadOnly }.ToString());
        db.Open(); using var command = db.CreateCommand(); command.CommandText = sql; command.Parameters.AddWithValue("$id", id);
        return Convert.ToString(command.ExecuteScalar()) ?? "";
    }
    private sealed class Fake(Func<AiEvidence, CancellationToken, Task<AiSuggestion>> suggest) : IAiSuggestionService
    {
        public Task<IReadOnlyList<string>> GetModelsAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<string>>([Options.Model]);
        public async Task<IReadOnlyList<AiSuggestion>> SuggestAsync(AiSuggestionMode mode, AiVocabulary vocabulary, IReadOnlyList<string> tags, IReadOnlyList<AiEvidence> evidence, CancellationToken token)
        { if (evidence.Count != 1) throw new InvalidOperationException("One file per request required."); return [await suggest(evidence.Single(), token)]; }
    }
}
