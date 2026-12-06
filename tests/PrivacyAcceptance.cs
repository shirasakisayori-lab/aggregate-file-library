using FileLibrary.Core;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;

internal static class PrivacyAcceptance
{
    // The caller supplies an isolated test root. No existing library or real media is opened.
    public static async Task Run(string root, Action<bool, string> check)
    {
        var area = Directory.CreateDirectory(Path.Combine(root, "privacy-acceptance")).FullName;
        await Queries(area, check);
        await Migration(area, check);
        await NodePrivacy(area, check);
        await BackupAndImport(area, check);
    }

    private static async Task Queries(string area, Action<bool, string> check)
    {
        var publicRoot = Directory.CreateDirectory(Path.Combine(area, "public")).FullName;
        var privateRoot = Directory.CreateDirectory(Path.Combine(publicRoot, "secret")).FullName;
        var publicTagged = Sample(publicRoot, "shared-public.txt");
        var publicBare = Sample(publicRoot, "shared-bare.txt");
        var privateTagged = Sample(privateRoot, "shared-private.txt");
        var privateBare = Sample(privateRoot, "shared-secret-bare.txt");
        var publicAudio = Sample(publicRoot, "shared-public.wav");
        var privateAudio = Sample(privateRoot, "shared-private.wav");
        var originals = new[] { publicTagged, publicBare, privateTagged, privateBare, publicAudio, privateAudio }
            .ToDictionary(path => path, File.ReadAllBytes);
        var data = Path.Combine(area, "query-db");
        string privateId;
        using (var store = new LibraryStore(data))
        {
            var category = store.AddNode("Public category");
            var secretCategory = store.AddNode("Private category");
            var parent = store.AddSource(category.Id, publicRoot, "Public parent", recursive: true);
            await store.ScanSourceAsync(parent.Id);
            check(store.Search(new()).Total == 6, "privacy fixture starts with six public paths");
            var secret = store.AddSource(secretCategory.Id, privateRoot, "Private child", recursive: true);
            privateId = secret.Id;
            var revision = store.PrivacyRevision;
            var notifications = 0;
            store.PrivacyChanged += () => notifications++;
            check(store.SetSourcePrivate(secret.Id, true).IsPrivate, "private flag returned");
            check(store.PrivacyRevision > revision && notifications == 1, "privacy mutation invalidates observers");
            check(store.Search(new()).Total == 3, "private root hides overlapping parent before private scan");
            check(!store.IsPathInPrivacyScope(privateTagged), "unscanned private root denies public path scope");
            check(store.Search(new(SourceId: parent.Id, FolderRelativePath: "secret")).Total == 0,
                "private root hides parent folder scope before private scan");
            await store.ScanSourceAsync(secret.Id);
            // A distinct category permits a same-root public alias: privacy must still win.
            var alias = store.AddSource(category.Id, privateRoot, "Public alias", recursive: true);
            await store.ScanSourceAsync(alias.Id);
            check(store.Search(new(SourceId: alias.Id)).Total == 0, "private path alias is absent from public source");
            check(store.Search(new(SourceId: parent.Id)).Total == 3, "overlapping parent excludes private descendants");
            check(store.Search(new(SourceId: secret.Id)).Total == 0, "explicit private source cannot bypass public mode");
            check(store.Search(new(SourceId: parent.Id, PrivacyMode: true)).Total == 0,
                "explicit public source cannot bypass private mode");
            check(store.GetVisibleSources().All(s => !s.IsPrivate) &&
                store.GetVisibleSources(true).Select(s => s.Id).SequenceEqual([secret.Id]), "source navigation partitions modes");
            check(!store.GetVisibleSources().Any(s => s.Id == alias.Id),
                "normal source navigation hides public alias of a private root");
            check(store.IsPathInPrivacyScope(publicTagged) && !store.IsPathInPrivacyScope(publicTagged, true) &&
                store.IsPathInPrivacyScope(privateTagged, true) && !store.IsPathInPrivacyScope(privateTagged),
                "indexed path scope partitions modes with private alias precedence");

            store.SetTags(publicTagged, "shared,public-only");
            store.SetTags(privateTagged, "shared,private-only");
            var privateEmpty = store.CreateFileGroup("Private empty", true);
            check(store.GetFileGroups(true).Any(group => group.Id == privateEmpty.Id) && !store.GetFileGroups().Any(group => group.Id == privateEmpty.Id), "private empty groups stay usable only in vault");
            store.SetSourcePrivate(secret.Id, false);
            var ordinary = store.Search(new(SourceId: parent.Id)).Items.First(item => item.FullPath == publicTagged);
            var snapshotJob = store.CreateAiJob([ordinary], AiSuggestionMode.TagsAndGroup, new(Enabled:true, Model:"snapshot-stub"),
                new([new("safe", ["safe-word"])], ""), ["private-only"]);
            check(store.GetAiJobSnapshot(snapshotJob.Id).CommonTags.Contains("private-only"), "ordinary queue records source tag before privacy change");
            store.SetSourcePrivate(secret.Id, true);
            check(!store.GetAiJobSnapshot(snapshotJob.Id).CommonTags.Contains("private-only"), "old ordinary queue redacts common tags after source becomes private");
            var mixed = store.CreateFileGroup("Mixed group");
            var secretGroup = store.CreateFileGroup("Private-only group");
            var empty = store.CreateFileGroup("Empty usable group");
            store.AddToFileGroup(mixed.Id, [publicTagged, privateTagged]);
            store.AddToFileGroup(secretGroup.Id, [privateTagged]);
            foreach (var privacy in new[] { false, true })
            {
                var expected = privacy ? new[] { privateTagged, privateBare, privateAudio } : new[] { publicTagged, publicBare, publicAudio };
                AssertPaths(store, new(PrivacyMode: privacy), expected, "all files", check);
                AssertPaths(store, new(Query: "shared", PrivacyMode: privacy), expected, "global search", check);
                AssertPaths(store, new(NodeId: privacy ? secretCategory.Id : category.Id, PrivacyMode: privacy), expected, "category", check);
                AssertPaths(store, new(SourceId: privacy ? secret.Id : parent.Id, PrivacyMode: privacy), expected, "source", check);
                AssertPaths(store, new(TagFilter: "shared", PrivacyMode: privacy), [privacy ? privateTagged : publicTagged], "tag", check);
                AssertPaths(store, new(GroupId: mixed.Id, PrivacyMode: privacy), [privacy ? privateTagged : publicTagged], "group", check);
                AssertPaths(store, new(UntaggedOnly: true, PrivacyMode: privacy),
                    privacy ? [privateBare, privateAudio] : [publicBare, publicAudio], "untagged", check);
                AssertPaths(store, new(Kind: "audio", PrivacyMode: privacy), [privacy ? privateAudio : publicAudio], "kind", check);
                AssertPaths(store, new(Extension: "txt", PrivacyMode: privacy),
                    privacy ? [privateTagged, privateBare] : [publicTagged, publicBare], "extension", check);
                var tags = store.GetCommonTags(500, privacy);
                check(tags.ToHashSet().SetEquals(["shared", privacy ? "private-only" : "public-only"]), "common tags isolate mode " + privacy);
                var groups = store.GetFileGroups(privacy);
                check(groups.Single(g => g.Id == mixed.Id).FileCount == 1, "mixed group count isolates mode " + privacy);
                check(groups.Any(g => g.Id == secretGroup.Id) == privacy, "private group name isolates mode " + privacy);
                check(groups.Any(g => g.Id == empty.Id) == !privacy, "empty group remains usable in normal mode " + privacy);
            }
            var saved = store.SaveSearch("shared saved search", new(Query: "shared"));
            AssertPaths(store, saved.Request, [publicTagged, publicBare, publicAudio], "saved normal query", check);
            AssertPaths(store, saved.Request with { PrivacyMode = true }, [privateTagged, privateBare, privateAudio], "saved query mode override", check);

            store.SetAudioInboxSource(parent.Id, true);
            store.SetAudioInboxSource(secret.Id, true);
            await store.ScanSourceAsync(parent.Id);
            await store.ScanSourceAsync(secret.Id);
            var ids = store.Search(new(Kind: "audio")).Items.Concat(store.Search(new(Kind: "audio", PrivacyMode: true)).Items).Select(x => x.Id);
            check(store.AddExistingAudioToInbox(ids) == 2, "synthetic audio enrollment establishes two pending items");
            foreach (var privacy in new[] { false, true })
            {
                var expected = privacy ? privateAudio : publicAudio;
                check(store.GetAudioInboxEntries(privacyMode: privacy).Select(x => x.FullPath).SequenceEqual([expected]),
                    "audio inbox paths isolate mode " + privacy);
                check(store.GetAudioInboxEntries(true, privacy).Select(x => x.FullPath).SequenceEqual([expected]),
                    "audio inbox history isolates mode " + privacy);
                check(store.CountAudioInbox(privacy) == 1, "audio inbox count isolates mode " + privacy);
            }
            store.SetSourcePrivate(secret.Id, false);
            check(store.Search(new()).Total == 6 && store.Search(new(PrivacyMode: true)).Total == 0,
                "privacy change restores ordinary queries and empties private scope");
            store.SetSourcePrivate(secret.Id, true);
        }
        using (var reopened = new LibraryStore(data))
        {
            check(reopened.GetSources().Single(s => s.Id == privateId).IsPrivate, "private flag survives reopen");
            check(reopened.Search(new()).Total == 3 && reopened.Search(new(PrivacyMode: true)).Total == 3,
                "query isolation survives reopen");
        }
        foreach (var sample in originals)
            check(File.ReadAllBytes(sample.Key).SequenceEqual(sample.Value), "synthetic sample bytes unchanged: " + Path.GetFileName(sample.Key));
    }

