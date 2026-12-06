using System.Text;
using FileLibrary.Core;
using Microsoft.Data.Sqlite;

static class AudioInboxAcceptance
{
    public static async Task Run(string root)
    {
        var area = Directory.CreateDirectory(Path.Combine(root, "audio-inbox")).FullName;
        var local = Directory.CreateDirectory(Path.Combine(area, "local")).FullName;
        var sync = Directory.CreateDirectory(Path.Combine(area, "sync")).FullName;
        var data = Path.Combine(area, "database");
        var clock = new TestClock();
        var old = Path.Combine(local, "已有.wav");
        Wave(old);
        string localId, syncId, nodeId, savedId;
        long oldId;
        using (var store = new LibraryStore(data, clock: clock))
        {
            nodeId = store.AddNode("音频验收").Id;
            localId = store.AddSource(nodeId, local).Id;
            syncId = store.AddSource(nodeId, sync).Id;
            await store.ScanSourceAsync(localId);
            store.SetTags(old, "原标签");
            oldId = store.Search(new()).Items.Single().Id;
            savedId = store.SaveSearch("原搜索", new(Query: "原标签")).Id;
        }

        var database = Path.Combine(data, "library.db");
        Db(database, PersonMigrationFixture.RemoveV8Objects + "DROP TABLE ai_batch_job_items; DROP TABLE ai_batch_created_groups; DROP TABLE audio_inbox; DROP TABLE audio_inbox_sources; DROP TABLE audio_inbox_settings; DROP TABLE group_members; DROP TABLE file_groups; DROP TABLE file_tag_tokens; DROP TABLE ai_batch_items; DROP TABLE ai_batches; ALTER TABLE sources DROP COLUMN allow_recycle; PRAGMA user_version=3;");
        var ready = Path.Combine(local, "#新曲 & 音楽.wav");
        var renamed = Path.Combine(local, "#改名 & 音楽.wav");
        var incoming = Path.Combine(sync, "同步.wav");
        var temp = Path.Combine(sync, "等待.wav.tmp");
        var compoundTemp = Path.Combine(sync, "下载中.partial.wav");
        var incomplete = Path.Combine(sync, "残缺.wav");
        var locked = Path.Combine(local, "写入.wav");
        var changing = Path.Combine(local, "变动.wav");
        var skipped = Path.Combine(local, "停用期间.wav");
        var resumed = Path.Combine(local, "恢复后.wav");
        var originalBytes = new Dictionary<string, byte[]>();
        long readyId, syncEntryId;
        string identity;
        string backup;
        using (var store = new LibraryStore(data, clock: clock))
        {
            T.Eq(9L, Db(database, "PRAGMA user_version;"), "v3 database migrates to schema 9");
            T.Eq(nodeId, store.GetNodes().Single().Id, "v3 category id retained");
            T.Eq(oldId, store.Search(new()).Items.Single().Id, "v3 audio index id retained");
            T.Eq("原标签", store.Search(new()).Items.Single().Tags, "v3 audio tag retained");
            T.Eq(savedId, store.GetSavedSearches().Single().Id, "v3 saved search retained");
            var preUpgrade = Directory.GetFiles(Path.Combine(data, "backups"), "*before-v8*.db").Single();
            var restoredOld = Path.Combine(area, "restore-v3");
            LibraryStore.RestoreBackup(preUpgrade, restoredOld);
            var restoredDatabase = Path.Combine(restoredOld, "library.db");
            T.Eq(3L, Db(restoredDatabase, "PRAGMA user_version;"), "restored upgrade backup is still schema 3");
            T.Eq(oldId, Db(restoredDatabase, "SELECT id FROM entries;"), "schema 3 backup contains old index");
            T.Eq(0L, Db(restoredDatabase, "SELECT count(*) FROM sqlite_master WHERE name='audio_inbox';"), "schema 3 backup predates inbox tables");

            T.True(store.GetAudioInboxSources().All(s => !s.IsEnabled && !s.HasBaseline), "migration does not enroll sources");
            store.SetAudioInboxSource(localId, true);
            store.SetAudioInboxSource(syncId, true, folderSync: true);
            T.Eq(0, store.AddExistingAudioToInbox([oldId]), "explicit enrollment needs a baseline");
            await store.ScanSourceAsync(localId);
            await store.ScanSourceAsync(syncId);
            T.True(store.GetAudioInboxSources().All(s => s.IsEnabled && s.HasBaseline), "successful scans establish baselines");
            T.Eq(0, store.GetAudioInboxEntries(true).Count, "baseline audio absent from queue and history");
            T.Eq(1, store.AddExistingAudioToInbox([oldId, oldId]), "explicit enrollment of existing audio is distinct");
            T.Eq(0, store.AddExistingAudioToInbox([oldId]), "existing audio cannot be enrolled twice");
            T.Eq(AudioInboxState.Waiting, Entry(store, old).State, "explicitly added audio starts waiting");
            T.Eq(0, store.ActOnAudioInbox([Entry(store, old).Id], AudioInboxAction.Confirm), "waiting audio cannot bypass readiness");

            foreach (var file in new[] { ready, incoming, temp, compoundTemp, locked, changing }) Wave(file);
            Wave(incomplete, truncated: true);
            foreach (var file in new[] { old, incoming, temp, compoundTemp, incomplete, locked })
                originalBytes.Add(file, File.ReadAllBytes(file));
            originalBytes.Add(renamed, File.ReadAllBytes(ready));
            await store.ScanSourceAsync(localId);
            await store.ScanSourceAsync(syncId);
            T.Eq(6, store.CountAudioInbox(), "queue includes actual audio and skips both temporary names");
            T.True(!store.GetAudioInboxEntries(true).Any(e => e.FullPath == temp || e.FullPath == compoundTemp), "temporary files never enter inbox history");
            readyId = Entry(store, ready).Id;
            identity = Entry(store, ready).Identity;
            syncEntryId = Entry(store, incoming).Id;
            T.True(!await store.CheckPendingAudioAsync(), "no early stability sample");
            using (var writer = new FileStream(locked, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                for (var i = 1; i <= 3; i++)
                {
                    await Tick(store, clock);
                    T.Eq(i < 3 ? AudioInboxState.Waiting : AudioInboxState.Ready, Entry(store, ready).State, $"local WAV state after sample {i}");
                    T.Eq(AudioInboxState.Waiting, Entry(store, locked).State, $"writer held on sample {i}");
                    if (i == 1) T.True(!await store.CheckPendingAudioAsync(), "same instant cannot count twice");
                    if (i == 2)
                    {
                        Wave(changing, sampleBytes: 16);
                        originalBytes.Add(changing, File.ReadAllBytes(changing));
                        await store.ScanSourceAsync(localId);
                    }
                }
            }
            T.Eq(AudioInboxState.Waiting, Entry(store, changing).State, "changed WAV lost its earlier two samples");
            T.Eq(AudioInboxState.Waiting, Entry(store, incomplete).State, "truncated WAV cannot become ready");
            T.True(Entry(store, incomplete).Note.Length > 0, "truncated WAV carries a wait reason");
            T.Eq(AudioInboxState.NeedsReview, Entry(store, old).State, "existing enrollment requires review even for complete local WAV");
            T.Eq(AudioInboxState.NeedsReview, Entry(store, incoming).State, "complete FolderSync WAV requires review");
            T.Eq(0, store.GetAudioInboxFiles([syncEntryId, Entry(store, changing).Id]).Count, "unconfirmed or waiting rows cannot export");
            T.Eq(1, store.ActOnAudioInbox([syncEntryId, syncEntryId], AudioInboxAction.Confirm), "confirm applies once per item");
            T.Eq(0, store.ActOnAudioInbox([syncEntryId], AudioInboxAction.Confirm), "already ready is not confirmed again");
            T.Eq(AudioInboxState.Ready, Entry(store, incoming).State, "confirmed audio becomes ready");

            File.Move(ready, renamed);
            await store.ScanSourceAsync(localId);
            T.Eq(readyId, Entry(store, renamed).Id, "rename retains inbox id");
            T.Eq(identity, Entry(store, renamed).Identity, "rename retains file identity");
            T.Eq(AudioInboxState.Ready, Entry(store, renamed).State, "rename retains ready state");
            var selection = store.GetAudioInboxFiles([syncEntryId, Entry(store, incomplete).Id, readyId]);
            T.True(selection.Select(e => e.FullPath).SequenceEqual([incoming, renamed]), "export selection excludes unreadable and keeps chosen order");
            var playlist = Path.Combine(area, "待整理.m3u8");
            new MediaPlaylist(playlist, selection.Select(e => e.FullPath)).Write();
            T.True(File.ReadAllLines(playlist, new UTF8Encoding(false, true)).SequenceEqual(
                new[] { "#EXTM3U", Path.GetRelativePath(area, incoming), Path.GetRelativePath(area, renamed) }),
                "inbox export contains UTF-8 playable paths for ready items only");

            Directory.Move(sync, sync + "-offline");
            var offline = await store.ScanSourceAsync(syncId);
            T.True(offline.Status != "Online", "offline source scan reports unavailability");
            T.True(!Entry(store, incoming).Available, "offline audio remains visible but unavailable");
            T.Eq(AudioInboxState.Ready, Entry(store, incoming).State, "offline scan preserves state");
            T.Eq(0, store.GetAudioInboxFiles([syncEntryId]).Count, "offline ready audio cannot export");
            Directory.Move(sync + "-offline", sync);
            await store.ScanSourceAsync(syncId);
            T.True(Entry(store, incoming).Available, "returning source makes same item available");
            T.Eq(syncEntryId, Entry(store, incoming).Id, "returning source preserves item id");

            T.Eq(1, store.ActOnAudioInbox([readyId], AudioInboxAction.Complete), "complete marks only the selected item");
            T.Eq(1, store.ActOnAudioInbox([syncEntryId], AudioInboxAction.Ignore), "ignore marks only the selected item");
            T.Eq(0, store.GetAudioInboxFiles([readyId, syncEntryId]).Count, "processed and ignored rows cannot export");
            T.True(!store.GetAudioInboxEntries().Any(e => e.Id == readyId || e.Id == syncEntryId), "processed and ignored rows appear only in history");
            store.SetAudioInboxPaused(true);
            T.True(!await store.CheckPendingAudioAsync(), "pause blocks pending checks");
            backup = store.CreateBackup();
        }

        using (var store = new LibraryStore(data, clock: clock))
        {
            T.True(store.AudioInboxPaused, "pause persists across restart");
            T.Eq(AudioInboxState.Processed, Entry(store, renamed).State, "processed state persists across restart");
            T.Eq(AudioInboxState.Ignored, Entry(store, incoming).State, "ignored state persists across restart");
            T.True(store.GetAudioInboxSources().Single(s => s.Source.Id == syncId).IsFolderSync, "FolderSync marking persists");
            store.SetAudioInboxPaused(false);
            store.SetAudioInboxSource(localId, false);
            Wave(skipped);
            originalBytes.Add(skipped, File.ReadAllBytes(skipped));
            await store.ScanSourceAsync(localId);
            T.True(!store.GetAudioInboxEntries(true).Any(e => e.FullPath == skipped), "disabled source still indexes but does not collect");
            T.Eq(1, store.Search(new(Query: "停用期间")).Total, "disabled inbox does not disable library indexing");
            store.SetAudioInboxSource(localId, true);
            await store.ScanSourceAsync(localId);
            T.True(!store.GetAudioInboxEntries(true).Any(e => e.FullPath == skipped), "re-enabled source baselines its backlog");
            T.Eq(AudioInboxState.Processed, Entry(store, renamed).State, "re-baseline preserves previous history");
            Wave(resumed);
            originalBytes.Add(resumed, File.ReadAllBytes(resumed));
            await store.ScanSourceAsync(localId);
            T.Eq(AudioInboxState.Waiting, Entry(store, resumed).State, "re-enabled source collects future audio");
            T.Eq(1, store.ActOnAudioInbox([syncEntryId], AudioInboxAction.Reopen), "reopen returns ignored audio to waiting");
            T.Eq(AudioInboxState.Waiting, Entry(store, incoming).State, "reopened audio requires revalidation");
            T.Eq(0, store.ActOnAudioInbox([syncEntryId], AudioInboxAction.Reopen), "active queue item cannot be reopened again");
            for (var i = 0; i < 3; i++) await Tick(store, clock);
            T.Eq(AudioInboxState.NeedsReview, Entry(store, incoming).State, "reopened FolderSync audio requires confirmation again");
            T.Eq(syncEntryId, Entry(store, incoming).Id, "reopen keeps persistent item id");
            T.Eq(AudioInboxState.Ready, Entry(store, changing).State, "changed WAV becomes ready after fresh stable samples");
            T.Eq(AudioInboxState.Ready, Entry(store, locked).State, "closed writer allows fresh stability observations");
        }

        var restoredNew = Path.Combine(area, "restore-v5");
        LibraryStore.RestoreBackup(backup, restoredNew);
        T.Eq(9L, Db(Path.Combine(restoredNew, "library.db"), "PRAGMA user_version;"), "manual backup restores schema 9");
        using (var store = new LibraryStore(restoredNew, clock: clock))
        {
            T.True(store.AudioInboxPaused, "schema 8 backup restores settings");
            T.Eq(readyId, Entry(store, renamed).Id, "schema 8 backup restores inbox identity");
            T.Eq(AudioInboxState.Processed, Entry(store, renamed).State, "schema 8 backup restores processed history");
            T.Eq(AudioInboxState.Ignored, Entry(store, incoming).State, "schema 8 backup restores ignored history");
            T.Eq(oldId, store.Search(new(Query: "原标签")).Items.Single().Id, "schema 8 backup preserves old index and tags");
        }
        T.True(originalBytes.All(e => e.Value.SequenceEqual(File.ReadAllBytes(e.Key))), "inbox scans, actions, export and restore leave original audio bytes unchanged");
        T.True(!File.Exists(ready), "inbox did not recreate old filename after controlled rename");
        await RelocatedReadyWave(root);
    }

    private static async Task RelocatedReadyWave(string root)
    {
        var area = Path.Combine(root, "audio-relocation-ready");
        var originalRoot = Directory.CreateDirectory(Path.Combine(area, "old-source")).FullName;
        var newRoot = Path.Combine(area, "new-source");
        var data = Path.Combine(area, "data");
        var oldPath = Path.Combine(originalRoot, "ready.wav");
        var newPath = Path.Combine(newRoot, "ready.wav");
        var clock = new TestClock();
        using var store = new LibraryStore(data, clock: clock);
        var source = store.AddSource(store.AddNode("Audio relocation").Id, originalRoot);
        store.SetAudioInboxSource(source.Id, true);
        await store.ScanSourceAsync(source.Id);
        Wave(oldPath);
        await store.ScanSourceAsync(source.Id);
        for (var i = 0; i < 3; i++) await Tick(store, clock);
        var ready = Entry(store, oldPath);
        T.Eq(AudioInboxState.Ready, ready.State, "new enrolled WAV becomes ready before relocation");
        T.True(ready.Available, "ready WAV is available before relocation");
        T.Eq(oldPath, store.GetAudioInboxFiles([ready.Id]).Single().FullPath,
            "ready WAV exports from old source before relocation");

        Directory.Move(originalRoot, newRoot);
        var preview = await store.PreviewRelocationAsync(source.Id, newRoot);
        T.Eq(0, preview.Conflicts.Count, "same-volume source relocation preview has no conflicts");
        T.Eq(1, preview.Entries.Count, "relocation preview matches enrolled WAV by identity");
        await store.ApplyRelocationAsync(preview);
        var relocated = Entry(store, newPath);
        T.Eq(ready.Id, relocated.Id, "relocation retains queue item id");
        T.Eq(AudioInboxState.Ready, relocated.State, "relocation retains ready state");
        T.True(relocated.Available, "relocated ready WAV is available");
        T.Eq(newPath, store.GetAudioInboxFiles([ready.Id]).Single().FullPath,
            "export uses relocated ready WAV path");
        await store.ScanSourceAsync(source.Id);
        T.Eq(1, store.GetAudioInboxEntries(true).Count(e => e.Identity == ready.Identity),
            "rescan does not duplicate relocated queue identity");
        T.Eq(newPath, store.GetAudioInboxFiles([ready.Id]).Single().FullPath,
            "rescan export still uses relocated queue item");
    }

    private static AudioInboxEntry Entry(LibraryStore store, string path) =>
        store.GetAudioInboxEntries(true).Single(item => item.FullPath == path);

    private static async Task Tick(LibraryStore store, TestClock clock)
    {
        clock.Advance(TimeSpan.FromSeconds(4));
        await store.CheckPendingAudioAsync();
    }

    private static long Db(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        if (sql.StartsWith("DROP", StringComparison.Ordinal)) return command.ExecuteNonQuery();
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void Wave(string path, int sampleBytes = 8, bool truncated = false)
    {
        using var output = new BinaryWriter(File.Create(path));
        output.Write("RIFF"u8);
        output.Write(36 + sampleBytes);
        output.Write("WAVEfmt "u8);
        output.Write(16);
        output.Write((short)1);
        output.Write((short)1);
        output.Write(8000);
        output.Write(16000);
        output.Write((short)2);
        output.Write((short)16);
        output.Write("data"u8);
        output.Write(sampleBytes);
        output.Write(new byte[truncated ? sampleBytes - 2 : sampleBytes]);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset utc = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => utc;
        public void Advance(TimeSpan amount) => utc += amount;
    }
}
