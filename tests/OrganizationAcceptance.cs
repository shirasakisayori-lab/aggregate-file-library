using System.Text.Json.Nodes;
using FileLibrary.Core;
using Microsoft.Data.Sqlite;

static class OrganizationAcceptance
{
    public static async Task Run(string root)
    {
        var area = Directory.CreateDirectory(Path.Combine(root, "organization")).FullName;
        await GroupsAndTags(area);
        await Migration(area);
        await Relocation(area);
    }

    private static async Task GroupsAndTags(string area)
    {
        var folder = Directory.CreateDirectory(Path.Combine(area, "files")).FullName;
        var otherFolder = Directory.CreateDirectory(Path.Combine(area, "other")).FullName;
        var data = Path.Combine(area, "database");
        var files = Enumerable.Range(1, 205).Select(i => Path.Combine(folder, $"Item{i}.txt")).ToArray();
        foreach (var file in files) File.WriteAllText(file, "original " + Path.GetFileName(file));
        var filenameOnly = Path.Combine(folder, "Travel blue sky.txt");
        var substring = Path.Combine(folder, "substring.txt");
        var untagged = Path.Combine(folder, "untagged.jpg");
        var other = Path.Combine(otherFolder, "other.txt");
        foreach (var file in new[] { filenameOnly, substring, untagged, other }) File.WriteAllText(file, "unchanged");
        var originals = files.Concat([filenameOnly, substring, untagged, other]).ToDictionary(p => p, File.ReadAllBytes);
        string groupId, smartId, sourceId;
        using (var store = new LibraryStore(data))
        {
            var node = store.AddNode("Organization");
            var source = store.AddSource(node.Id, folder, "Primary", recursive: true);
            sourceId = source.Id;
            var overlap = store.AddSource(store.AddNode("Overlapping category").Id, folder, "Overlap", recursive: true);
            var second = store.AddSource(node.Id, otherFolder, "Other");
            await store.ScanSourceAsync(source.Id);
            await store.ScanSourceAsync(overlap.Id);
            await store.ScanSourceAsync(second.Id);
            var group = store.CreateFileGroup("Collection");
            groupId = group.Id;
            var another = store.CreateFileGroup("Another");
            Invalid(() => store.CreateFileGroup("ＣＯＬＬＥＣＴＩＯＮ"), "normalized duplicate group name rejected");
            Invalid(() => store.RenameFileGroup(another.Id, "COLLECTION"), "rename duplicate group rejected");
            T.Eq("Another", store.GetFileGroups().Single(g => g.Id == another.Id).Name, "failed rename preserves name");
            store.RenameFileGroup(group.Id, "Chosen files");
            T.Eq(205, store.AddToFileGroup(group.Id, files.Concat([files[0]])), "group add deduplicates batch and overlapping indexes");
            T.Eq(0, store.AddToFileGroup(group.Id, files), "group add idempotent");
            T.Eq(1, store.AddToFileGroup(another.Id, [files[0]]), "file may belong to multiple groups");
            T.Eq(205, store.GetFileGroups().Single(g => g.Id == group.Id).FileCount, "group counts distinct visible paths");
            Invalid(() => store.AddToFileGroup(group.Id, [other, Path.Combine(area, "unknown.txt")]), "mixed known and unknown add rejected");
            Invalid(() => store.AddToFileGroup(group.Id, ["relative.txt"]), "relative member rejected");
            T.Eq(205, store.Search(new(GroupId: group.Id)).Total, "failed batch rolls back earlier valid member");
            T.True(!store.GetGroupMemberships().Any(m => m.GroupId == group.Id && m.FullPath == other), "failed batch leaves no membership");
            foreach (var path in files) store.SetTags(path, "ＴＲＡＶＥＬ, Blue Sky, Alpha");
            store.SetTags(substring, "traveler, blue sky extended");
            store.SetTags(other, "travel, blue sky");
            T.Eq(206, store.Search(new(TagFilter: "travel")).Total, "tag exact normalized match excludes filename and substring");
            T.Eq(0, store.Search(new(TagFilter: "blue")).Total, "multiword tag does not split on spaces");
            T.Eq(206, store.Search(new(TagFilter: "TRAVEL;BLUE SKY")).Total, "semicolon tag AND and case normalization");
            T.Eq(205, store.Search(new(TagFilter: "travel,alpha")).Total, "comma tag AND");
            T.Eq(0, store.Search(new(TagFilter: "travel,missing")).Total, "missing AND tag yields empty");
            T.Eq(2, store.Search(new(UntaggedOnly: true)).Total, "untagged means no complete tag tokens");
            T.Eq(0, store.Search(new(TagFilter: "travel", UntaggedOnly: true)).Total, "tag and untagged intersection empty");
            var request = new SearchRequest(Query: "Item", GroupId: group.Id, TagFilter: "travel;blue sky", SourceId: source.Id,
                NodeId: node.Id, Kind: "document", Extension: ".txt", Sort: "name", Limit: 200);
            var page = store.Search(request);
            var tail = store.Search(request with { Offset = 200 });
            T.Eq(205, page.Total, "group source query kind and tag intersection total");
            T.Eq(200, page.Items.Count, "group page 200");
            T.Eq(5, tail.Items.Count, "group page tail");
            T.True(page.Items.Concat(tail.Items).Select(f => f.FullPath).SequenceEqual(files), "natural order and no duplicate at 200 boundary");
            T.Eq(205, store.GetAllResults(request with { Offset = 200 }).Count, "whole group results ignore page offset");
            T.Eq(0, store.Search(request with { SourceId = second.Id }).Total, "group source intersection does not leak other source");
            var smart = store.SaveSearch("Smart", request with { Offset = 200 });
            smartId = smart.Id;
            store.RenameSavedSearch(smart.Id, "Travel documents");
            T.Eq("Travel documents", store.GetSavedSearches().Single().Name, "smart list rename");
            T.Eq(0, store.GetSavedSearches().Single().Request.Offset, "smart list resets paging");
            store.EditTags([files[0]], "Alpha", remove: true);
            T.Eq(204, store.Search(new(GroupId: group.Id, TagFilter: "alpha")).Total, "batch tag remove refreshes exact tokens");
            store.EditTags([files[0]], "Alpha", remove: false);
            T.Eq(205, store.Search(new(GroupId: group.Id, TagFilter: "alpha")).Total, "batch tag add refreshes exact tokens");
            var longTag = new string('x', 1000);
            store.SetTags(files[1], longTag);
            Invalid(() => store.EditTags([files[0], files[1]], "rollback-marker", remove: false), "tag batch overflow rejected");
            T.Eq(0, store.Search(new(TagFilter: "rollback-marker")).Total, "tag batch rollback includes token table");
            T.Eq(1, store.Search(new(TagFilter: longTag)).Total, "tag rollback preserves earlier tokens");
            store.SetTags(files[1], "travel, blue sky, alpha");

            var hidden = folder + "-offline";
            Directory.Move(folder, hidden);
            T.Eq("Offline", (await store.ScanSourceAsync(source.Id)).Status, "group source offline");
            T.Eq("Offline", (await store.ScanSourceAsync(overlap.Id)).Status, "group overlap offline");
            T.Eq(205, store.Search(new(GroupId: group.Id)).Total, "offline keeps group results");
            T.Eq(1, store.AddToFileGroup(another.Id, [files[1]]), "offline indexed path can join group");
            Directory.Move(hidden, folder);
            using (var cancel = new CancellationTokenSource())
            {
                cancel.Cancel();
                try { await store.ScanSourceAsync(source.Id, cancellationToken: cancel.Token); } catch (OperationCanceledException) { }
            }
            T.Eq(205, store.Search(new(GroupId: group.Id)).Total, "canceled scan keeps group index");
            File.Delete(files[0]);
            await store.ScanSourceAsync(source.Id);
            T.Eq(205, store.Search(new(GroupId: group.Id)).Total, "other indexed overlap keeps member visible");
            await store.ScanSourceAsync(overlap.Id);
            T.Eq(204, store.Search(new(GroupId: group.Id)).Total, "complete successful scans hide deleted member");
            T.Eq(205, store.GetGroupMemberships().Count(m => m.GroupId == group.Id), "deleted file keeps path association");
            File.WriteAllBytes(files[0], originals[files[0]]);
            await store.ScanSourceAsync(source.Id);
            T.Eq(205, store.Search(new(GroupId: group.Id)).Total, "reindex original path restores membership");
            T.Eq(205, store.Search(new(GroupId: group.Id, TagFilter: "alpha")).Total, "reindex original path restores exact tags");

            await ConfigRoundtrip(store, area, group.Id, smart.Id, source.Id);
            var created = Path.Combine(folder, "created.txt");
            var renamed = Path.Combine(folder, "renamed.txt");
            File.WriteAllText(created, "new source content");
            await store.ScanSourceAsync(source.Id);
            T.Eq(1, store.Search(new(SourceId: source.Id, Query: "created")).Total, "source create indexed");
            store.AddToFileGroup(another.Id, [created]);
            File.WriteAllText(created, "updated and longer source content");
            await store.ScanSourceAsync(source.Id);
            T.Eq(new FileInfo(created).Length, store.Search(new(SourceId: source.Id, Query: "created")).Items.Single().Size, "source modification updates indexed size");
            File.Move(created, renamed);
            await store.ScanSourceAsync(source.Id);
            T.Eq(0, store.Search(new(SourceId: source.Id, Query: "created")).Total, "source rename removes old indexed name");
            T.Eq(1, store.Search(new(SourceId: source.Id, Query: "renamed")).Total, "source rename indexes new name");
            T.Eq(1, store.Search(new(GroupId: another.Id, Query: "renamed")).Total, "physical same-volume rename relinks group membership");
            T.True(store.GetGroupMemberships().Any(m => m.GroupId == another.Id && m.FullPath == renamed), "physical rename moves path reference");
            File.Delete(renamed);
            await store.ScanSourceAsync(source.Id);
            T.Eq(0, store.Search(new(SourceId: source.Id, Query: "renamed")).Total, "source file deletion prunes completed scan index");
            T.Eq(1, store.RemoveFromFileGroup(another.Id, [files[0], files[0]]), "remove batch deduplicated changed count");
            T.Eq(0, store.RemoveFromFileGroup(another.Id, [files[0]]), "remove idempotent");
            store.RemoveFileGroup(another.Id);
            T.True(store.GetGroupMemberships().All(m => m.GroupId != another.Id), "group deletion removes associations");
        }
        using (var reopened = new LibraryStore(data))
        {
            T.Eq(205, reopened.Search(new(GroupId: groupId, TagFilter: "TRAVEL;Blue Sky")).Total, "groups and exact tokens persist on reopen");
            var smart = reopened.GetSavedSearches().Single(s => s.Id == smartId);
            T.Eq(groupId, smart.Request.GroupId, "smart group persisted");
            T.Eq("travel;blue sky", smart.Request.TagFilter, "smart tag expression persisted");
            var currentBackup = reopened.CreateBackup();
            var currentRestore = Path.Combine(area, "restored-groups-schema5");
            LibraryStore.RestoreBackup(currentBackup, currentRestore);
            using (var restored = new LibraryStore(currentRestore))
            {
                T.Eq(1, restored.GetFileGroups().Count, "schema5 full backup restores manual group definitions");
                T.Eq(205, restored.GetGroupMemberships().Count, "schema5 full backup restores group references");
                T.Eq(205, restored.Search(new(GroupId: groupId, TagFilter: "travel;blue sky")).Total, "schema5 full backup restores exact tag tokens");
                T.Eq(groupId, restored.GetSavedSearches().Single(s => s.Id == smartId).Request.GroupId, "schema5 backup restores smart group linkage");
            }
            reopened.RemoveFileGroup(groupId);
            T.Eq(0, reopened.Search(smart.Request).Total, "deleted group makes referencing smart list empty");
            reopened.RemoveSource(sourceId);
            T.True(originals.All(p => File.ReadAllBytes(p.Key).SequenceEqual(p.Value)), "organization and source operations preserve original bytes");
        }
    }

