using FileLibrary.Core;
using Microsoft.Data.Sqlite;
using System.Reflection;

static class V082Acceptance
{
    public static async Task Run(string root)
    {
        NaturalOrderKeys();
        await DiscStructureFilter(root);
        await StartupProbe(root);
    }

    private static void NaturalOrderKeys()
    {
        var type = typeof(LibraryStore).Assembly.GetType("FileLibrary.Core.NaturalNameComparer")!;
        var compare = type.GetMethod("Compare")!.CreateDelegate<Func<string, string, int>>();
        var sortKey = type.GetMethod("SortKey")!.CreateDelegate<Func<string, byte[]>>();
        var names = new[] { "", "0", "00", "1", "01", "2", "9", "10", "a", "A", "a0", "a00", "a1b1", "a01b1",
            "a1b02", "a001b2", "a01b10", "a1c", "a-1", "a:1", "a100", "a100x2", "a100x10", "a" + new string('9', 255),
            "\u007e", "\u007f", "\u03a9", "\u03c9", "猫2", "猫10", "🎞2", "🎞10", "\uffff" };
        var keys = names.Select(sortKey).ToArray();
        T.True(Enumerable.Range(0, names.Length).All(i => Enumerable.Range(0, names.Length).All(j =>
            Math.Sign(compare(names[i], names[j])) == Math.Sign(keys[i].AsSpan().SequenceCompareTo(keys[j])))),
            "indexed binary name order preserves ordinal, numeric and deferred padding comparisons");
    }

