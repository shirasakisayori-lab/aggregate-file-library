using System.Text.Json;
using System.Text.Json.Nodes;
using FileLibrary.Core;
using Microsoft.Data.Sqlite;

static class CreatedTimeAcceptance
{
    public static async Task Run(string root)
    {
        if (!OperatingSystem.IsWindows()) return;
        var area = Path.Combine(root, "created-time");
        var files = Path.Combine(area, "files");
        var data = Path.Combine(area, "db");
        Directory.CreateDirectory(files);
        var early = new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var tied = new DateTime(2021, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var latest = new DateTime(2022, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var olderModified = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var newerModified = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        foreach (var (name, created, modified) in new[]
        {
            ("Clip1.txt", early, newerModified),
            ("Clip2.txt", tied, olderModified),
            ("Clip10.txt", tied, olderModified)
        })
        {
            var path = Path.Combine(files, name);
            File.WriteAllText(path, name);
            File.SetCreationTimeUtc(path, created);
            File.SetLastWriteTimeUtc(path, modified);
            T.Eq(created, File.GetCreationTimeUtc(path), $"Windows fixture creation time {name}");
            T.Eq(modified, File.GetLastWriteTimeUtc(path), $"Windows fixture modification time {name}");
        }

        string sourceId;
        using (var store = new LibraryStore(data))
        {
            var node = store.AddNode("Created time");
            sourceId = store.AddSource(node.Id, files).Id;
            T.Eq(3, (await store.ScanSourceAsync(sourceId)).Count, "creation fixture indexed");
            var request = new SearchRequest(SourceId: sourceId, Sort: "created", Limit: 2);
            T.True(store.Search(request).Items.Select(x => x.Name).SequenceEqual(["Clip2.txt", "Clip10.txt"]),
                "created default descending uses natural name for equal timestamps");
            T.True(store.Search(request with { Offset = 2 }).Items.Select(x => x.Name).SequenceEqual(["Clip1.txt"]),
                "created default descending pages consistently");
            T.True(store.SearchPrefix(request with { Offset = 2 }, 2).Items.Select(x => x.Name).SequenceEqual(["Clip2.txt", "Clip10.txt"]),
                "created prefix starts at first result");
            T.True(store.GetAllResults(request with { Offset = 2 }).Select(x => x.Name).SequenceEqual(["Clip2.txt", "Clip10.txt", "Clip1.txt"]),
                "created all results ignore paging");
            T.True(store.Search(request with { SortDescending = false }).Items.Select(x => x.Name).SequenceEqual(["Clip1.txt", "Clip2.txt"]),
                "created explicit ascending");
            T.True(store.Search(request with { SortDescending = true }).Items.Select(x => x.Name).SequenceEqual(["Clip2.txt", "Clip10.txt"]),
                "created explicit descending");
            var indexed = store.GetAllResults(request).ToDictionary(x => x.Name);
            foreach (var name in indexed.Keys)
                T.Eq(File.GetCreationTimeUtc(Path.Combine(files, name)), indexed[name].CreatedUtc, $"scanned UTC creation time {name}");

            var legacyJson = JsonNode.Parse(JsonSerializer.Serialize(indexed["Clip1.txt"]))!.AsObject();
            legacyJson.Remove("CreatedUtc");
            var legacyItem = legacyJson.Deserialize<FileItem>()!;
            T.Eq(legacyItem.ModifiedUtc, legacyItem.CreatedUtc, "legacy FileItem JSON maps creation to modification");

            var changedPath = Path.Combine(files, "Clip1.txt");
            var unchangedModified = File.GetLastWriteTimeUtc(changedPath);
            File.SetCreationTimeUtc(changedPath, latest);
            T.Eq(latest, File.GetCreationTimeUtc(changedPath), "creation-only fixture changed on disk");
            T.Eq(unchangedModified, File.GetLastWriteTimeUtc(changedPath), "creation-only fixture retained modification time");
            await store.ScanSourceAsync(sourceId);
            T.Eq(latest, store.Search(new(SourceId: sourceId, Sort: "created")).Items[0].CreatedUtc,
                "creation-only rescan updates persisted UTC time");
            T.Eq("Clip1.txt", store.Search(new(SourceId: sourceId, Sort: "created")).Items[0].Name,
                "creation-only rescan changes sort order");
        }

        using (var store = new LibraryStore(data))
            T.Eq(latest, store.GetAllResults(new(SourceId: sourceId)).Single(x => x.Name == "Clip1.txt").CreatedUtc,
                "creation-only update survives reopen");

        // A schema-8 database from the previous executable has no created column.
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, "library.db"), Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "DROP INDEX entries_created; ALTER TABLE entries DROP COLUMN created";
            command.ExecuteNonQuery();
        }
        using (var store = new LibraryStore(data))
        {
            var request = new SearchRequest(SourceId: sourceId, Sort: "created");
            var restored = store.GetAllResults(request);
            T.Eq(3, restored.Count, "schema-8 missing-column migration preserves indexed rows");
            T.True(restored.Select(x => x.Name).SequenceEqual(["Clip1.txt", "Clip2.txt", "Clip10.txt"]),
                "migrated created ordering uses modified time and natural name ties");
            T.True(restored.All(x => x.CreatedUtc == x.ModifiedUtc), "migration backfills created from modified");

            // Previous executables omit created when inserting an entry into the upgraded database.
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.DatabasePath, Pooling = false }.ToString()))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    INSERT INTO entries(source_id,name,full_path,path_key,relative_path,relative_key,extension,kind,size,modified,
                        title,artist,album,tags,name_key,meta_key,search_text,category_path)
                    SELECT source_id,'Clip3.txt',$path,$key,'Clip3.txt','Clip3.txt',extension,kind,size,modified,
                        title,artist,album,tags,'clip3.txt',meta_key,search_text,category_path
                    FROM entries WHERE source_id=$source AND name='Clip2.txt'
                    """;
                command.Parameters.AddWithValue("$path", Path.Combine(files, "Clip3.txt"));
                command.Parameters.AddWithValue("$key", Path.Combine(files, "Clip3.txt"));
                command.Parameters.AddWithValue("$source", sourceId);
                T.Eq(1, command.ExecuteNonQuery(), "legacy insert omits created column");
                using var readCreated = db.CreateCommand();
                readCreated.CommandText = "SELECT created FROM entries WHERE source_id=$source AND name='Clip3.txt'";
                readCreated.Parameters.AddWithValue("$source", sourceId);
                T.Eq("", (string)readCreated.ExecuteScalar()!, "legacy insert stores empty created default");
            }
            var afterLegacyInsert = store.GetAllResults(request);
            T.True(afterLegacyInsert.Select(x => x.Name).SequenceEqual(["Clip1.txt", "Clip2.txt", "Clip3.txt", "Clip10.txt"]),
                "legacy blank created uses modified time for ordering");
            var oldWriterRow = afterLegacyInsert.Single(x => x.Name == "Clip3.txt");
            T.Eq(oldWriterRow.ModifiedUtc, oldWriterRow.CreatedUtc, "legacy blank created maps to modified time");
        }
        using (var store = new LibraryStore(data))
        {
            var rows = store.GetAllResults(new(SourceId: sourceId, Sort: "created"));
            T.Eq(4, rows.Count, "reopening migrated database is idempotent");
            T.True(rows.All(x => x.CreatedUtc == x.ModifiedUtc), "reopen preserves migration and legacy fallback");
        }
    }
}
