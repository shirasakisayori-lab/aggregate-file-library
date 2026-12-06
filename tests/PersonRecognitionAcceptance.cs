using System.Runtime.Versioning;
using FileLibrary.Core;
using Microsoft.Data.Sqlite;

[SupportedOSPlatform("windows")]
internal static class PersonRecognitionAcceptance
{
    private const RecognitionDomain Real = RecognitionDomain.RealPerson;
    private const RecognitionDomain Anime = RecognitionDomain.AnimeCharacter;
    private static readonly byte[] Crop = [0xff, 0xd8, 0xff, 0xfe, 0x00, 0x03, 0x41, 0xff, 0xd9];

    public static async Task Run(string root)
    {
        var area = Path.Combine(root, "person-recognition");
        await ScopeAndCache(Path.Combine(area, "scope"));
        await Privacy(Path.Combine(area, "privacy"));
        await ReviewAndWrite(Path.Combine(area, "review"));
        await Migration(Path.Combine(area, "migration"));
    }

    private static async Task ScopeAndCache(string area)
    {
        var media = Path.Combine(area, "media");
        Sample(media, "people/a.jpg");
        Sample(media, "people/empty.jpg");
        Sample(media, "people/retry.jpg");
        Sample(media, "people/nested/clip.mp4");
        Sample(media, "people-more/prefix.jpg");
        Sample(media, "other/picked.jpg");
        Sample(media, "other/unselected.jpg");
        Sample(media, "other/notes.txt");
        using var store = new LibraryStore(Path.Combine(area, "data"));
        var source = store.AddSource(store.AddNode("Synthetic media").Id, media, recursive: true);
        await store.ScanSourceAsync(source.Id);
        var folder = new PersonFolder(source.Id, "people", false, false);
        var recursive = folder with { IncludeSubfolders = true };
        var other = folder with { RelativePath = "other" };
        var picked = store.Search(new(SourceId: source.Id, FolderRelativePath: "other")).Items;
        var selected = new PersonFiles([picked.Single(f => f.Name == "picked.jpg"), picked.Single(f => f.Name == "notes.txt")], false);
        using var real = new Engine(Real, (name, attempt) => name switch
        {
            "empty.jpg" => [],
            "retry.jpg" when attempt == 1 => throw new IOException("Synthetic inference failure."),
            "clip.mp4" =>
            [
                Face(Real, 0, 0.52, seconds: 1),
                Face(Real, 0.70f, 0.20, seconds: 1, x: 0.55, direction: -1),
                Face(Real, 0.70f, 0.91, seconds: 2, x: 0.12),
            ],
            _ => [Face(Real, 0)]
        });
        using var anime = new Engine(Anime, (_, _) => [Face(Anime, 0)]);
        T.True(store.GetRememberedPersonFolder(folder, Real) is null, "recognition folder starts unremembered");
        T.Eq(0L, Count(store.DatabasePath, "face_scans"), "source indexing alone performs no recognition");
        T.Eq(new PersonScanReport(3, 0, 1, 1, 1), await store.RunPersonScanAsync(folder, real, rememberFolder: true),
            "nonrecursive recognition evaluates only direct media and distinguishes outcomes");
        T.True(real.Calls.Keys.ToHashSet().SetEquals(["a.jpg", "empty.jpg", "retry.jpg"]), "nested, prefix and other paths never reach engine");
        T.Eq(3L, Count(store.DatabasePath, "face_scans"), "only direct files get recognition state");
        T.Eq("Failed", Sql(store.DatabasePath, "SELECT status FROM face_scans WHERE status='Failed'") as string, "failure is persisted");
        T.True(store.GetRememberedPersonFolder(recursive, Real) is { IncludeSubfolders: false } &&
            store.GetRememberedPersonFolder(folder, Anime) is null, "remembered recursion belongs to the folder and domain");

        T.Eq(new PersonScanReport(4, 2, 2, 0, 0), await store.RunPersonScanAsync(recursive, real),
            "recursive scan reuses Processed and NoFace, retries Failed and discovers nested video");
        T.Eq(1, real.Calls["a.jpg"], "processed face bypasses engine on cache reuse");
        T.Eq(1, real.Calls["empty.jpg"], "NoFace bypasses engine on cache reuse");
        T.Eq(2, real.Calls["retry.jpg"], "failure is retried exactly once");
        T.True(!real.Calls.ContainsKey("prefix.jpg"), "recursive scope excludes a same-prefix sibling folder");
        var results = store.GetPersonOccurrences(recursive, Real);
        T.Eq(4, results.Count, "recursive image and video occurrences");
        var imageResults = results.Where(result => result.FrameSeconds is null).ToArray();
        T.True(imageResults.Length == 2 && imageResults.All(result => result.Match == PersonMatch.High)
            && imageResults[0].ClusterId is not null && imageResults[0].ClusterId == imageResults[1].ClusterId,
            "two images with identical real embeddings share a confident cluster");
        var video = results.Where(result => result.File.Name == "clip.mp4").ToArray();
        T.Eq(2, video.Length, "video merges similar embeddings across frames and retains separate faces in the same frame");
        T.True(video.Any(result => result.FrameSeconds == 2 && result.Sharpness == 0.91) &&
            video.Any(result => result.FrameSeconds == 1), "merged video track keeps its sharpest frame");
        T.Eq(3, store.GetPersonOccurrences(recursive, Real, PersonQualityFilter.BestCloseUp).Count, "quality filter exposes best close-ups only");
        T.Eq(1, store.GetPersonOccurrences(recursive, Real, PersonQualityFilter.Blurry).Count, "quality filter exposes the remaining blurry face");
        T.True(store.GetPersonOccurrences(recursive, Anime).Count == 0, "real results are absent in anime domain");

        T.Eq(new PersonScanReport(1, 0, 1, 0, 0), await store.RunPersonScanAsync(selected, real), "selection indexes only the requested media");
        T.True(real.Calls.ContainsKey("picked.jpg") && !real.Calls.ContainsKey("unselected.jpg") && !real.Calls.ContainsKey("notes.txt"),
            "unselected media and selected text never reach engine");
        T.Eq(5L, Count(store.DatabasePath, "face_scans"), "unselected file never receives a scan record");
        var outside = store.GetPersonOccurrences(other, Real).Single();
        T.True(store.ReadPersonCrop(recursive, Real, outside.Id) is null, "crop cannot escape selected folder");
        T.True(store.ReadPersonCrop(selected, Real, outside.Id)?.SequenceEqual(Crop) == true, "selected occurrence exposes its stored crop");

        var faceId = results.First(result => result.File.Name == "a.jpg").Id;
        var first = new PersonFiles([store.Search(new(SourceId: source.Id)).Items.Single(f => f.Name == "a.jpg")], false);
        T.Eq(new PersonScanReport(1, 0, 1, 0, 0), await store.RunPersonScanAsync(first, anime),
            "anime analyzes media despite its real cache");
        var animeId = store.GetPersonOccurrences(first, Anime).Single().Id;
        T.True(store.ReadPersonCrop(first, Anime, faceId) is null && store.ReadPersonCrop(first, Real, animeId) is null,
            "face IDs cannot cross recognition domains");
        T.True(store.ReadPersonCrop(first, Real, faceId)?.SequenceEqual(Crop) == true, "anime scan leaves real cache accessible");

        T.Eq(5, await store.ClearPersonFolderAsync(folder), "clear removes both domains and nested scan state under the requested folder");
        T.True(store.GetPersonOccurrences(recursive, Real).Count == 0 && store.GetPersonOccurrences(recursive, Anime).Count == 0,
            "clear invalidates all folder results");
        T.True(store.ReadPersonCrop(first, Real, faceId) is null && store.ReadPersonCrop(first, Anime, animeId) is null,
            "clear invalidates face crop access");
        T.Eq(1L, Count(store.DatabasePath, "face_scans"), "clear leaves unrelated scan state");
        T.Eq(1L, Count(store.DatabasePath, "face_occurrences"), "occurrence rows and embedded JPEG blobs cascade out");
        T.Eq(0L, Count(store.DatabasePath, "person_clusters"), "clear prunes the empty unnamed cluster");
        T.True(store.ReadPersonCrop(other, Real, outside.Id)?.SequenceEqual(Crop) == true, "clear preserves unrelated JPEG");
    }