    private static async Task ConfigRoundtrip(LibraryStore store, string area, string groupId, string smartId, string sourceId)
    {
        var config = Path.Combine(area, "config.json");
        store.ExportConfig(config);
        var json = JsonNode.Parse(File.ReadAllText(config))!.AsObject();
        T.Eq(3, (int)json["SchemaVersion"]!, "organization export config v3");
        using var imported = new LibraryStore(Path.Combine(area, "imported"));
        imported.ImportConfig(config);
        T.Eq(store.GetGroupMemberships().Count, imported.GetGroupMemberships().Count, "v3 imports group references before indexing");
        T.Eq(0, imported.Search(new(GroupId: groupId)).Total, "config never exports indexed file records");
        foreach (var source in imported.GetSources()) await imported.ScanSourceAsync(source.Id);
        T.Eq(205, imported.Search(new(GroupId: groupId)).Total, "imported group references activate after scan");
        T.Eq(groupId, imported.GetSavedSearches().Single(s => s.Id == smartId).Request.GroupId, "v3 smart list group roundtrip");
        // Source metadata updates are exercised through the supported config merge API.
        json["Sources"]!.AsArray().Single(s => (string?)s!["Id"] == sourceId)!["Name"] = "Renamed source";
        File.WriteAllText(config, json.ToJsonString());
        imported.ImportConfig(config);
        T.Eq("Renamed source", imported.GetSources().Single(s => s.Id == sourceId).Name, "source rename persists via config");
        T.Eq(205, imported.Search(new(GroupId: groupId, SourceId: sourceId)).Total, "source rename retains group index");
        var swapped = json.DeepClone().AsObject();
        var swapGroups = swapped["FileGroups"]!.AsArray();
        string firstId = (string)swapGroups[0]!["Id"]!, secondId = (string)swapGroups[1]!["Id"]!;
        string firstName = (string)swapGroups[0]!["Name"]!, secondName = (string)swapGroups[1]!["Name"]!;
        swapGroups[0]!["Name"] = secondName; swapGroups[1]!["Name"] = firstName;
        var swapPath = Path.Combine(area, "group-name-swap.json");
        File.WriteAllText(swapPath, swapped.ToJsonString());
        imported.ImportConfig(swapPath);
        T.Eq(secondName, imported.GetFileGroups().Single(group => group.Id == firstId).Name, "config name swap applies first group atomically");
        T.Eq(firstName, imported.GetFileGroups().Single(group => group.Id == secondId).Name, "config name swap applies second group atomically");
        imported.ImportConfig(config);
        var beforeGroups = imported.GetFileGroups().ToArray();
        var beforeMembers = imported.GetGroupMemberships().ToArray();
        var beforeFiles = imported.Search(new()).Total;
        var invalid = json.DeepClone().AsObject();
        invalid["FileGroups"]!.AsArray()[0]!["Name"] = "Should roll back";
        invalid["GroupMemberships"]!.AsArray().Add(new JsonObject { ["GroupId"] = "missing", ["FullPath"] = Path.Combine(area, "missing.txt") });
        var bad = Path.Combine(area, "bad-organization.json");
        File.WriteAllText(bad, invalid.ToJsonString());
        Invalid(() => imported.ImportConfig(bad), "dangling config membership rejected");
        T.True(imported.GetFileGroups().SequenceEqual(beforeGroups), "rejected config preserves groups");
        T.True(imported.GetGroupMemberships().SequenceEqual(beforeMembers), "rejected config preserves memberships");
        T.Eq(beforeFiles, imported.Search(new()).Total, "rejected config preserves file index");
        invalid = json.DeepClone().AsObject();
        invalid["GroupMemberships"]!.AsArray()[0]!["FullPath"] = "relative.txt";
        File.WriteAllText(bad, invalid.ToJsonString());
        Invalid(() => imported.ImportConfig(bad), "relative config membership rejected");
        invalid = json.DeepClone().AsObject();
        invalid["FileGroups"]!.AsArray().Add((JsonNode?)null);
        File.WriteAllText(bad, invalid.ToJsonString());
        Invalid(() => imported.ImportConfig(bad), "null group config entry rejected");
        invalid = json.DeepClone().AsObject();
        invalid["GroupMemberships"]!.AsArray().Add((JsonNode?)null);
        File.WriteAllText(bad, invalid.ToJsonString());
        Invalid(() => imported.ImportConfig(bad), "null membership config entry rejected");
        foreach (int version in new[] { 1, 2 })
        {
            var legacy = json.DeepClone().AsObject();
            legacy["SchemaVersion"] = version;
            legacy.Remove("FileGroups"); legacy.Remove("GroupMemberships");
            legacy["SavedSearches"] = new JsonArray();
            File.WriteAllText(bad, legacy.ToJsonString());
            using var old = new LibraryStore(Path.Combine(area, "import-v" + version));
            old.ImportConfig(bad);
            T.Eq(store.GetSources().Count, old.GetSources().Count, $"v{version} config compatible");
            T.Eq(0, old.GetFileGroups().Count, $"v{version} has no groups");
        }
    }

