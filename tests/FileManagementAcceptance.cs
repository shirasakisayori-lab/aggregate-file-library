using System.Text;
using FileLibrary.Core;
using Microsoft.Data.Sqlite;

static class FileManagementAcceptance
{
    public static async Task Run(string root)
    {
        var area = Path.Combine(root, "file-management");
        var first = Path.Combine(area, "first");
        var second = Path.Combine(area, "second");
        var target = Path.Combine(first, "Set2", "Nested");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(Path.Combine(first, "Set20", "Neighbor"));
        Directory.CreateDirectory(Path.Combine(second, "Set2", "Outside"));

        const int count = 3800;
        const int pageSize = 200;
        var paths = new string[count];
        var expectedResults = new List<string>();
        var expectedMedia = new List<string>();
        for (int i = 1; i <= count; i++)
        {
            string extension = (i % 4) switch { 1 => ".mp3", 2 => ".mp4", 3 => ".jpg", _ => ".txt" };
            string prefix = i % 5 == 0 ? "Other" : "Clip";
            var path = Path.Combine(target, $"{prefix}{i}{extension}");
            paths[i - 1] = path;
            File.WriteAllText(path, $"fixture {i}");
            if (i % 5 == 0) continue;
            expectedResults.Add(path);
            if (i % 4 is 1 or 2) expectedMedia.Add(path);
        }
        File.WriteAllText(Path.Combine(first, "Set20", "Neighbor", "Clip1.mp3"), "sibling");
        File.WriteAllText(Path.Combine(second, "Set2", "Outside", "Clip1.mp3"), "other source");
        var rootAudio = Path.Combine(first, "Root.mp3");
        var folderAudio = Path.Combine(first, "Set2", "Direct1.mp3");
        var folderDocument = Path.Combine(first, "Set2", "Direct2.txt");
        File.WriteAllText(rootAudio, "source root");
        File.WriteAllText(folderAudio, "direct audio");
        File.WriteAllText(folderDocument, "direct document");

        using var store = new LibraryStore(Path.Combine(area, "db"));
        var node = store.AddNode("Media");
        var source = store.AddSource(node.Id, first, "First", recursive: true);
        var other = store.AddSource(node.Id, second, "Second", recursive: true);
        T.Eq(count + 4, (await store.ScanSourceAsync(source.Id)).Count, "large mixed source indexed");
        T.Eq(1, (await store.ScanSourceAsync(other.Id)).Count, "second source indexed");
        T.True(store.GetSourceFolders(source.Id).SequenceEqual([new("Set2", "Set2", true), new("Set20", "Set20", true)]),
            "tree roots sorted naturally and marked expandable");
        T.True(store.GetSourceFolders(source.Id, "Set2").SequenceEqual([new("Nested", Path.Combine("Set2", "Nested"), false)]),
            "tree children exclude same-prefix sibling and other source");
        T.True(store.GetSourceFolders(other.Id, "Set2").Select(f => f.Name).SequenceEqual(["Outside"]),
            "same relative folder in second source has distinct children");

        var rootRequest = new SearchRequest(SourceId: source.Id);
        T.Eq(count + 4, store.Search(rootRequest).Total, "source root includes indexed descendants by default");
        var rootOnly = store.Search(rootRequest with { IncludeSubfolders = false });
        T.Eq(1, rootOnly.Total, "current source layer excludes all descendants");
        T.Eq(rootAudio, rootOnly.Items.Single().FullPath, "current source layer returns root file");

        var folderRequest = rootRequest with { FolderRelativePath = "Set2", Sort = "name", Limit = 1 };
        T.Eq(count + 2, store.Search(folderRequest).Total, "recursive Set2 excludes Set20 and the other source");
        var folderOnly = folderRequest with { IncludeSubfolders = false, Offset = 1 };
        var page = store.Search(folderOnly);
        var layerPrefix = store.SearchPrefix(folderOnly, 1);
        T.Eq(2, page.Total, "paged current folder counts only direct files");
        T.Eq(page.Total, layerPrefix.Total, "prefix and page count the same current folder");
        T.Eq(folderDocument, page.Items.Single().FullPath, "current folder honors page offset");
        T.Eq(folderAudio, layerPrefix.Items.Single().FullPath, "current folder prefix begins at its first file");
        T.True(store.GetAllResults(folderOnly).Select(f => f.FullPath).SequenceEqual([folderAudio, folderDocument]),
            "all results ignore paging and exclude descendants, root and sibling files");
        T.Eq(folderAudio, store.GetAllResults(folderOnly, mediaOnly: true).Single().FullPath,
            "all media results honor the current folder and media filter");
        T.Eq(count + 5, store.Search(new(NodeId: node.Id, IncludeSubfolders: false)).Total,
            "category search without a source still includes files at every depth");

        var savedLayer = store.SaveSearch("Set2 direct files", folderOnly);
        var restoredLayer = store.GetSavedSearches().Single().Request;
        T.Eq(folderOnly with { Offset = 0 }, restoredLayer, "smart list preserves the current folder option and resets the offset");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.DatabasePath, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE saved_searches SET request_json = json_remove(request_json, '$.IncludeSubfolders') WHERE id = $id";
            command.Parameters.AddWithValue("$id", savedLayer.Id);
            T.Eq(1, command.ExecuteNonQuery(), "legacy smart list fixture updated");
        }
        var legacyLayer = store.GetSavedSearches().Single().Request;
        T.True(legacyLayer.IncludeSubfolders, "legacy smart list without the option defaults to recursive search");
        T.Eq(count + 2, store.Search(legacyLayer).Total, "legacy smart list still returns descendant files");