    private static async Task Privacy(string area)
    {
        var media = Path.Combine(area, "public");
        var vault = Path.Combine(media, "secret");
        Sample(media, "open.jpg");
        Sample(vault, "hidden.jpg");
        using var store = new LibraryStore(Path.Combine(area, "data"));
        var parent = store.AddSource(store.AddNode("Parent").Id, media, recursive: true);
        var child = store.AddSource(store.AddNode("Child").Id, vault, recursive: true);
        await store.ScanSourceAsync(parent.Id);
        await store.ScanSourceAsync(child.Id);
        using var real = new Engine(Real, (_, _) => [Face(Real, 0)]);
        var whole = new PersonFolder(parent.Id, "", true, false);
        var overlap = whole with { RelativePath = "secret" };
        var oldSelection = new PersonFiles(store.Search(new(SourceId: parent.Id, FolderRelativePath: "secret")).Items, false);
        await store.RunPersonScanAsync(whole, real);
        await store.RunPersonScanAsync(overlap, real, rememberFolder: true);
        var publicHidden = store.GetPersonOccurrences(oldSelection, Real).Single().Id;
        T.True(store.ReadPersonCrop(oldSelection, Real, publicHidden) is not null, "overlap has public recognizer data before reclassification");

        store.SetSourcePrivate(child.Id, true);
        T.Eq(1L, Count(store.DatabasePath, "face_scans"), "private reclassification purges public scan rows under an overlapping source");
        T.Eq(1L, Count(store.DatabasePath, "face_occurrences"), "private reclassification purges overlapping public crop blobs");
        T.Eq(0L, Count(store.DatabasePath, "person_scan_scopes"), "private reclassification purges remembered public subfolder");
        T.True(store.GetPersonOccurrences(oldSelection, Real).Count == 0 && store.ReadPersonCrop(oldSelection, Real, publicHidden) is null,
            "previous selection cannot access reclassified files");
        var oldCalls = real.Calls["hidden.jpg"];
        T.Eq(0, (await store.RunPersonScanAsync(oldSelection, real)).Total, "previous selection cannot trigger new public recognition");
        T.Eq(oldCalls, real.Calls["hidden.jpg"], "previous selection does no inference");

        var privateFolder = new PersonFolder(child.Id, "", true, true);
        await store.RunPersonScanAsync(privateFolder, real, rememberFolder: true);
        var privateFace = store.GetPersonOccurrences(privateFolder, Real).Single();
        T.True(store.ReadPersonCrop(privateFolder, Real, privateFace.Id)?.SequenceEqual(Crop) == true, "private space can read its own face crop");
        T.True(store.ReadPersonCrop(whole, Real, privateFace.Id) is null && store.GetPersonOccurrences(whole, Real).Single().File.Name == "open.jpg",
            "public parent exposes neither private JPEG nor private occurrence");
        var flipped = new PersonFiles([privateFace.File], false);
        T.Eq(0, (await store.RunPersonScanAsync(flipped, real)).Total, "selecting a private file as public cannot trigger inference");
        store.SetSourcePrivate(child.Id, false);
        T.True(store.GetPersonOccurrences(privateFolder with { PrivacyMode = false }, Real).Count == 0,
            "returning a source to public does not expose its private results");
        T.Eq(1L, Count(store.DatabasePath, "face_occurrences"), "returning to public removes the private JPEG blob");
        T.Eq(0L, Count(store.DatabasePath, "person_scan_scopes"), "returning to public removes the private remembered scope");
    }