    private static async Task Migration(string area)
    {
        var folder = Directory.CreateDirectory(Path.Combine(area, "legacy-files")).FullName;
        var file = Path.Combine(folder, "legacy.txt"); File.WriteAllText(file, "legacy bytes");
        var data = Path.Combine(area, "legacy-database");
        long id;
        using (var store = new LibraryStore(data))
        {
            var source = store.AddSource(store.AddNode("Legacy").Id, folder);
            await store.ScanSourceAsync(source.Id);
            store.SetTags(file, "ＴＲＡＶＥＬ, Blue Sky");
            store.SaveSearch("Legacy search", new(Query: "legacy"));
            id = store.Search(new()).Items.Single().Id;
        }
        var database = Path.Combine(data, "library.db");
        Sql(database, PersonMigrationFixture.RemoveV8Objects + "DROP TABLE ai_batch_job_items; DROP TABLE ai_batch_created_groups; DROP TABLE group_members; DROP TABLE file_groups; DROP TABLE file_tag_tokens; DROP TABLE ai_batch_items; DROP TABLE ai_batches; ALTER TABLE sources DROP COLUMN allow_recycle; PRAGMA user_version=4;");
        using (var migrated = new LibraryStore(data))
        {
            T.Eq(9L, Scalar(database, "PRAGMA user_version"), "schema4 migrates to9");
            T.Eq(id, migrated.Search(new(TagFilter: "travel;blue sky")).Items.Single().Id, "schema4 backfills normalized complete tags and keeps identity");
            T.Eq(1, migrated.GetSavedSearches().Count, "schema4 migration preserves saved searches");
            var backups = Directory.GetFiles(Path.Combine(data, "backups"), "*before-v8*.db");
            T.Eq(1, backups.Length, "nonempty schema4 automatic backup once");
            T.Eq(4L, Scalar(backups[0], "PRAGMA user_version"), "migration backup retains schema4");
            T.Eq(1L, Scalar(backups[0], "SELECT count(*) FROM entries"), "migration backup retains indexed file");
            T.Eq(0L, Scalar(backups[0], "SELECT count(*) FROM sqlite_master WHERE name='file_groups'"), "backup predates group schema");
            var restored = Path.Combine(area, "restored-schema4");
            LibraryStore.RestoreBackup(backups[0], restored);
            T.Eq(4L, Scalar(Path.Combine(restored, "library.db"), "PRAGMA user_version"), "restore does not silently migrate old backup");
            using var reopened = new LibraryStore(restored);
            T.Eq(id, reopened.Search(new(TagFilter: "TRAVEL")).Items.Single().Id, "opening restored schema4 migrates safely");
        }
        using (var reopened = new LibraryStore(data))
            T.Eq(1, Directory.GetFiles(Path.Combine(data, "backups"), "*before-v8*.db").Length, "current schema reopen does not repeat migration backup");
    }