        foreach (bool descending in new[] { false, true })
        {
            if (descending) { expectedResults.Reverse(); expectedMedia.Reverse(); }
            var request = new SearchRequest(Query: "Clip", SourceId: source.Id, FolderRelativePath: "Set2",
                Sort: "name", SortDescending: descending, Limit: pageSize);
            var firstPage = store.Search(request);
            var secondPage = store.Search(request with { Offset = pageSize });
            T.Eq(expectedResults.Count, secondPage.Total, $"folder and query total, descending={descending}");
            T.True(firstPage.Items.Concat(secondPage.Items).Select(f => f.FullPath).SequenceEqual(expectedResults.Take(2 * pageSize)),
                $"natural order across page boundary, descending={descending}");
            var media = store.GetAllResults(request with { Offset = pageSize }, mediaOnly: true);
            T.True(media.Select(f => f.FullPath).SequenceEqual(expectedMedia),
                $"whole filtered media scope ignores paging and retains order, descending={descending}");
        }

        var audio = paths[0];
        var video = paths[1];
        var image = paths[2];
        var document = paths[3];
        string[] mixed = [audio, video, image, document];
        var originalBytes = mixed.ToDictionary(path => path, File.ReadAllBytes);
        var fullTag = new string('x', 1000);
        store.SetTags(audio, "Audio, Keep");
        store.SetTags(video, "Video");
        store.SetTags(document, fullTag);
        var rejected = false;
        try { store.EditTags(mixed, "batchmarker", remove: false); }
        catch (ArgumentException) { rejected = true; }
        T.True(rejected, "batch fails when the last item's tags exceed the limit");
        var afterFailure = store.Search(new(Query: "Clip", SourceId: source.Id, FolderRelativePath: "Set2", Sort: "name", Limit: 4)).Items;
        T.True(afterFailure.Select(f => f.Tags).SequenceEqual(["Audio, Keep", "Video", "", fullTag]),
            "failure rolls back tags changed earlier in the batch");
        T.Eq(0, store.Search(new(Query: "batchmarker")).Total, "failure rolls back tag search index");