    private static void AssertPaths(LibraryStore store, SearchRequest request, string[] expected, string label, Action<bool, string> check)
    {
        var wanted = expected.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var page = store.Search(request);
        check(page.Total == expected.Length && page.Items.Select(i => i.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(wanted),
            "privacy search " + label + " mode=" + request.PrivacyMode);
        check(store.GetAllResults(request).Select(i => i.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(wanted),
            "privacy all-results " + label + " mode=" + request.PrivacyMode);
        var prefix = store.SearchPrefix(request, 1);
        check(prefix.Total == expected.Length && prefix.Items.Count == Math.Min(1, expected.Length) && prefix.Items.All(i => wanted.Contains(i.FullPath)),
            "privacy prefix/count " + label + " mode=" + request.PrivacyMode);
        var beyond = store.Search(request with { Limit = 1, Offset = expected.Length });
        check(beyond.Items.Count == 0 && beyond.Total == expected.Length, "privacy empty-page count " + label + " mode=" + request.PrivacyMode);
    }

    private static async Task Migration(string area, Action<bool, string> check)
    {
        var folder = Directory.CreateDirectory(Path.Combine(area, "migration-media")).FullName;
        var sample = Sample(folder, "retained.txt");
        var data = Path.Combine(area, "migration-db");
        string sourceId, savedId, groupId;
        long entryId;
        using (var fresh = new LibraryStore(data))
        {
            var source = fresh.AddSource(fresh.AddNode("Migration category").Id, folder);
            sourceId = source.Id;
            await fresh.ScanSourceAsync(source.Id);
            fresh.SetTags(sample, "retained-tag");
            entryId = fresh.Search(new()).Items.Single().Id;
            savedId = fresh.SaveSearch("Retained search", new(TagFilter: "retained-tag")).Id;
            groupId = fresh.CreateFileGroup("Retained group").Id;
            fresh.AddToFileGroup(groupId, [sample]);
        }
        var database = Path.Combine(data, "library.db");
        Sql(database, PersonMigrationFixture.RemoveV8Objects + "DROP TABLE ai_batch_job_items; DROP TABLE ai_batch_created_groups; DROP TABLE ai_job_items; DROP TABLE ai_jobs; ALTER TABLE sources DROP COLUMN is_private; ALTER TABLE file_groups DROP COLUMN is_private; ALTER TABLE foobar_deliveries DROP COLUMN privacy_mode; PRAGMA user_version=6;");
        check(Convert.ToInt64(Sql(database, "PRAGMA user_version")) == 6, "self-generated v6 fixture established");
        check(Convert.ToInt64(Sql(database, "SELECT count(*) FROM sqlite_master WHERE name='ai_jobs'")) == 0 &&
            Convert.ToInt64(Sql(database, "SELECT count(*) FROM pragma_table_info('file_groups') WHERE name='is_private'")) == 0,
            "v6 fixture excludes all new queue tables and group privacy columns");
        using (var upgraded = new LibraryStore(data))
        {
            check(Convert.ToInt64(Sql(database, "PRAGMA user_version")) == 9, "v6 fixture migrates to v9");
            check(upgraded.GetSources().Single().Id == sourceId && !upgraded.GetSources().Single().IsPrivate, "migration keeps source with public default");
            var item = upgraded.Search(new()).Items.Single();
            check(item.Id == entryId && item.Tags == "retained-tag", "migration keeps entry identity and tags");
            check(upgraded.GetSavedSearches().Single().Id == savedId && upgraded.GetFileGroups().Single().Id == groupId,
                "migration keeps saved search and manual group");
            var backups = Directory.GetFiles(Path.Combine(data, "backups"), "*before-v8*.db");
            check(backups.Length == 1, "migration creates one before-v8 backup");
            if (backups.Length == 1)
            {
                check(Convert.ToInt64(Sql(backups[0], "PRAGMA user_version")) == 6, "before-v8 backup preserves v6 schema");
                check(Convert.ToInt64(Sql(backups[0], "SELECT id FROM entries")) == entryId, "before-v8 backup preserves entry");
                check(Convert.ToInt64(Sql(backups[0], "SELECT count(*) FROM pragma_table_info('sources') WHERE name='is_private'")) == 0,
                    "before-v8 backup precedes privacy column");
            }
        }
        using (var reopened = new LibraryStore(data))
            check(Directory.GetFiles(Path.Combine(data, "backups"), "*before-v8*.db").Length == 1, "reopen does not repeat migration backup");
        check(File.ReadAllText(sample) == "synthetic privacy fixture", "migration never changes media bytes");
    }

    private static async Task NodePrivacy(string area, Action<bool, string> check)
    {
        var media = Directory.CreateDirectory(Path.Combine(area, "node-migration-media")).FullName;
        var sample = Sample(media, "retained.txt");
        var data = Path.Combine(area, "node-migration-db");
        string nodeId;
        using (var store = new LibraryStore(data))
        {
            var node = store.AddNode("Retained category");
            nodeId = node.Id;
            var source = store.AddSource(node.Id, media);
            await store.ScanSourceAsync(source.Id);
        }
        var database = Path.Combine(data, "library.db");
        Sql(database, PersonMigrationFixture.RemoveV8Objects + "ALTER TABLE nodes DROP COLUMN is_private; PRAGMA user_version=7;");
        check(Convert.ToInt64(Sql(database, "PRAGMA user_version")) == 7 &&
            Convert.ToInt64(Sql(database, "SELECT count(*) FROM pragma_table_info('nodes') WHERE name='is_private'")) == 0,
            "nonempty v7 fixture lacks node privacy column");
        using (var upgraded = new LibraryStore(data))
        {
            check(Convert.ToInt64(Sql(database, "PRAGMA user_version")) == 9 &&
                Convert.ToInt64(Sql(database, "SELECT count(*) FROM pragma_table_info('nodes') WHERE name='is_private'")) == 1,
                "v7 node privacy column is added during migration to v9");
            check(upgraded.GetNodes().Single().Id == nodeId && !upgraded.GetNodes().Single().IsPrivate &&
                upgraded.Search(new()).Items.Single().FullPath == sample,
                "v7 node migration keeps category and indexed file");
        }
        using (var reopened = new LibraryStore(data))
            check(reopened.GetNodes().Single().Id == nodeId && !reopened.GetNodes().Single().IsPrivate,
                "v7 node migration remains idempotent on reopen");

        var privacyData = Path.Combine(area, "node-privacy-db");
        var oldConfig = Path.Combine(area, "node-privacy-legacy.json");
        string parentId, childId;
        using (var store = new LibraryStore(privacyData))
        {
            var parent = store.AddNode("Private parent", isPrivate: true);
            var child = store.AddNode("Inherited child", parent.Id);
            parentId = parent.Id;
            childId = child.Id;
            check(parent.IsPrivate && child.IsPrivate, "private category propagates to new child");
            store.ExportConfig(oldConfig, includePrivate: true);
        }
        using (var reopened = new LibraryStore(privacyData))
        {
            var nodes = reopened.GetNodes().ToDictionary(node => node.Id);
            check(nodes[parentId].IsPrivate && nodes[childId].IsPrivate,
                "private parent and inherited child persist across reopen");
            var exported = JsonNode.Parse(File.ReadAllText(oldConfig))!;
            foreach (var node in exported["Nodes"]!.AsArray()) node!.AsObject().Remove("IsPrivate");
            File.WriteAllText(oldConfig, exported.ToJsonString());
            reopened.ImportConfig(oldConfig);
            nodes = reopened.GetNodes().ToDictionary(node => node.Id);
            check(nodes[parentId].IsPrivate && nodes[childId].IsPrivate,
                "legacy config import does not clear existing private categories");
        }
    }

    private static async Task BackupAndImport(string area, Action<bool, string> check)
    {
        var data = Path.Combine(area, "config-db");
        var sourceRoot = Directory.CreateDirectory(Path.Combine(area, "config-source")).FullName;
        var path = Sample(sourceRoot, "public.txt");
        using var store = new LibraryStore(data);
        var source = store.AddSource(store.AddNode("Config privacy fixture").Id, sourceRoot);
        await store.ScanSourceAsync(source.Id);
        check(store.GetAllResults(new()).Single().FullPath == path, "import fixture starts with an indexed public file");

        var backup = store.CreateBackup();
        using (var exclusive = File.Open(backup, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            check(exclusive.Length > 0, "the current store releases its new backup for exclusive access");

        var configPath = Path.Combine(area, "promote.json");
        store.ExportConfig(configPath, includePrivate: true);
        var config = JsonNode.Parse(File.ReadAllText(configPath))!;
        config["Sources"]!.AsArray().Single()!["IsPrivate"] = true;
        File.WriteAllText(configPath, config.ToJsonString());

        long revision = store.PrivacyRevision;
        int notifications = 0;
        bool committedBeforeNotification = false;
        store.PrivacyChanged += () =>
        {
            notifications++;
            committedBeforeNotification = store.GetSources().Single(current => current.Id == source.Id).IsPrivate;
        };
        store.ImportConfig(configPath);
        check(store.PrivacyRevision == revision + 1 && notifications == 1 && committedBeforeNotification,
            "promoting an indexed source via import commits before notifying privacy observers");
        check(store.GetAllResults(new()).Count == 0 && store.GetAllResults(new(PrivacyMode: true)).Single().FullPath == path,
            "privacy import moves the indexed item out of the public view");
        store.ImportConfig(configPath);
        check(store.PrivacyRevision == revision + 1 && notifications == 1, "an unchanged private import does not notify again");

        using var imported = new LibraryStore(Path.Combine(area, "new-config-db"));
        int newNotifications = 0;
        imported.PrivacyChanged += () => newNotifications++;
        imported.ImportConfig(configPath);
        check(imported.PrivacyRevision == 1 && newNotifications == 1 && imported.GetSources().Single().IsPrivate,
            "a newly imported private source also notifies privacy observers");
    }

    private static string Sample(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        if (Path.GetExtension(path) == ".wav")
        {
            using var stream = File.Create(path);
            using var writer = new BinaryWriter(stream);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + 1600);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16); writer.Write((short)1); writer.Write((short)1);
            writer.Write(8000); writer.Write(16000); writer.Write((short)2); writer.Write((short)16);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
            writer.Write(1600); writer.Write(new byte[1600]);
        }
        else File.WriteAllText(path, "synthetic privacy fixture");
        return path;
    }

    private static object? Sql(string path, string statement)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = statement;
        return command.ExecuteScalar();
    }
}