    private static async Task DiscStructureFilter(string root)
    {
        var area = Path.Combine(root, "v082-disc");
        var media = Directory.CreateDirectory(Path.Combine(area, "media")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(area, "other")).FullName;
        var excluded = new[]
        {
            "index.clpi", "index.mpls", "index.bdmv", "index.bdjo", "index.bup", "index.ifo",
            Path.Combine("BDMV", "BACKUP", "hidden.txt"), Path.Combine("BDMV", "CLIPINF", "hidden.txt"),
            Path.Combine("BDMV", "PLAYLIST", "hidden.txt"), Path.Combine("BDMV", "AUXDATA", "hidden.txt"),
            Path.Combine("BDMV", "JAR", "hidden.txt"), Path.Combine("BDMV", "META", "hidden.txt"),
            Path.Combine("CERTIFICATE", "hidden.txt"),
            Path.Combine("ordinary", "BDMV", "PLAYLIST", "nested.txt")
        };
        var included = new[]
        {
            "movie.mkv", Path.Combine("BDMV", "STREAM", "movie.m2ts"),
            Path.Combine("BDMV", "BACKUPS", "near.txt"), Path.Combine("BDMV-extra", "PLAYLIST", "near.txt"),
            Path.Combine("CERTIFICATES", "near.txt")
        };
        foreach (var relative in excluded.Concat(included))
        {
            var path = Path.Combine(media, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "synthetic v082 disc fixture");
        }
        File.WriteAllText(Path.Combine(other, "other.txt"), "synthetic v082 scope fixture");
        using var store = new LibraryStore(Path.Combine(area, "db"));
        var node = store.AddNode("Disc fixture");
        var source = store.AddSource(node.Id, media, recursive: true);
        var otherSource = store.AddSource(node.Id, other);
        await store.ScanSourceAsync(source.Id);
        await store.ScanSourceAsync(otherSource.Id);

        T.True(!new SearchRequest().HideDiscStructure, "disc filter defaults off");
        T.Eq(excluded.Length + included.Length + 1, store.Search(new()).Total, "disc fixture indexed without filter");
        var visible = store.GetAllResults(new(HideDiscStructure: true)).Select(x => x.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        T.Eq(included.Length + 1, visible.Count, "disc filter excludes structure globally");
        foreach (var relative in included)
            T.True(visible.Contains(Path.Combine(media, relative)), $"disc filter preserves {relative}");
        foreach (var relative in excluded)
            T.True(!visible.Contains(Path.Combine(media, relative)), $"disc filter excludes {relative}");
        T.Eq(2, store.Search(new(Query: "movie", HideDiscStructure: true)).Total,
            "disc filter combines with query");
        T.Eq(included.Length, store.Search(new(SourceId: source.Id, HideDiscStructure: true)).Total,
            "disc filter applies to selected source");
        T.Eq(1, store.Search(new(SourceId: otherSource.Id, HideDiscStructure: true)).Total,
            "disc filter preserves unrelated source");
        T.Eq(0, store.Search(new(SourceId: source.Id, Query: "hidden", HideDiscStructure: true)).Total,
            "disc filter excludes hidden matches within source");
        T.Eq(1, store.Search(new(SourceId: source.Id, FolderRelativePath: "BDMV", Query: "movie",
            HideDiscStructure: true)).Total, "disc filter combines with folder scope");
    }

    private static async Task StartupProbe(string root)
    {
        var area = Path.Combine(root, "v082-startup");
        var files = Directory.CreateDirectory(Path.Combine(area, "files")).FullName;
        var audio = Directory.CreateDirectory(Path.Combine(area, "audio")).FullName;
        var old = Path.Combine(files, "old.txt");
        File.WriteAllText(old, "old fixture");
        var created = new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var modified = new DateTime(2021, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        if (OperatingSystem.IsWindows())
        {
            File.SetCreationTimeUtc(old, created);
            File.SetLastWriteTimeUtc(old, modified);
        }
        using var store = new LibraryStore(Path.Combine(area, "db"));
        var node = store.AddNode("Startup fixture");
        var source = store.AddSource(node.Id, files);
        await store.ScanSourceAsync(source.Id);
        var scannedAt = store.GetSources().Single(x => x.Id == source.Id).LastScanUtc;
        T.True(scannedAt.HasValue, "initial source scan has timestamp");
        var pending = Path.Combine(files, "pending.txt");
        File.WriteAllText(pending, "pending fixture");
        T.True(await Reconcile(store, source.Id) is null,
            "startup probe returns no scan report for indexed online root");
        T.Eq(scannedAt, store.GetSources().Single(x => x.Id == source.Id).LastScanUtc,
            "startup probe does not advance scan timestamp");
        T.Eq(0, store.Search(new(SourceId: source.Id, Query: "pending")).Total,
            "startup probe leaves new file for watcher or manual scan");

        var manual = await store.ScanSourceAsync(source.Id);
        T.Eq(1, manual.Added, "manual scan discovers file after startup probe");
        T.Eq(1, store.Search(new(SourceId: source.Id, Query: "pending")).Total,
            "manual scan indexes pending file");

        if (OperatingSystem.IsWindows())
        {
            T.Eq(created, File.GetCreationTimeUtc(old), "backfill fixture creation time");
            T.Eq(modified, File.GetLastWriteTimeUtc(old), "backfill fixture modification time");
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
                   { DataSource = Path.Combine(area, "db", "library.db"), Pooling = false }.ToString()))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "UPDATE entries SET created=$modified WHERE source_id=$source AND name='old.txt'";
                command.Parameters.AddWithValue("$modified", modified.ToString("O"));
                command.Parameters.AddWithValue("$source", source.Id);
                T.Eq(1, command.ExecuteNonQuery(), "backfill fixture updates one indexed entry");
            }
            var backfill = await Reconcile(store, source.Id, fullScan: true);
            T.Eq(0, backfill?.Updated, "background full scan backfills creation without reporting updated file");
            T.Eq(created, store.Search(new(SourceId: source.Id, Query: "old")).Items.Single().CreatedUtc,
                "background full scan persists creation backfill");
        }

        var moved = Path.Combine(area, "files-offline");
        Directory.Move(files, moved);
        var unavailable = await Reconcile(store, source.Id);
        T.Eq("Offline", unavailable?.Status, "startup probe detects unavailable root");
        T.Eq(2, store.Search(new(SourceId: source.Id)).Total, "offline probe retains old index");
        Directory.Move(moved, files);
        var restored = await Reconcile(store, source.Id);
        T.Eq("Online", restored?.Status, "recovered root receives full reconciliation");

        var audioSource = store.AddSource(node.Id, audio);
        await store.ScanSourceAsync(audioSource.Id);
        store.SetAudioInboxSource(audioSource.Id, true);
        File.WriteAllText(Path.Combine(audio, "audio-pending.txt"), "synthetic audio source fixture");
        var audioReport = await Reconcile(store, audioSource.Id);
        T.Eq(1, audioReport?.Added, "audio-enabled source scans at startup");
    }

    private static Task<ScanReport?> Reconcile(LibraryStore store, string sourceId, bool fullScan = false) =>
        (Task<ScanReport?>)typeof(LibraryStore).GetMethod("ReconcileSourceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(store, [sourceId, CancellationToken.None, fullScan])!;
}