        store.SetTags(document, "Doc");
        store.EditTags([audio, video, image, document, audio], "batchmarker", remove: false);
        var tagged = store.Search(new(Query: "batchmarker", SourceId: source.Id, Sort: "name")).Items;
        T.True(tagged.Select(f => f.Tags).SequenceEqual(["Audio, Keep, batchmarker", "Video, batchmarker", "batchmarker", "Doc, batchmarker"]),
            "batch adds one searchable tag per mixed file and preserves existing tags");
        store.EditTags(mixed, "BATCHMARKER", remove: true);
        T.Eq(0, store.Search(new(Query: "batchmarker")).Total, "case-insensitive batch remove updates search");

        store.SetVideoState(video, false, "Watched");
        store.SetCoverSeconds(video, 1.25);
        store.SetFavorite(mixed, true);
        var favorites = store.Search(new(SourceId: source.Id, FavoritesOnly: true, Sort: "name")).Items;
        T.True(favorites.Select(f => f.FullPath).SequenceEqual(mixed), "batch favorite includes audio, video, image and document");
        T.True(favorites.Select(f => f.Tags).SequenceEqual(["Audio, Keep", "Video", "", "Doc"]), "batch remove and favorite preserve other tags");
        store.SetFavorite(mixed, false);
        T.Eq(0, store.Search(new(FavoritesOnly: true)).Total, "batch unfavorite clears all four favorites");
        var watched = store.Search(new(WatchState: "Watched")).Items.Single();
        T.Eq(video, watched.FullPath, "batch favorite changes preserve watch state");
        T.Eq(1.25d, watched.CoverSeconds, "batch favorite changes preserve manual cover time");

        var playlistPath = Path.Combine(target, "collection.m3u8");
        var hashName = Path.Combine(target, "#音楽 & 你好.mp3");
        var hashBytes = new byte[] { 1, 255, 2 };
        File.WriteAllBytes(hashName, hashBytes);
        originalBytes.Add(hashName, hashBytes);
        var pathsToExport = new List<string> { video, hashName, audio, hashName };
        var expectedLines = new List<string> { "#EXTM3U", Path.GetFileName(video), "." + Path.DirectorySeparatorChar + Path.GetFileName(hashName),
            Path.GetFileName(audio), "." + Path.DirectorySeparatorChar + Path.GetFileName(hashName) };
        int absoluteCount = 0;
        if (OperatingSystem.IsWindows())
        {
            char drive = char.ToUpperInvariant(target[0]) == 'Q' ? 'R' : 'Q';
            string otherVolume = $@"{drive}:\Media\別の曲.mp3";
            const string unc = @"\\example.invalid\share\未访问.mp4";
            pathsToExport.AddRange([otherVolume, unc]);
            expectedLines.AddRange([otherVolume, unc]);
            absoluteCount = 2;
        }
        var playlist = new MediaPlaylist(playlistPath, pathsToExport);
        T.Eq(absoluteCount, playlist.AbsolutePathCount, "only other roots use absolute playlist paths");
        playlist.Write();
        var savedBytes = File.ReadAllBytes(playlistPath);
        T.Eq(string.Join("\r\n", expectedLines) + "\r\n", new UTF8Encoding(false, true).GetString(savedBytes),
            "M3U8 preserves order, duplicates and UTF-8 symbols without a BOM; # path is playable");
        rejected = false;
        try { new MediaPlaylist(playlistPath, [audio, audio + "\n#EXTINF:0,injected"]).Write(overwrite: true); }
        catch (ArgumentException) { rejected = true; }
        T.True(rejected, "newline in playlist path rejected");
        T.True(savedBytes.SequenceEqual(File.ReadAllBytes(playlistPath)), "rejected export preserves existing playlist");
        T.True(originalBytes.All(file => file.Value.SequenceEqual(File.ReadAllBytes(file.Key))),
            "file management actions leave original bytes intact");
    }
}
