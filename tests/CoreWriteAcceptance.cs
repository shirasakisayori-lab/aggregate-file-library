using FileLibrary.Core;
using Microsoft.Data.Sqlite;
using System.Runtime.InteropServices;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static class CoreWriteAcceptance
{
    public static async Task Run(string root)
    {
        await SchemaAndPermissions(root);
        await FileWrites(root);
        await ExcludedTransfers(root);
        await NativeRename(root);
        await ExternalRename(root);
        await AiUndo(root);
        await AiTargetRefresh(root);
    }

    private static async Task ExcludedTransfers(string root)
    {
        var area = Path.Combine(root, "write-exclusion");
        var sourceRoot = Directory.CreateDirectory(Path.Combine(area, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(sourceRoot, "destination")).FullName;
        var original = Path.Combine(sourceRoot, "retained.txt");
        File.WriteAllText(original, "synthetic write fixture");
        using var store = new LibraryStore(Path.Combine(area, "data"));
        var source = store.AddSource(store.AddNode("Writable parent").Id, sourceRoot, recursive: true);
        var target = store.AddSource(store.AddNode("Writable target").Id, destination);
        store.SetSourceAllowRecycle(source.Id, true);
        store.SetSourceAllowRecycle(target.Id, true);
        await store.ScanSourceAsync(source.Id);
        await store.ScanSourceAsync(target.Id);
        store.SetTags(original, "retained-tag");
        var selected = store.GetAllResults(new()).Single();
        var prepared = store.PrepareRecycleBatch([selected]);
        store.AddIndexExclusion(source.Id, destination);

        foreach (bool move in new[] { true, false })
        {
            var result = (await store.MoveOrCopyFilesAsync(prepared, destination, move)).Single();
            T.Eq(FileWriteStatus.Skipped, result.Status, "excluded target is rejected before the shell operation");
            T.True(File.Exists(original) && !Directory.EnumerateFileSystemEntries(destination).Any(),
                "rejected move or copy preserves the source and an empty destination");
            var indexed = store.GetAllResults(new()).Single();
            T.Eq(selected.Id, indexed.Id, "rejected transfer preserves the indexed row");
            T.Eq("retained-tag", indexed.Tags, "rejected transfer preserves the file tag");
        }
    }

    private static async Task NativeRename(string root)
    {
        var area = Path.Combine(root, "native-rename");
        var folder = Directory.CreateDirectory(Path.Combine(area, "files")).FullName;
        var original = Path.Combine(folder, "original.mp4");
        var renamed = Path.Combine(folder, "renamed.mp4");
        var conflict = Path.Combine(folder, "occupied.mp4");
        File.WriteAllText(original, "video fixture");
        File.WriteAllText(conflict, "destination fixture");
        using var store = new LibraryStore(Path.Combine(area, "data"));
        var source = store.AddSource(store.AddNode("Rename source").Id, folder, recursive: true);
        var overlap = store.AddSource(store.AddNode("Rename overlap").Id, folder);
        await store.ScanSourceAsync(source.Id);
        await store.ScanSourceAsync(overlap.Id);
        var group = store.CreateFileGroup("Rename group");
        store.SetTags(original, "rename-tag");
        store.SetVideoState(original, favorite: true, watchState: "ToWatch");
        store.SetCoverSeconds(original, 12.5);
        store.AddToFileGroup(group.Id, [original]);
        using (var db = Connect(store.DatabasePath))
        using (var command = db.CreateCommand())
        {
            command.CommandText = "INSERT INTO video_info(path_key,size,modified,status) VALUES($key,12,'fixture','Ready')";
            command.Parameters.AddWithValue("$key", original.ToUpperInvariant());
            command.ExecuteNonQuery();
        }
        var item = store.PrepareRecycleBatch(store.Search(new(Query: "original.mp4")).Items).Single();
        T.Eq(2, item.Sources.Count, "rename review includes overlapping sources");
        var denied = await store.RenameFileAsync(item, "renamed.mp4");
        T.Eq(FileWriteStatus.Skipped, denied.Status, "rename requires write permission");
        T.True(File.Exists(original) && !File.Exists(renamed), "denied rename leaves disk intact");
        var partial = await store.RenameFileAsync(item, "renamed.mp4", [source.Id]);
        T.Eq(FileWriteStatus.Skipped, partial.Status, "one approved overlapping source is insufficient");
        T.True(File.Exists(original), "partial approval leaves original file");
        var occupied = await store.RenameFileAsync(item, "occupied.mp4", [overlap.Id]);
        T.Eq(FileWriteStatus.Skipped, occupied.Status, "rename refuses an existing destination");
        T.Eq("destination fixture", File.ReadAllText(conflict), "conflict does not replace destination");
        var illegalRejected = false;
        try { await store.RenameFileAsync(item, "CON.mp4"); }
        catch (ArgumentException) { illegalRejected = true; }
        T.True(illegalRejected, "reserved Windows device name is rejected");
        illegalRejected = false;
        try { await store.RenameFileAsync(item, "sub\\renamed.mp4"); }
        catch (ArgumentException) { illegalRejected = true; }
        T.True(illegalRejected, "rename rejects path separators");

        var result = await store.RenameFileAsync(item, "renamed.mp4");
        T.Eq(FileWriteStatus.Succeeded, result.Status, "approved rename succeeds");
        T.Eq(renamed, result.NewPath, "rename receipt reports destination path");
        T.True(!File.Exists(original) && File.Exists(renamed), "rename moves the file in its own directory");
        T.Eq("video fixture", File.ReadAllText(renamed), "rename preserves file bytes");
        T.Eq(0, store.Search(new(Query: "original.mp4")).Total, "old name leaves search index");
        var matches = store.Search(new(Query: "renamed.mp4"));
        T.Eq(1, matches.Total, "overlapping indexes still deduplicate renamed file");
        var indexed = matches.Items.Single();
        T.Eq(renamed, indexed.FullPath, "search points to renamed path");
        T.Eq(item.File.Identity, indexed.Identity, "rename preserves file identity");
        T.Eq("rename-tag", indexed.Tags, "rename preserves tags");
        T.True(indexed.Favorite, "rename preserves favorite");
        T.Eq("ToWatch", indexed.WatchState, "rename preserves watch state");
        T.Eq(12.5, indexed.CoverSeconds, "rename preserves cover time");
        T.True(store.GetGroupMemberships().Any(x => x.GroupId == group.Id && x.FullPath == renamed), "rename preserves group membership");
        T.True(!store.GetGroupMemberships().Any(x => x.FullPath == original), "rename removes old group path");
        T.Eq(1, store.Search(new(GroupId: group.Id)).Total, "renamed file remains in group lookup");
        T.Eq(1, store.Search(new(TagFilter: "rename-tag")).Total, "renamed file remains in tag lookup");
        T.Eq(1, store.Search(new(FavoritesOnly: true)).Total, "renamed file remains in favorite lookup");
        T.Eq(1L, Scalar(store.DatabasePath, "SELECT count(*) FROM video_info WHERE path_key='" + renamed.ToUpperInvariant().Replace("'", "''") + "' AND status='Ready'"),
            "rename migrates video metadata row");
        T.Eq(0L, Scalar(store.DatabasePath, "SELECT count(*) FROM entries WHERE path_key='" + original.ToUpperInvariant().Replace("'", "''") + "'"),
            "rename removes all old overlapping entries");

        var caseOriginal = Path.Combine(folder, "case-name.txt");
        File.WriteAllText(caseOriginal, "case fixture");
        await store.ScanSourceAsync(source.Id);
        await store.ScanSourceAsync(overlap.Id);
        var caseItem = store.PrepareRecycleBatch(store.Search(new(Query: "case-name.txt")).Items).Single();
        var caseResult = await store.RenameFileAsync(caseItem, "CASE-NAME.txt");
        T.Eq(FileWriteStatus.Succeeded, caseResult.Status, "case-only rename succeeds");
        T.Eq("CASE-NAME.txt", Directory.EnumerateFiles(folder).Select(Path.GetFileName)
            .Single(name => string.Equals(name, "case-name.txt", StringComparison.OrdinalIgnoreCase)),
            "filesystem enumeration reflects requested case");
        T.Eq("CASE-NAME.txt", store.Search(new(Query: "CASE-NAME.txt")).Items.Single().Name,
            "search reflects requested case");

        var stalePath = Path.Combine(folder, "stale.txt");
        File.WriteAllText(stalePath, "oldbytes");
        await store.ScanSourceAsync(source.Id);
        await store.ScanSourceAsync(overlap.Id);
        var stale = store.PrepareRecycleBatch(store.Search(new(Query: "stale.txt")).Items).Single();
        var replacement = Path.Combine(area, "replacement.txt");
        File.WriteAllText(replacement, "newbytes");
        File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(stalePath));
        File.Move(replacement, stalePath, overwrite: true);
        var staleResult = await store.RenameFileAsync(stale, "stale-renamed.txt");
        T.Eq(FileWriteStatus.Skipped, staleResult.Status, "stale identity rejects rename despite matching size and time");
        T.True(File.Exists(stalePath) && !File.Exists(Path.Combine(folder, "stale-renamed.txt")), "stale rename leaves replacement in place");

        var audioFolder = Directory.CreateDirectory(Path.Combine(folder, "audio-nested")).FullName;
        var audioPath = Path.Combine(audioFolder, "audio.mp3");
        var unmonitored = store.AddSource(store.AddNode("Nested").Id, audioFolder);
        store.SetAudioInboxSource(source.Id, enabled: true, folderSync: true);
        await store.ScanSourceAsync(source.Id);
        File.WriteAllText(audioPath, "audio fixture");
        await store.ScanSourceAsync(source.Id);
        await store.ScanSourceAsync(overlap.Id);
        await store.ScanSourceAsync(unmonitored.Id);
        var inbox = store.GetAudioInboxEntries(includeHistory: true).Single(x => x.FullPath == audioPath);
        var audioItem = store.PrepareRecycleBatch(store.Search(new(Query: "audio.mp3")).Items).Single();
        var audioResult = await store.RenameFileAsync(audioItem, "audio-renamed.mp3", [unmonitored.Id]);
        T.Eq(FileWriteStatus.Succeeded, audioResult.Status, "audio rename succeeds");
        var migrated = store.GetAudioInboxEntries(includeHistory: true).Single(x => x.Id == inbox.Id);
        T.Eq(Path.Combine(audioFolder, "audio-renamed.mp3"), migrated.FullPath, "audio inbox association follows rename");
        T.Eq(inbox.Identity, migrated.Identity, "audio inbox retains identity");
        T.Eq(inbox.SourceId, migrated.SourceId, "same-folder rename retains the tracked audio source across overlaps");
    }

    private static async Task SchemaAndPermissions(string root)
    {
        var area = Path.Combine(root, "write-migration");
        var folder = Directory.CreateDirectory(Path.Combine(area, "files")).FullName;
        var file = Path.Combine(folder, "old.txt");
        File.WriteAllText(file, "old");
        var data = Path.Combine(area, "data");
        string sourceId;
        using (var store = new LibraryStore(data))
        {
            sourceId = store.AddSource(store.AddNode("Migration").Id, folder).Id;
            await store.ScanSourceAsync(sourceId);
        }
        var dbPath = Path.Combine(data, "library.db");
        using (var db = Connect(dbPath))
        using (var command = db.CreateCommand())
        {
            command.CommandText = PersonMigrationFixture.RemoveV8Objects + "DROP TABLE ai_batch_job_items; DROP TABLE ai_batch_created_groups; DROP TABLE ai_batch_items; DROP TABLE ai_batches; ALTER TABLE sources DROP COLUMN allow_recycle; PRAGMA user_version=5;";
            command.ExecuteNonQuery();
        }
        using (var store = new LibraryStore(data))
        {
            T.Eq(9L, Scalar(dbPath, "PRAGMA user_version"), "schema 5 migrates to 9");
            T.True(!store.GetSources().Single().AllowRecycle, "migrated source defaults read only");
            T.Eq(0L, Scalar(dbPath, "SELECT count(*) FROM sources WHERE allow_recycle=1"), "migration adds disabled write permission");
            T.Eq(1L, Scalar(dbPath, "SELECT count(*) FROM sqlite_master WHERE name='ai_batches'"), "schema 8 AI batch table");
            var backup = Directory.GetFiles(Path.Combine(data, "backups"), "*before-v8*.db").Single();
            T.Eq(5L, Scalar(backup, "PRAGMA user_version"), "backup retains schema 5");
            T.Eq(0L, Scalar(backup, "SELECT count(*) FROM pragma_table_info('sources') WHERE name='allow_recycle'"), "backup retains old columns");
            T.Eq(1L, Scalar(backup, "SELECT count(*) FROM entries"), "backup retains source index");
            store.SetSourceAllowRecycle(sourceId, true);
            var config = Path.Combine(area, "config.json");
            store.ExportConfig(config);
            using var imported = new LibraryStore(Path.Combine(area, "imported"));
            imported.ImportConfig(config);
            T.True(!imported.GetSources().Single().AllowRecycle, "config import defaults source to read only");
        }
        using (var reopened = new LibraryStore(data))
            T.Eq(1, Directory.GetFiles(Path.Combine(data, "backups"), "*before-v8*.db").Length, "schema 8 reopen creates no extra upgrade backup");
    }

    private static async Task FileWrites(string root)
    {
        var area = Path.Combine(root, "write-files");
        var sourceFolder = Directory.CreateDirectory(Path.Combine(area, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(sourceFolder, "destination")).FullName;
        var original = Path.Combine(sourceFolder, "move.txt");
        var copied = Path.Combine(sourceFolder, "copy.txt");
        File.WriteAllText(original, "move bytes");
        File.WriteAllText(copied, "copy bytes");
        var data = Path.Combine(area, "data");
        using var store = new LibraryStore(data);
        var source = store.AddSource(store.AddNode("Source").Id, sourceFolder, recursive: true);
        var overlap = store.AddSource(store.AddNode("Overlap").Id, sourceFolder, recursive: true);
        await store.ScanSourceAsync(source.Id);
        await store.ScanSourceAsync(overlap.Id);
        var group = store.CreateFileGroup("Keep");
        store.AddToFileGroup(group.Id, [original]);
        store.SetTags(original, "keep");
        store.SetFavorite([original], true);
        var selected = store.Search(new(Query: "move.txt")).Items.Single();
        var prepared = store.PrepareRecycleBatch([selected, selected]);
        T.Eq(1, prepared.Count, "overlapping selection deduplicates path");
        T.Eq(2, prepared.Single().Sources.Count, "write review includes both overlapping sources");
        var refused = await store.MoveOrCopyFilesAsync(prepared, destination, move: true);
        T.Eq(FileWriteStatus.Skipped, refused.Single().Status, "read only source blocks move");
        T.True(File.Exists(original), "rejected move retains file");
        store.SetSourceAllowRecycle(source.Id, true);
        var partial = await store.MoveOrCopyFilesAsync(prepared, destination, move: true);
        T.Eq(FileWriteStatus.Skipped, partial.Single().Status, "overlap enforces permission intersection");
        store.SetSourceAllowRecycle(overlap.Id, true);
        var moved = await store.MoveOrCopyFilesAsync(prepared, destination, move: true);
        var target = Path.Combine(destination, "move.txt");
        T.Eq(FileWriteStatus.Succeeded, moved.Single().Status, "authorized move succeeds");
        T.True(!File.Exists(original) && File.Exists(target), "move changes exact path");
        T.Eq(1, store.Search(new(Query: "move.txt")).Total, "moved path remains deduplicated across sources");
        T.Eq(target, store.Search(new(Query: "move.txt")).Items.Single().FullPath, "index follows move");
        T.Eq("keep", store.Search(new(Query: "move.txt")).Items.Single().Tags, "move carries tags");
        T.True(store.Search(new(Query: "move.txt")).Items.Single().Favorite, "move carries favorite");
        T.True(store.GetGroupMemberships().Any(x => x.GroupId == group.Id && x.FullPath == target), "move carries group");
        T.Eq(0L, Scalar(store.DatabasePath, "SELECT count(*) FROM entries WHERE path_key='" + original.ToUpperInvariant().Replace("'", "''") + "'"), "move removes all old overlapping rows");

        var copyItem = store.PrepareRecycleBatch(store.Search(new(Query: "copy.txt")).Items);
        var copyResults = await store.MoveOrCopyFilesAsync(copyItem, destination, move: false);
        T.Eq(FileWriteStatus.Succeeded, copyResults.Single().Status, "copy succeeds");
        T.True(File.Exists(copied) && File.Exists(Path.Combine(destination, "copy.txt")), "copy retains source and creates destination");
        T.Eq(2, store.Search(new(Query: "copy.txt")).Total, "copy indexes independent destination");

        var stale = store.PrepareRecycleBatch(store.Search(new(Query: "copy.txt", FolderRelativePath: "destination")).Items);
        var replaced = Path.Combine(area, "replacement.txt");
        File.WriteAllText(replaced, "otherbytes");
        var stamp = File.GetLastWriteTimeUtc(stale.Single().File.Path);
        File.SetLastWriteTimeUtc(replaced, stamp);
        File.Move(replaced, stale.Single().File.Path, overwrite: true);
        T.Eq(stale.Single().File.Size, new FileInfo(stale.Single().File.Path).Length, "replacement preserves size fixture");
        T.Eq(stamp, File.GetLastWriteTimeUtc(stale.Single().File.Path), "replacement preserves timestamp fixture");
        var staleResult = await store.MoveOrCopyFilesAsync(stale, sourceFolder, move: true);
        T.Eq(FileWriteStatus.Skipped, staleResult.Single().Status, "same size and timestamp cannot bypass identity check");
        T.True(File.Exists(stale.Single().File.Path), "TOCTOU skip retains replacement");

        var retired = Path.Combine(sourceFolder, "retired.txt");
        var externalDir = Directory.CreateDirectory(Path.Combine(area, "external")).FullName;
        var incoming = Path.Combine(externalDir, "retired.txt");
        File.WriteAllText(retired, "old indexed bytes");
        await store.ScanSourceAsync(source.Id);
        await store.ScanSourceAsync(overlap.Id);
        File.Delete(retired);
        await store.ScanSourceAsync(source.Id);
        await store.ScanSourceAsync(overlap.Id);
        T.Eq(0, store.Search(new(Query: "retired.txt")).Total, "deleted no-state destination leaves search index");
        T.Eq(1L, Scalar(store.DatabasePath,
            "SELECT count(*) FROM file_identity WHERE path_key='" + retired.ToUpperInvariant().Replace("'", "''") + "'"),
            "deleted destination retains only scan identity cache");
        File.WriteAllText(incoming, "external replacement bytes");
        var external = store.PrepareExternalFiles([incoming]);
        var copiedBack = await store.MoveOrCopyFilesAsync(external, sourceFolder, move: false);
        T.Eq(FileWriteStatus.Succeeded, copiedBack.Single().Status,
            "explicit copy can reuse deleted basename with only identity cache");
        T.Eq("external replacement bytes", File.ReadAllText(retired), "copy wrote requested external bytes");
        T.Eq(1, store.Search(new(Query: "retired.txt")).Total, "reused basename indexed across overlapping sources");

        var reuseSource = Path.Combine(sourceFolder, "reuse.txt");
        var reuseTarget = Path.Combine(destination, "reuse.txt");
        File.WriteAllText(reuseSource, "source with tags and cached media");
        File.WriteAllText(reuseTarget, "old destination bytes");
        await store.ScanSourceAsync(source.Id);
        await store.ScanSourceAsync(overlap.Id);
        store.SetTags(reuseSource, "remain");
        store.SetTags(reuseTarget, "");
        File.Delete(reuseTarget);
        await store.ScanSourceAsync(source.Id);
        await store.ScanSourceAsync(overlap.Id);
        using (var db = Connect(store.DatabasePath))
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO video_info(path_key,size,modified,status) VALUES($old,10,'synthetic','Ready');
                INSERT INTO video_info(path_key,size,modified,status) VALUES($next,20,'synthetic','Invalid');
                """;
            command.Parameters.AddWithValue("$old", reuseSource.ToUpperInvariant());
            command.Parameters.AddWithValue("$next", reuseTarget.ToUpperInvariant());
            command.ExecuteNonQuery();
        }
        var reuse = await store.MoveOrCopyFilesAsync(store.PrepareRecycleBatch(store.Search(new(Query: "reuse.txt")).Items),
            destination, move: true);
        T.Eq(FileWriteStatus.Succeeded, reuse.Single().Status, "move reuses target with stale video cache and cleared tags");
        T.True(!File.Exists(reuseSource) && File.Exists(reuseTarget), "move occupies exact target even with stale database rows");
        T.Eq("remain", store.Search(new(Query: "reuse.txt")).Items.Single().Tags, "move preserves real source tags at reused destination");
        T.Eq(1L, Scalar(store.DatabasePath, "SELECT count(*) FROM video_info WHERE size=10 AND status='Ready'"),
            "move preserves source media row after removing target cache");
    }

    private static async Task ExternalRename(string root)
    {
        var area = Path.Combine(root, "external-rename");
        var folder = Directory.CreateDirectory(Path.Combine(area, "files")).FullName;
        var original = Path.Combine(folder, "original.txt");
        var renamed = Path.Combine(folder, "renamed.txt");
        File.WriteAllText(original, "identity");
        using var store = new LibraryStore(Path.Combine(area, "data"));
        var source = store.AddSource(store.AddNode("Rename").Id, folder);
        await store.ScanSourceAsync(source.Id);
        var group = store.CreateFileGroup("Retained");
        store.SetTags(original, "rename-tag");
        store.AddToFileGroup(group.Id, [original]);
        store.SetFavorite([original], true);
        File.Move(original, renamed);
        await store.ScanSourceAsync(source.Id);
        var result = store.Search(new(Query: "renamed.txt")).Items.Single();
        T.Eq("rename-tag", result.Tags, "same volume rename relinks tags");
        T.True(result.Favorite, "same volume rename relinks favorite");
        T.True(store.GetGroupMemberships().Any(x => x.GroupId == group.Id && x.FullPath == renamed), "same volume rename relinks group");
        T.True(!store.GetGroupMemberships().Any(x => x.FullPath == original), "relink removes old group path");

        var oldConflict = Path.Combine(folder, "old-conflict.txt");
        var destinationConflict = Path.Combine(folder, "destination-conflict.txt");
        File.WriteAllText(oldConflict, "old conflict");
        File.WriteAllText(destinationConflict, "existing association");
        await store.ScanSourceAsync(source.Id);
        store.SetTags(oldConflict, "old-tag");
        store.SetTags(destinationConflict, "destination-tag");
        File.Delete(destinationConflict);
        File.Move(oldConflict, destinationConflict);
        await store.ScanSourceAsync(source.Id);
        T.Eq("destination-tag", store.Search(new(Query: "destination-conflict.txt")).Items.Single().Tags,
            "existing destination association blocks auto relink overwrite");
        T.Eq(1L, Scalar(store.DatabasePath,
            "SELECT count(*) FROM file_tags WHERE path_key='" + oldConflict.ToUpperInvariant().Replace("'", "''") + "'"),
            "conflicted old association remains available for review");

        var linkA = Path.Combine(folder, "link-a.txt");
        var linkB = Path.Combine(folder, "link-b.txt");
        var linkRenamed = Path.Combine(folder, "link-renamed.txt");
        File.WriteAllText(linkA, "linked bytes");
        T.True(CreateHardLink(linkB, linkA, IntPtr.Zero), "hardlink fixture created");
        await store.ScanSourceAsync(source.Id);
        store.SetTags(linkA, "link-tag");
        File.Move(linkA, linkRenamed);
        await store.ScanSourceAsync(source.Id);
        T.Eq("", store.Search(new(Query: "link-renamed.txt")).Items.Single().Tags,
            "ambiguous hardlink identity cannot auto relink");
        T.Eq(1L, Scalar(store.DatabasePath,
            "SELECT count(*) FROM file_tags WHERE path_key='" + linkA.ToUpperInvariant().Replace("'", "''") + "'"),
            "ambiguous hardlink retains original association");
    }

    private static async Task AiUndo(string root)
    {
        var area = Path.Combine(root, "ai-cas");
        var folder = Directory.CreateDirectory(Path.Combine(area, "files")).FullName;
        var first = Path.Combine(folder, "first.txt");
        var second = Path.Combine(folder, "second.txt");
        File.WriteAllText(first, "one");
        File.WriteAllText(second, "two");
        var data = Path.Combine(area, "data");
        string batchId;
        using (var store = new LibraryStore(data))
        {
            var source = store.AddSource(store.AddNode("AI").Id, folder);
            await store.ScanSourceAsync(source.Id);
            var targets = store.PrepareAiTargets(store.Search(new()).Items);
            var edits = targets.Select(t => new AiReviewedEdit(t, ["ai-tag"], "AI group", null)).ToArray();
            var batch = await store.ApplyAiBatchAsync(AiSuggestionMode.TagsAndGroup, edits);
            batchId = batch.Id;
            T.Eq(2, batch.ItemCount, "AI applies two reviewed edits");
            T.Eq(2, store.Search(new(TagFilter: "ai-tag")).Total, "AI tags become searchable");
            T.Eq(2, store.GetGroupMemberships().Count, "AI group applies to both files");
            store.SetTags(second, "manual");
        }
        using (var store = new LibraryStore(data))
        {
            T.True(store.GetAiBatches().Any(b => b.Id == batchId), "AI batch survives restart");
            var undo = await store.UndoAiBatchAsync(batchId);
            T.Eq(1, undo.Restored, "CAS restores untouched AI item");
            T.Eq(1, undo.Conflicts.Count, "CAS reports later manual edit");
            T.Eq("", store.Search(new(Query: "first.txt")).Items.Single().Tags, "undo restores original tags");
            T.Eq("manual", store.Search(new(Query: "second.txt")).Items.Single().Tags, "undo preserves manual tags");
            T.Eq(1, store.GetGroupMemberships().Count, "undo preserves conflicted group membership");
            store.SetSourceAllowRecycle(store.GetSources().Single().Id, true);
            var target = store.PrepareAiTargets(store.Search(new(Query: "first.txt")).Items).Single();
            var renamed = Path.Combine(folder, "first-renamed.txt");
            var batch = await store.ApplyAiBatchAsync(AiSuggestionMode.Rename,
                [new(target, [], null, Path.GetFileName(renamed))]);
            T.True(File.Exists(renamed) && !File.Exists(first), "reviewed rename moves file");
            T.Eq(1, (await store.UndoAiBatchAsync(batch.Id)).Restored, "rename CAS undo succeeds");
            T.True(File.Exists(first) && !File.Exists(renamed), "rename undo restores path");
        }
    }

    private static async Task AiTargetRefresh(string root)
    {
        var area = Path.Combine(root, "ai-target-refresh");
        var folder = Directory.CreateDirectory(Path.Combine(area, "files")).FullName;
        var file = Path.Combine(folder, "edited.txt");
        File.WriteAllText(file, "unchanged file bytes");
        using var store = new LibraryStore(Path.Combine(area, "data"));
        var source = store.AddSource(store.AddNode("AI refresh").Id, folder);
        await store.ScanSourceAsync(source.Id);
        var oldItem = store.Search(new()).Items.Single();
        var preparedBeforeEdit = store.PrepareAiTargets([oldItem]).Single();
        store.SetTags(file, "manual-before");
        var staleRejected = false;
        try
        {
            await store.ApplyAiBatchAsync(AiSuggestionMode.TagsAndGroup,
                [new(preparedBeforeEdit, ["ai-tag"], null, null)]);
        }
        catch (IOException) { staleRejected = true; }
        T.True(staleRejected, "AI apply CAS rejects tag edit after preparation");
        T.Eq("manual-before", store.Search(new()).Items.Single().Tags, "rejected AI apply preserves manual tag");

        var refreshed = store.PrepareAiTargets([oldItem]).Single();
        T.Eq("manual-before", refreshed.File.Tags, "preparing stale FileItem rereads current tags");
        var batch = await store.ApplyAiBatchAsync(AiSuggestionMode.TagsAndGroup,
            [new(refreshed, ["ai-tag"], null, null)]);
        var reopened = store.PrepareAiTargets([oldItem]).Single();
        T.Eq(store.Search(new()).Items.Single().Tags, reopened.File.Tags,
            "reopening AI with old FileItem sees tags from completed batch");
        store.SetTags(file, "manual-after");
        var undo = await store.UndoAiBatchAsync(batch.Id);
        T.Eq(0, undo.Restored, "AI undo CAS does not overwrite edit after batch");
        T.Eq(1, undo.Conflicts.Count, "AI undo reports post-batch edit conflict");
        T.Eq("manual-after", store.Search(new()).Items.Single().Tags, "manual post-batch tag remains");
    }

    private static SqliteConnection Connect(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private static long Scalar(string path, string sql)
    {
        using var db = Connect(path);
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFile, string existingFile, IntPtr securityAttributes);
}