    private static async Task Relocation(string area)
    {
        var old = Directory.CreateDirectory(Path.Combine(area, "relocate-old")).FullName;
        var next = Directory.CreateDirectory(Path.Combine(area, "relocate-new")).FullName;
        var file = Path.Combine(old, "same.txt"); var target = Path.Combine(next, "same.txt");
        File.WriteAllText(file, "identical original"); File.Copy(file, target);
        using var store = new LibraryStore(Path.Combine(area, "relocation-db"));
        var node = store.AddNode("Relocation");
        var source = store.AddSource(node.Id, old);
        var overlap = store.AddSource(store.AddNode("Retained overlap").Id, old, "Keep old");
        await store.ScanSourceAsync(source.Id); await store.ScanSourceAsync(overlap.Id);
        var group = store.CreateFileGroup("Moved references");
        var second = store.CreateFileGroup("Second references");
        store.AddToFileGroup(group.Id, [file]); store.SetTags(file, "travel, blue sky");
        var conflictConfig = Path.Combine(area, "relocation-conflict.json");
        store.ExportConfig(conflictConfig);
        var conflict = JsonNode.Parse(File.ReadAllText(conflictConfig))!.AsObject();
        conflict["GroupMemberships"]!.AsArray().Add(new JsonObject { ["GroupId"] = second.Id, ["FullPath"] = target });
        File.WriteAllText(conflictConfig, conflict.ToJsonString());
        store.ImportConfig(conflictConfig);
        T.True((await store.PreviewRelocationAsync(source.Id, next)).Conflicts.Count > 0, "unindexed target group state conflicts with relocation");
        T.Eq(1, store.RemoveFromFileGroup(second.Id, [target]), "unindexed imported member can be removed");
        var preview = await store.PreviewRelocationAsync(source.Id, next);
        T.Eq(0, preview.Conflicts.Count, "group relocation preview valid");
        store.AddToFileGroup(second.Id, [file]);
        await FailsAsync<IOException>(() => store.ApplyRelocationAsync(preview), "membership changes invalidate preview");
        T.Eq(old, store.GetSources().Single(s => s.Id == source.Id).RootPath, "stale membership preview preserves source");
        preview = await store.PreviewRelocationAsync(source.Id, next);
        await store.ApplyRelocationAsync(preview);
        T.Eq(2, store.Search(new(GroupId: group.Id, TagFilter: "TRAVEL;Blue Sky")).Total, "overlap relocation copies member and tag references to both indexed paths");
        T.Eq(2, store.GetGroupMemberships().Count(m => m.GroupId == second.Id), "all group references copied on relocation");
        T.Eq(1, store.Search(new(GroupId: group.Id, SourceId: source.Id, TagFilter: "blue sky")).Total, "relocated source exact tag search");
        T.Eq(1, store.Search(new(GroupId: group.Id, SourceId: overlap.Id, TagFilter: "travel")).Total, "old overlap retains exact tags");
        var reverse = await store.PreviewRelocationAsync(source.Id, old);
        T.True(reverse.Conflicts.Count > 0, "reverse relocation rejects root still owned by overlapping source");
        store.RemoveSource(source.Id);
        T.Eq(1, store.Search(new(GroupId: group.Id)).Total, "deleting one source preserves overlap group");
        store.RemoveSource(overlap.Id);
        T.Eq(0, store.Search(new(GroupId: group.Id)).Total, "deleting final source hides group result");
        T.True(File.ReadAllBytes(file).SequenceEqual(File.ReadAllBytes(target)), "relocation and source deletion preserve both originals");
    }

    private static void Invalid(Action action, string message)
    {
        bool rejected = false;
        try { action(); } catch (ArgumentException) { rejected = true; }
        T.True(rejected, message);
    }
    private static async Task FailsAsync<TException>(Func<Task> action, string message) where TException : Exception
    {
        bool rejected = false;
        try { await action(); } catch (TException) { rejected = true; }
        T.True(rejected, message);
    }
    private static long Scalar(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open(); using var command = db.CreateCommand(); command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }
    private static void Sql(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open(); using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery();
    }
}