    private static async Task ReviewAndWrite(string area)
    {
        var media = Path.Combine(area, "media");
        var namedPath = Sample(media, "named/portrait.jpg");
        var candidatePath = Sample(media, "candidates/possible.jpg");
        Sample(media, "outside/unpicked.jpg");
        using var store = new LibraryStore(Path.Combine(area, "data"));
        var source = store.AddSource(store.AddNode("Reviewed media").Id, media, recursive: true);
        await store.ScanSourceAsync(source.Id);
        var known = new PersonFolder(source.Id, "named", false, false);
        var candidates = known with { RelativePath = "candidates" };
        using var real = new Engine(Real, (name, _) => [Face(Real, name == "possible.jpg" ? .60f : 0)]);
        await store.RunPersonScanAsync(known, real);
        var singleton = store.GetPersonOccurrences(known, Real).Single();
        await store.ReviewPersonOccurrenceAsync(known, Real, singleton.Id, name: "合成人物");
        await store.RunPersonScanAsync(candidates, real);
        var suggested = store.GetPersonOccurrences(candidates, Real).Single();
        T.True(suggested.Match == PersonMatch.Suggested && suggested.ClusterName == "合成人物",
            "borderline match to a named cluster remains suggested");
        await store.ReviewPersonOccurrenceAsync(candidates, Real, suggested.Id);
        var confirmed = store.GetPersonOccurrences(candidates, Real).Single();
        T.True(confirmed.Match == PersonMatch.High && confirmed.ClusterId != null, "confirmation makes the occurrence eligible for a batch");
        var tags = await store.ApplyPersonClusterAsync(candidates, Real, confirmed.ClusterId!, asGroup: false);
        T.True(tags is { ItemCount: 1 } && store.Search(new(TagFilter: "合成人物")).Items.Single().FullPath == candidatePath,
            "reviewed tag batch only modifies files in the active scope");
        T.True((await store.UndoAiBatchAsync(tags!.Id)).Restored == 1 && store.Search(new(TagFilter: "合成人物")).Total == 0,
            "person tag batch is undoable");
        var group = await store.ApplyPersonClusterAsync(candidates, Real, confirmed.ClusterId!, asGroup: true);
        T.True(group is { ItemCount: 1 } && store.GetFileGroups().Single().FileCount == 1, "reviewed group batch is scoped");
        T.True((await store.UndoAiBatchAsync(group!.Id)).Restored == 1 && store.GetFileGroups().Count == 0,
            "person group batch undo removes the unused group");
        T.Eq("synthetic media", File.ReadAllText(namedPath), "review, application and undo do not rewrite media");

        bool rejected = false;
        try { store.PrepareFolderCreation(source.Id, "", false); }
        catch (IOException) { rejected = true; }
        T.True(rejected, "new folder requires source write permission");
        store.SetSourceAllowRecycle(source.Id, true);
        var stamp = store.PrepareFolderCreation(source.Id, "", false);
        Directory.SetLastWriteTimeUtc(media, stamp.ModifiedUtc.AddSeconds(-10));
        rejected = false;
        try { await store.CreateFolderAsync(source.Id, "", false, stamp, "stale"); }
        catch (IOException) { rejected = true; }
        T.True(rejected && !Directory.Exists(Path.Combine(media, "stale")), "new folder revalidates the parent stamp");
        await store.CreateFolderAsync(source.Id, "", false, store.PrepareFolderCreation(source.Id, "", false), "empty");
        T.True(Directory.Exists(Path.Combine(media, "empty")) && store.GetSourceFolders(source.Id).Any(f => f.Name == "empty"),
            "a newly created empty directory appears immediately");
    }

