using System.Buffers.Binary;
using Microsoft.Data.Sqlite;

namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    private const string AudioSchema = """
        CREATE TABLE IF NOT EXISTS audio_inbox_settings(id INTEGER PRIMARY KEY CHECK(id=1), paused INTEGER NOT NULL);
        INSERT OR IGNORE INTO audio_inbox_settings(id,paused) VALUES(1,0);
        CREATE TABLE IF NOT EXISTS audio_inbox_sources(
            source_id TEXT PRIMARY KEY REFERENCES sources(id) ON DELETE CASCADE,
            active INTEGER NOT NULL, linked_sync INTEGER NOT NULL, baseline_ready INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS audio_inbox(
            id INTEGER PRIMARY KEY, identity TEXT NOT NULL UNIQUE, source_id TEXT NOT NULL,
            name TEXT NOT NULL, name_key TEXT NOT NULL, path TEXT NOT NULL, path_key TEXT NOT NULL, size INTEGER NOT NULL,
            modified TEXT NOT NULL, found TEXT NOT NULL, state INTEGER NOT NULL,
            present INTEGER NOT NULL, seen_mark TEXT NOT NULL, samples INTEGER NOT NULL,
            next_check TEXT NOT NULL, needs_review INTEGER NOT NULL, note TEXT NOT NULL DEFAULT '');
        CREATE INDEX IF NOT EXISTS audio_inbox_source ON audio_inbox(source_id);
        CREATE INDEX IF NOT EXISTS audio_inbox_due ON audio_inbox(state,next_check);
        CREATE INDEX IF NOT EXISTS audio_inbox_similar ON audio_inbox(name_key,size);
        """;

    private readonly TimeProvider audioClock;
    private static readonly TimeSpan AudioSampleInterval = TimeSpan.FromSeconds(4);
    private const int RequiredAudioSamples = 3;

    public bool AudioInboxPaused
    {
        get
        {
            using var db = Open();
            return IsAudioPaused(db, null);
        }
    }

    private static bool IsAudioPaused(SqliteConnection db, SqliteTransaction? tx)
    {
        using var command = Cmd(db, "SELECT paused FROM audio_inbox_settings WHERE id=1", tx);
        return Convert.ToBoolean(command.ExecuteScalar());
    }

    public void SetAudioInboxPaused(bool paused)
    {
        using var db = Open();
        using var command = Cmd(db, "UPDATE audio_inbox_settings SET paused=$paused WHERE id=1", null, ("$paused",paused));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<AudioInboxSource> GetAudioInboxSources()
    {
        using var db = Open();
        using var command = Cmd(db, "SELECT source_id,active,linked_sync,baseline_ready FROM audio_inbox_sources");
        using var reader = command.ExecuteReader();
        var settings = new Dictionary<string,(bool Active,bool Linked,bool Baseline)>();
        while (reader.Read()) settings.Add(reader.GetString(0), (reader.GetBoolean(1),reader.GetBoolean(2),reader.GetBoolean(3)));
        return GetSources().Select(source =>
        {
            var value = settings.GetValueOrDefault(source.Id);
            return new AudioInboxSource(source, value.Active, value.Linked, value.Baseline);
        }).ToArray();
    }

    public void SetAudioInboxSource(string sourceId, bool enabled, bool folderSync = false)
    {
        using var db = Open();
        using var command = Cmd(db, """
            INSERT INTO audio_inbox_sources(source_id,active,linked_sync,baseline_ready)
                SELECT id,$active,$linked,0 FROM sources WHERE id=$source
            ON CONFLICT(source_id) DO UPDATE SET active=excluded.active,linked_sync=excluded.linked_sync,
                baseline_ready=CASE WHEN audio_inbox_sources.active=1 AND excluded.active=1
                    THEN audio_inbox_sources.baseline_ready ELSE 0 END
            """, null, ("$source",sourceId), ("$active",enabled), ("$linked",folderSync));
        if (command.ExecuteNonQuery() == 0) throw new ArgumentException("来源不存在。");
    }

    private void ObserveAudioScan(SqliteConnection db, SqliteTransaction tx, string sourceId, IReadOnlyList<Scanned> files,
        bool complete, CancellationToken cancellationToken, string? scanRoot = null, bool publicRestore = false)
    {
        bool baseline;
        using (var rule = Cmd(db, "SELECT baseline_ready FROM audio_inbox_sources WHERE source_id=$source AND active=1",
                   tx, ("$source",sourceId)))
        {
            var value = rule.ExecuteScalar();
            if (value is null) return;
            baseline = Convert.ToBoolean(value);
        }
        if (IsAudioPaused(db, tx) || (!baseline && !complete)) return;
        var mark = Guid.NewGuid().ToString("N");
        var now = audioClock.GetUtcNow().UtcDateTime;
        const string changed = "(audio_inbox.size<>excluded.size OR audio_inbox.modified<>excluded.modified)";
        using var observe = Cmd(db, """
            INSERT INTO audio_inbox(identity,source_id,name,name_key,path,path_key,size,modified,found,state,present,seen_mark,samples,next_check,needs_review)
            VALUES($identity,$source,$name,$nameKey,$path,$pathKey,$size,$modified,$found,$state,1,$mark,0,$next,
                EXISTS(SELECT 1 FROM audio_inbox WHERE name_key=$nameKey AND size=$size AND identity<>$identity))
            ON CONFLICT(identity) DO UPDATE SET source_id=excluded.source_id,name=excluded.name,name_key=excluded.name_key,
                path=excluded.path,path_key=excluded.path_key,size=excluded.size,modified=excluded.modified,present=1,seen_mark=excluded.seen_mark,
            """ + $"""
                state=CASE WHEN {changed} AND audio_inbox.state IN (1,2,3) THEN 1 ELSE audio_inbox.state END,
                samples=CASE WHEN {changed} THEN 0 ELSE audio_inbox.samples END,
                next_check=CASE WHEN {changed} THEN excluded.next_check ELSE audio_inbox.next_check END,
                note=CASE WHEN {changed} AND audio_inbox.state IN (1,2,3) THEN '' ELSE audio_inbox.note END
            WHERE audio_inbox.source_id=excluded.source_id OR audio_inbox.present=0 OR NOT EXISTS(
                SELECT 1 FROM sources s WHERE s.id=audio_inbox.source_id AND s.status IN ('Online','Partial'))
            """, tx, ("$identity",""), ("$source",sourceId), ("$name",""), ("$nameKey",""), ("$path",""), ("$pathKey",""), ("$size",0),
            ("$modified",""), ("$found",Stamp(now)), ("$state",baseline ? (int)AudioInboxState.Waiting : (int)AudioInboxState.Baseline),
            ("$mark",mark), ("$next",Stamp(now + AudioSampleInterval)));
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Kind != "audio" || file.Identity.Length == 0 || IsTemporaryAudio(file.Name)) continue;
            observe.Parameters["$identity"].Value = file.Identity;
            observe.Parameters["$name"].Value = file.Name;
            observe.Parameters["$nameKey"].Value = Key(file.Name);
            observe.Parameters["$path"].Value = file.FullPath;
            observe.Parameters["$pathKey"].Value = Key(file.FullPath);
            observe.Parameters["$size"].Value = file.Size;
            observe.Parameters["$modified"].Value = Stamp(file.Modified);
            observe.ExecuteNonQuery();
        }
        if (!complete) return;
        var scope = scanRoot is null ? "" : $"AND {ExclusionRangeSql("path_key")}";
        if (publicRestore) scope += $" AND NOT ({PrivatePathSql("audio_inbox.path_key")})";
        var bounds = scanRoot is null ? [] : ExclusionParameters(scanRoot);
        using (var missing = Cmd(db, $"UPDATE audio_inbox SET present=0 WHERE source_id=$source AND present=1 AND seen_mark<>$mark {scope}",
                   tx, [("$source",sourceId), ("$mark",mark), ..bounds])) missing.ExecuteNonQuery();
        if (!baseline && scanRoot is null)
            using (var ready = Cmd(db, "UPDATE audio_inbox_sources SET baseline_ready=1 WHERE source_id=$source", tx, ("$source",sourceId)))
                ready.ExecuteNonQuery();
    }

    private static bool IsTemporaryAudio(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        return stem.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || stem.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) ||
            stem.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || stem.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase);
    }

    public IReadOnlyList<AudioInboxEntry> GetAudioInboxEntries(bool includeHistory = false, bool privacyMode = false)
    {
        using var db = Open();
        using var command = Cmd(db, $"""
            SELECT a.id,a.identity,s.id,s.name,a.name,a.path,a.size,a.modified,a.found,a.state,
                a.present=1 AND COALESCE(s.status IN ('Online','Partial'),0)
                AND EXISTS(SELECT 1 FROM entries e WHERE e.path_key=a.path_key AND e.source_id=s.id
                    AND e.size=a.size AND e.modified=a.modified),a.note
            FROM audio_inbox a JOIN sources s ON s.id=COALESCE((
              SELECT tracked.id FROM sources tracked WHERE tracked.id=a.source_id AND tracked.is_private=$priv
                AND EXISTS(SELECT 1 FROM entries e WHERE e.source_id=tracked.id AND e.path_key=a.path_key)),(
              SELECT scope_entry.source_id FROM entries scope_entry JOIN sources scope_source ON scope_source.id=scope_entry.source_id
              WHERE scope_entry.path_key=a.path_key AND scope_source.is_private=$priv ORDER BY scope_entry.id LIMIT 1))
            WHERE a.state<>0 AND s.is_private=$priv AND ({PrivacyScopeSql("a.path_key")}) AND ($history=1 OR a.state IN (1,2,3)) ORDER BY a.found DESC,a.id DESC
            """, null, ("$history",includeHistory), ("$priv",privacyMode));
        using var reader = command.ExecuteReader();
        var items = new List<AudioInboxEntry>();
        while (reader.Read())
            items.Add(new(reader.GetInt64(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetString(4),
                reader.GetString(5),reader.GetInt64(6),Time(reader.GetString(7)),Time(reader.GetString(8)),
                (AudioInboxState)reader.GetInt32(9),reader.GetBoolean(10),reader.GetString(11)));
        return items;
    }

    public int CountAudioInbox(bool privacyMode = false)
    {
        using var db = Open();
        using var command = Cmd(db, $"SELECT count(*) FROM audio_inbox WHERE state IN (1,2,3) AND ({PrivacyScopeSql("audio_inbox.path_key")})", null, ("$priv",privacyMode));
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public int AddExistingAudioToInbox(IEnumerable<long> entryIds)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        var now = audioClock.GetUtcNow().UtcDateTime;
        using var add = Cmd(db, """
            UPDATE audio_inbox SET state=1,found=$found,samples=0,next_check=$next,note='',needs_review=1
            WHERE state=0 AND present=1 AND identity=(
                SELECT i.identity FROM entries e JOIN file_identity i ON i.path_key=e.path_key
                    AND i.size=e.size AND i.modified=e.modified
                JOIN audio_inbox_sources rule ON rule.source_id=e.source_id AND rule.active=1 AND rule.baseline_ready=1
                JOIN sources s ON s.id=e.source_id AND s.status IN ('Online','Partial')
                WHERE e.id=$id AND e.kind='audio'
            )
            """, tx, ("$found",Stamp(now)), ("$next",Stamp(now + AudioSampleInterval)), ("$id",0L));
        int changed = 0;
        foreach (var id in entryIds.Distinct())
        {
            add.Parameters["$id"].Value = id;
            changed += add.ExecuteNonQuery();
        }
        tx.Commit();
        return changed;
    }

    public int ActOnAudioInbox(IEnumerable<long> ids, AudioInboxAction action)
    {
        var (target, predicate) = action switch
        {
            AudioInboxAction.Confirm => (AudioInboxState.Ready,
                """
                state=2 AND present=1 AND EXISTS(SELECT 1 FROM entries e JOIN sources s ON s.id=e.source_id
                    WHERE e.path_key=audio_inbox.path_key AND s.id=audio_inbox.source_id AND s.status IN ('Online','Partial')
                    AND e.size=audio_inbox.size AND e.modified=audio_inbox.modified)
                """),
            AudioInboxAction.Complete => (AudioInboxState.Processed, "state IN (1,2,3)"),
            AudioInboxAction.Ignore => (AudioInboxState.Ignored, "state IN (1,2,3)"),
            AudioInboxAction.Reopen => (AudioInboxState.Waiting, "state IN (4,5)"),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var update = Cmd(db, $"UPDATE audio_inbox SET state=$target,note='',samples=0,next_check=$next WHERE id=$id AND {predicate}",
            tx, ("$target",(int)target), ("$next",Stamp(audioClock.GetUtcNow().UtcDateTime + AudioSampleInterval)), ("$id",0L));
        int changed = 0;
        foreach (var id in ids.Distinct())
        {
            update.Parameters["$id"].Value = id;
            changed += update.ExecuteNonQuery();
        }
        tx.Commit();
        return changed;
    }

    public IReadOnlyList<FileItem> GetAudioInboxFiles(IEnumerable<long> ids, bool privacyMode = false)
    {
        var ready = GetAudioInboxEntries(privacyMode: privacyMode).Where(item => item.State == AudioInboxState.Ready && item.Available)
            .ToDictionary(item => item.Id);
        var files = new List<FileItem>();
        foreach (var id in ids)
        {
            if (!ready.TryGetValue(id, out var item)) continue;
            using var stream = OpenAudioSnapshot(item.FullPath, item.Size, item.ModifiedUtc, item.Identity);
            if (stream is null) continue;
            files.Add(new(-item.Id,item.Name,item.FullPath,item.Name,Path.GetExtension(item.Name),"audio",item.Size,item.ModifiedUtc,
                item.SourceId,item.SourceName,"","","Online","","","",""));
        }
        return files;
    }

    private sealed record PendingAudio(long Id, string Path, string Identity, long Size, string Modified, int Samples,
        string Due, bool FolderSync, bool NeedsReview);

    public async Task<bool> CheckPendingAudioAsync(CancellationToken cancellationToken = default)
    {
        var now = audioClock.GetUtcNow().UtcDateTime;
        var pending = new List<PendingAudio>();
        using (var db = Open())
        {
            if (IsAudioPaused(db, null)) return false;
            using var command = Cmd(db, """
                SELECT a.id,a.path,a.identity,a.size,a.modified,a.samples,a.next_check,r.linked_sync,a.needs_review
                FROM audio_inbox a JOIN sources s ON s.id=a.source_id
                    JOIN audio_inbox_sources r ON r.source_id=a.source_id AND r.active=1 AND r.baseline_ready=1
                WHERE a.state=1 AND a.present=1 AND a.next_check<=$now AND s.status IN ('Online','Partial')
                    AND EXISTS(SELECT 1 FROM entries e WHERE e.path_key=a.path_key AND e.source_id=a.source_id
                        AND e.size=a.size AND e.modified=a.modified)
                ORDER BY a.next_check,a.id LIMIT 12
                """, null, ("$now",Stamp(now)));
            using var reader = command.ExecuteReader();
            while (reader.Read())
                pending.Add(new(reader.GetInt64(0),reader.GetString(1),reader.GetString(2),reader.GetInt64(3),reader.GetString(4),
                    reader.GetInt32(5),reader.GetString(6),reader.GetBoolean(7),reader.GetBoolean(8)));
        }
        bool changed = false;
        foreach (var item in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsIndexPathExcluded(item.Path)) continue;
            var state = AudioInboxState.Waiting;
            var samples = item.Samples;
            var interval = AudioSampleInterval;
            string note = "";
            using (var stream = OpenAudioSnapshot(item.Path,item.Size,Time(item.Modified),item.Identity))
            {
                if (stream is null)
                {
                    samples = 0;
                    note = "文件仍在变化或当前不可读";
                }
                else if (++samples >= RequiredAudioSamples)
                {
                    var completeWave = Path.GetExtension(item.Path).Equals(".wav",StringComparison.OrdinalIgnoreCase) && HasCompleteWave(stream);
                    var readable = completeWave || VideoTools is VideoTools tools &&
                        await tools.HasAudioStreamAsync(item.Path,cancellationToken).ConfigureAwait(false);
                    if (readable)
                    {
                        state = completeWave && !item.FolderSync && !item.NeedsReview ? AudioInboxState.Ready : AudioInboxState.NeedsReview;
                        note = state == AudioInboxState.Ready ? "" : item.FolderSync ? "请确认同步已完成"
                            : item.NeedsReview ? "可能是已有音频的副本" : "已可读取，请确认文件完整";
                    }
                    else
                    {
                        samples = 0;
                        interval = TimeSpan.FromSeconds(45);
                        note = "尚未通过音频读取检查";
                    }
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            using var db = Open();
            using var update = Cmd(db, """
                UPDATE audio_inbox SET state=$state,samples=$samples,note=$note,next_check=$next
                WHERE id=$id AND state=1 AND present=1 AND path=$path AND size=$size AND modified=$modified AND next_check=$due
                    AND (SELECT paused FROM audio_inbox_settings WHERE id=1)=0
                    AND EXISTS(SELECT 1 FROM audio_inbox_sources r WHERE r.source_id=audio_inbox.source_id AND r.active=1 AND r.baseline_ready=1)
                    AND EXISTS(SELECT 1 FROM entries e JOIN sources s ON s.id=e.source_id
                        WHERE e.path_key=audio_inbox.path_key AND s.id=audio_inbox.source_id AND s.status IN ('Online','Partial')
                        AND e.size=audio_inbox.size AND e.modified=audio_inbox.modified)
                """, null, ("$state",(int)state), ("$samples",samples), ("$note",note),
                ("$next",Stamp(audioClock.GetUtcNow().UtcDateTime + interval)), ("$id",item.Id), ("$path",item.Path),
                ("$size",item.Size), ("$modified",item.Modified), ("$due",item.Due));
            changed |= update.ExecuteNonQuery() == 1;
        }
        return changed;
    }

    private static FileStream? OpenAudioSnapshot(string path, long size, DateTime modified, string identity)
    {
        FileStream? input = null;
        try
        {
            SafePath.EnsureNoReparsePoints(path);
            input = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if (input.Length != size || size == 0 || File.GetLastWriteTimeUtc(path) != modified || SafePath.FileIdentity(path) != identity)
                return null;
            var result = input;
            input = null;
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        finally { input?.Dispose(); }
    }

    private static bool HasCompleteWave(Stream input)
    {
        Span<byte> header = stackalloc byte[12];
        if (input.Length < header.Length) return false;
        input.ReadExactly(header);
        if (!header[..4].SequenceEqual("RIFF"u8) || !header[8..].SequenceEqual("WAVE"u8) ||
            8L + BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != input.Length) return false;
        int blockAlign = 0;
        long dataLength = 0;
        Span<byte> waveFormat = stackalloc byte[16];
        for (int i = 0; i < 128 && input.Position + 8 <= input.Length; i++)
        {
            input.ReadExactly(header[..8]);
            long bytes = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            long next = input.Position + bytes + (bytes % 2);
            if (next > input.Length) return false;
            if (header[..4].SequenceEqual("fmt "u8) && bytes >= 16)
            {
                input.ReadExactly(waveFormat);
                var encoding = BinaryPrimitives.ReadUInt16LittleEndian(waveFormat);
                if ((encoding is 1 or 3 || encoding == 65534 && bytes >= 40) &&
                    BinaryPrimitives.ReadUInt16LittleEndian(waveFormat[2..]) > 0 &&
                    BinaryPrimitives.ReadUInt32LittleEndian(waveFormat[4..]) > 0)
                    blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(waveFormat[12..]);
            }
            else if (header[..4].SequenceEqual("data"u8)) dataLength = bytes;
            input.Position = next;
        }
        return blockAlign > 0 && dataLength > 0 && dataLength % blockAlign == 0 && input.Position == input.Length;
    }
}
