using System.Diagnostics;
using System.Text.Json.Nodes;
using FileLibrary.Core;
using Microsoft.Data.Sqlite;

static class SourceScopeAcceptance
{
    public static async Task Run(string root)
    {
        await ScopeAndRelations(root);
        await WatcherReconfiguration(root);
        await V1Migration(root);
    }

    private static async Task ScopeAndRelations(string root)
    {
        var folder = Path.Combine(root, "scope-fixture");
        var childFolder = Path.Combine(folder, "child");
        var grandFolder = Path.Combine(childFolder, "grand");
        var otherFolder = Path.Combine(root, "scope-other");
        Directory.CreateDirectory(grandFolder);
        Directory.CreateDirectory(otherFolder);
        var directFile = Path.Combine(folder, "direct.txt");
        var nestedFile = Path.Combine(childFolder, "nested.txt");
        var grandFile = Path.Combine(grandFolder, "grand.txt");
        var otherFile = Path.Combine(otherFolder, "other.txt");
        File.WriteAllText(directFile, "direct");
        File.WriteAllText(nestedFile, "nested");
        File.WriteAllText(grandFile, "grand");
        File.WriteAllText(otherFile, "other");
        var original = new[] { directFile, nestedFile, grandFile, otherFile }
            .ToDictionary(path => path, File.ReadAllBytes);
        var data = Path.Combine(root, "scope-db");
        string parentId, childId, grandId, otherId;
        using (var store = new LibraryStore(data))
        {
            var category = store.AddNode("范围");
            var otherCategory = store.AddNode("其它");
            var parent = store.AddSource(category.Id, folder, "Parent");
            var child = store.AddSource(category.Id, childFolder, "Child", parentSourceId: parent.Id);
            var grand = store.AddSource(category.Id, grandFolder, "Grand", parentSourceId: child.Id);
            var other = store.AddSource(category.Id, otherFolder, "Other");
            parentId = parent.Id; childId = child.Id; grandId = grand.Id; otherId = other.Id;
            T.True(!parent.Recursive && parent.ParentSourceId is null, "new source direct-only");
            T.Eq(parent.Id, child.ParentSourceId, "manual child parent");
            T.Eq(child.Id, grand.ParentSourceId, "manual grandchild parent");
            var direct = await store.ScanSourceAsync(parent.Id);
            T.Eq("Online", direct.Status, "direct scan status");
            T.Eq(1, direct.Count, "direct scan count");
            T.Eq(0, store.Search(new SearchRequest(SourceId: parent.Id, Query: "nested")).Total, "direct scan excludes nested");
            await store.ScanSourceAsync(child.Id);
            await store.ScanSourceAsync(grand.Id);
            await store.ScanSourceAsync(other.Id);
            T.Eq(1, store.Search(new SearchRequest(SourceId: child.Id, Query: "nested")).Total, "child independent scan");
            T.Eq(1, store.Search(new SearchRequest(SourceId: grand.Id, Query: "grand")).Total, "grandchild independent scan");

            var recursive = store.SetSourceRecursive(parent.Id, true);
            T.True(recursive.Recursive && store.GetSources().Single(x => x.Id == parent.Id).Recursive, "recursive toggle persisted");
            var added = await store.ScanSourceAsync(parent.Id);
            T.Eq(3, added.Count, "recursive scan adds nested");
            T.Eq(1, store.Search(new SearchRequest(SourceId: parent.Id, Query: "grand")).Total, "recursive includes deep file");
            T.True(Directory.GetFiles(Path.Combine(data, "backups"), "*before-scope-change*.db").Length > 0, "scope backup exists");

            Directory.Move(folder, folder + "-offline");
            var offline = await store.ScanSourceAsync(parent.Id);
            T.Eq("Offline", offline.Status, "recursive source offline");
            T.Eq(1, store.Search(new SearchRequest(SourceId: parent.Id, Query: "nested")).Total, "offline keeps nested index");
            Directory.Move(folder + "-offline", folder);
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                try { await store.ScanSourceAsync(parent.Id, cancellationToken: cancelled.Token); }
                catch (OperationCanceledException) { }
            }
            T.Eq(1, store.Search(new SearchRequest(SourceId: parent.Id, Query: "grand")).Total, "cancel keeps nested index");

            store.SetSourceRecursive(parent.Id, false);
            var pruned = await store.ScanSourceAsync(parent.Id);
            T.Eq("Online", pruned.Status, "direct rescan after toggle");
            T.Eq(2, pruned.Removed, "direct rescan prunes parent nested entries");
            T.Eq(0, store.Search(new SearchRequest(SourceId: parent.Id, Query: "nested")).Total, "parent nested entries pruned");
            T.Eq(1, store.Search(new SearchRequest(SourceId: child.Id, Query: "nested")).Total, "child record survives parent scope change");
            T.Eq(1, store.Search(new SearchRequest(SourceId: grand.Id, Query: "grand")).Total, "grandchild record survives parent scope change");

            var configPath = Path.Combine(root, "scope-v2.json");
            store.ExportConfig(configPath);
            var json = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
            T.Eq(3, (int)json["SchemaVersion"]!, "export config v3");
            using (var imported = new LibraryStore(Path.Combine(root, "scope-import-db")))
            {
                imported.ImportConfig(configPath);
                T.Eq(parent.Id, imported.GetSources().Single(x => x.Id == child.Id).ParentSourceId, "v2 child roundtrip");
                T.Eq(child.Id, imported.GetSources().Single(x => x.Id == grand.Id).ParentSourceId, "v2 grandchild roundtrip");
                T.True(!imported.GetSources().Single(x => x.Id == parent.Id).Recursive, "v2 scope roundtrip");
            }

            var before = store.GetSources().Count;
            var beforeIndex = store.Search(new SearchRequest()).Total;
            var invalidParent = false;
            try { store.AddSource(otherCategory.Id, Path.Combine(root, "invalid-source"), parentSourceId: parent.Id); }
            catch (ArgumentException) { invalidParent = true; }
            T.True(invalidParent, "cross-category child rejected");
            T.Eq(before, store.GetSources().Count, "invalid child preserves sources");
            var sourceArray = json["Sources"]!.AsArray();
            var childJson = sourceArray.Single(x => (string?)x!["Id"] == child.Id)!;
            childJson["NodeId"] = otherCategory.Id;
            var badPath = Path.Combine(root, "scope-cross-category.json");
            File.WriteAllText(badPath, json.ToJsonString());
            ExpectInvalidImport(store, badPath, before, beforeIndex, "cross-category config");
            childJson["NodeId"] = category.Id;
            var parentJson = sourceArray.Single(x => (string?)x!["Id"] == parent.Id)!;
            parentJson["ParentSourceId"] = grand.Id;
            File.WriteAllText(badPath, json.ToJsonString());
            ExpectInvalidImport(store, badPath, before, beforeIndex, "cyclic source config");
            parentJson["ParentSourceId"] = null;
            json["SchemaVersion"] = 1;
            foreach (var source in sourceArray) source!.AsObject().Remove("ParentSourceId");
            var v1Path = Path.Combine(root, "scope-v1.json");
            File.WriteAllText(v1Path, json.ToJsonString());
            using (var v1 = new LibraryStore(Path.Combine(root, "scope-v1-import-db")))
            {
                v1.ImportConfig(v1Path);
                T.True(v1.GetSources().All(x => x.ParentSourceId is null), "v1 config missing parent imports");
                T.Eq(4, v1.GetSources().Count, "v1 config sources retained");
            }

            var reboundFolder = Path.Combine(root, "scope-rebound");
            Directory.CreateDirectory(reboundFolder);
            var reboundFile = Path.Combine(reboundFolder, "rebound.txt");
            File.WriteAllText(reboundFile, "rebound");
            var reboundBytes = File.ReadAllBytes(reboundFile);
            var partial = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
            var partialSources = partial["Sources"]!.AsArray();
            var partialParent = partialSources.Single(x => (string?)x!["Id"] == parent.Id)!.DeepClone();
            partialParent["RootPath"] = reboundFolder;
            partial["Sources"] = new JsonArray(partialParent);
            var partialPath = Path.Combine(root, "scope-partial-rebind.json");
            File.WriteAllText(partialPath, partial.ToJsonString());
            store.ImportConfig(partialPath);
            T.Eq(parent.Id, store.GetSources().Single(x => x.Id == child.Id).ParentSourceId, "partial parent rebind keeps omitted child reference");
            T.Eq(child.Id, store.GetSources().Single(x => x.Id == grand.Id).ParentSourceId, "partial parent rebind keeps omitted grandchild reference");
            T.Eq(1, store.Search(new SearchRequest(SourceId: child.Id, Query: "nested")).Total, "partial parent rebind keeps child index");
            T.Eq(1, store.Search(new SearchRequest(SourceId: grand.Id, Query: "grand")).Total, "partial parent rebind keeps grandchild index");
            T.Eq(0, store.Search(new SearchRequest(SourceId: parent.Id)).Total, "partial parent rebind clears old parent index");
            T.Eq(reboundFolder, store.GetSources().Single(x => x.Id == parent.Id).RootPath, "partial parent rebind persists new path");
            await store.ScanSourceAsync(parent.Id);
            T.Eq(1, store.Search(new SearchRequest(SourceId: parent.Id, Query: "rebound")).Total, "partial parent rebind scans new path");
            T.True(File.ReadAllBytes(reboundFile).SequenceEqual(reboundBytes), "rebound original unchanged");

            store.RemoveSource(parent.Id);
            T.True(store.GetSources().All(x => x.Id != parentId && x.Id != childId && x.Id != grandId), "parent removal removes manual descendants");
            T.True(store.GetSources().Any(x => x.Id == otherId), "parent removal keeps unrelated source");
            T.Eq(1, store.Search(new SearchRequest()).Total, "parent removal removes only descendant index");
        }
        using (var reopened = new LibraryStore(data))
            T.True(reopened.GetSources().Single(x => x.Id == otherId).ParentSourceId is null, "unrelated source persists");
        foreach (var pair in original)
            T.True(File.ReadAllBytes(pair.Key).SequenceEqual(pair.Value), "original bytes unchanged: " + Path.GetFileName(pair.Key));
    }

    private static void ExpectInvalidImport(LibraryStore store, string path, int sourceCount, int indexCount, string label)
    {
        var rejected = false;
        try { store.ImportConfig(path); }
        catch (ArgumentException) { rejected = true; }
        T.True(rejected, label + " rejected");
        T.Eq(sourceCount, store.GetSources().Count, label + " preserves sources");
        T.Eq(indexCount, store.Search(new SearchRequest()).Total, label + " preserves index");
    }

    private static async Task WatcherReconfiguration(string root)
    {
        var folder = Path.Combine(root, "scope-watch");
        var nested = Path.Combine(folder, "nested");
        Directory.CreateDirectory(nested);
        using var store = new LibraryStore(Path.Combine(root, "scope-watch-db"));
        var node = store.AddNode("范围监视");
        var source = store.AddSource(node.Id, folder);
        await store.ScanSourceAsync(source.Id);
        using var supervisor = new LibrarySupervisor(store);
        await Task.Delay(800);
        var first = Path.Combine(nested, "nested-while-direct.txt");
        File.WriteAllText(first, "a");
        await Task.Delay(2700);
        T.Eq(0, store.Search(new SearchRequest(Query: "nested-while-direct")).Total, "direct watcher ignores nested event");
        store.SetSourceRecursive(source.Id, true);
        await Until(() => store.Search(new SearchRequest(Query: "nested-while-direct")).Total == 1, "recursive watcher reconciles existing nested file");
        var second = Path.Combine(nested, "nested-after-toggle.txt");
        File.WriteAllText(second, "b");
        await Until(() => store.Search(new SearchRequest(Query: "nested-after-toggle")).Total == 1, "recursive watcher sees nested create");
        store.SetSourceRecursive(source.Id, false);
        await store.ScanSourceAsync(source.Id);
        T.Eq(0, store.Search(new SearchRequest(Query: "nested-after-toggle")).Total, "direct scan prunes watcher nested file");
        await Task.Delay(800);
        File.WriteAllText(Path.Combine(nested, "nested-after-direct.txt"), "c");
        await Task.Delay(2700);
        T.Eq(0, store.Search(new SearchRequest(Query: "nested-after-direct")).Total, "direct watcher remains direct after toggle");
    }

    private static async Task Until(Func<bool> condition, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(12))
            await Task.Delay(100);
        T.True(condition(), message);
    }

    private static async Task V1Migration(string root)
    {
        var folder = Path.Combine(root, "v1-fixture");
        Directory.CreateDirectory(Path.Combine(folder, "nested"));
        File.WriteAllText(Path.Combine(folder, "nested", "legacy.txt"), "legacy");
        var data = Path.Combine(root, "v1-migration-db");
        string sourceId;
        using (var store = new LibraryStore(data))
        {
            var node = store.AddNode("旧分类");
            var source = store.AddSource(node.Id, folder, recursive: true);
            sourceId = source.Id;
            await store.ScanSourceAsync(source.Id);
            store.SetTags(Path.Combine(folder, "nested", "legacy.txt"), "旧标签");
            T.Eq(1, store.Search(new SearchRequest(Query: "旧标签")).Total, "v1 fixture indexed tag");
        }
        var dbPath = Path.Combine(data, "library.db");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = PersonMigrationFixture.RemoveV8Objects + "DROP TABLE ai_batch_job_items; DROP TABLE ai_batch_created_groups; DROP TABLE audio_inbox; DROP TABLE audio_inbox_sources; DROP TABLE audio_inbox_settings; DROP TABLE video_info; DROP TABLE file_state; DROP TABLE file_identity; DROP TABLE group_members; DROP TABLE file_groups; DROP TABLE file_tag_tokens; DROP TABLE ai_batch_items; DROP TABLE ai_batches; ALTER TABLE sources DROP COLUMN allow_recycle; ALTER TABLE sources DROP COLUMN parent_source_id; PRAGMA user_version=1;";
            command.ExecuteNonQuery();
        }
        using (var migrated = new LibraryStore(data))
        {
            using var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = migrated.DatabasePath, Pooling = false }.ToString());
            target.Open();
            using var targetVersion = target.CreateCommand();
            targetVersion.CommandText = "PRAGMA user_version";
            T.Eq(9L, (long)targetVersion.ExecuteScalar()!, "v1 database migrates to schema 9");
            var source = migrated.GetSources().Single(x => x.Id == sourceId);
            T.True(source.Recursive && source.ParentSourceId is null, "v1 migration retains recursion");
            T.Eq(1, migrated.Search(new SearchRequest(Query: "旧标签")).Total, "v1 migration retains index and tags");
            var backups = Directory.GetFiles(Path.Combine(data, "backups"), "*before-v8*.db");
            T.True(backups.Length > 0, "v1 migration backup exists");
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backups.Single(), Pooling = false }.ToString());
            backup.Open();
            using var version = backup.CreateCommand();
            version.CommandText = "PRAGMA user_version";
            T.Eq(1L, (long)version.ExecuteScalar()!, "v1 backup recoverable version");
            using var row = backup.CreateCommand();
            row.CommandText = "SELECT recursive FROM sources WHERE id=$id";
            row.Parameters.AddWithValue("$id", sourceId);
            T.Eq(1L, (long)row.ExecuteScalar()!, "v1 backup retains source");
        }
    }
}