    private static async Task Migration(string area)
    {
        var media = Path.Combine(area, "media");
        var original = Sample(media, "retained.jpg");
        var data = Path.Combine(area, "data");
        string sourceId, savedId;
        long entryId;
        using (var seed = new LibraryStore(data))
        {
            sourceId = seed.AddSource(seed.AddNode("Migration media").Id, media).Id;
            await seed.ScanSourceAsync(sourceId);
            seed.SetTags(original, "v7-retained");
            entryId = seed.Search(new()).Items.Single().Id;
            savedId = seed.SaveSearch("Retained query", new(TagFilter: "v7-retained")).Id;
        }
        var database = Path.Combine(data, "library.db");
        Sql(database, PersonMigrationFixture.RemoveV8Objects + "PRAGMA user_version=7;");
        using (var upgraded = new LibraryStore(data))
        {
            T.Eq(9L, Convert.ToInt64(Sql(database, "PRAGMA user_version")), "v7 library upgrades to schema 9");
            T.Eq(4L, Convert.ToInt64(Sql(database, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('person_scan_scopes','person_clusters','face_scans','face_occurrences')")),
                "v8 installs all four recognition tables");
            T.Eq(0L, Count(database, "face_scans"), "migration never analyzes existing media");
            var indexed = upgraded.Search(new()).Items.Single();
            T.True(indexed.Id == entryId && indexed.SourceId == sourceId && indexed.Tags == "v7-retained" &&
                upgraded.GetSavedSearches().Single().Id == savedId, "migration retains original indexed data, labels and saved search");
        }
        var backup = Directory.GetFiles(Path.Combine(data, "backups"), "*before-v8*.db").Single();
        T.Eq(7L, Convert.ToInt64(Sql(backup, "PRAGMA user_version")), "before-v8 snapshot remains at schema 7");
        T.Eq(0L, Convert.ToInt64(Sql(backup, "SELECT count(*) FROM sqlite_master WHERE name='face_scans'")), "v7 snapshot predates recognition tables");
        T.Eq(entryId, Convert.ToInt64(Sql(backup, "SELECT id FROM entries WHERE tags='v7-retained'")), "snapshot retains indexed data and labels");
        T.Eq("synthetic media", File.ReadAllText(original), "migration leaves original file bytes intact");
    }

    private static PersonFeature Face(RecognitionDomain domain, float similarity, double sharpness = 0.9,
        double? seconds = null, double x = 0.1, float direction = 1)
    {
        var vector = new float[domain == Real ? 512 : 768];
        if (similarity == 0)
            vector[0] = 1;
        else
        {
            vector[0] = similarity;
            vector[1] = direction * MathF.Sqrt(1 - similarity * similarity);
        }
        return new(new(x, 0.1, 0.35, 0.35), vector, 0.95, sharpness, 0.8, 0.1225, Crop, seconds);
    }

    private static string Sample(string root, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(root, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "synthetic media");
        return path;
    }

    private static long Count(string database, string table) => Convert.ToInt64(Sql(database, $"SELECT count(*) FROM {table}"));

    private static object? Sql(string database, string statement)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = statement;
        return command.ExecuteScalar();
    }

    private sealed class Engine(RecognitionDomain domain, Func<string, int, IReadOnlyList<PersonFeature>> analyze) : IPersonRecognitionEngine
    {
        public RecognitionDomain Domain => domain;
        public string ModelKey => "acceptance-stub";
        public Dictionary<string, int> Calls { get; } = [];
        public Task<IReadOnlyList<PersonFeature>> AnalyzeAsync(FileItem file, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int attempt = Calls.GetValueOrDefault(file.Name) + 1;
            Calls[file.Name] = attempt;
            return Task.FromResult(analyze(file.Name, attempt));
        }
        public void Dispose() { }
    }
}

internal static class PersonMigrationFixture
{
    // Existing migration fixtures start from the current schema before removing newer objects.
    public const string RemoveV8Objects = """
        DROP TABLE IF EXISTS index_exclusions;
        DROP TRIGGER IF EXISTS person_source_scope_changed;
        DROP TRIGGER IF EXISTS person_new_private_root;
        DROP TRIGGER IF EXISTS person_identity_changed;
        DROP TRIGGER IF EXISTS person_entry_changed;
        DROP TABLE IF EXISTS face_occurrences;
        DROP TABLE IF EXISTS face_scans;
        DROP TABLE IF EXISTS person_clusters;
        DROP TABLE IF EXISTS person_scan_scopes;
        DROP TABLE IF EXISTS created_source_folders;
        """;
}
