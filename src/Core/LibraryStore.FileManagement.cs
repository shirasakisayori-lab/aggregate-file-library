using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    public IReadOnlyList<SourceFolder> GetSourceFolders(string sourceId, string? parentFolder = null, bool privacyMode = false,
        bool hideDotfiles = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var separator = Path.DirectorySeparatorChar.ToString();
        var prefix = string.IsNullOrEmpty(parentFolder) ? "" : parentFolder.TrimEnd(Path.DirectorySeparatorChar) + separator;
        if (hideDotfiles && (prefix.StartsWith('.') || prefix.Contains(separator + ".", StringComparison.Ordinal)))
            return [];
        using var db = Open();
        using var read = db.BeginTransaction(deferred: true);
        var (overlap, hasPrivate, _) = InspectSourcePaths(db, read);
        bool maskPaths = overlap && hasPrivate && !privacyMode;
        var entryMask = maskPaths ? $"AND NOT ({PrivatePathSql("e.path_key")})" : "";
        const string folderKey = "rtrim(s.root_key,$separator)||$separator||f.relative_key";
        var folderMask = (maskPaths ? $"AND NOT ({PrivatePathSql(folderKey)}) " : "") +
            $"AND NOT ({IndexExcludedSql(folderKey)})";
        var entryRange = prefix.Length > 0 ? "AND e.relative_key >= $key AND e.relative_key < $end" : "";
        var folderRange = prefix.Length > 0 ? "AND f.relative_key >= $key AND f.relative_key < $end" : "";
        using var command = Cmd(db, $"""
            WITH scoped AS (
                SELECT substr(e.relative_path,length($prefix)+1) AS tail
                FROM entries e
                WHERE e.source_id=$source AND EXISTS(SELECT 1 FROM sources WHERE id=$source AND is_private=$priv) {entryRange} {entryMask}
                UNION ALL
                SELECT substr(f.relative_path,length($prefix)+1)||$separator||'_'
                FROM created_source_folders f JOIN sources s ON s.id=f.source_id
                WHERE f.source_id=$source AND s.is_private=$priv {folderRange} {folderMask}
            ), split AS (SELECT tail, instr(tail,$separator) AS boundary FROM scoped)
            SELECT substr(tail,1,boundary-1) AS name,
                max(instr(substr(tail,boundary+1),$separator)>0 AND ($hideDot=0 OR substr(tail,boundary+1,1)<>'.'))
            FROM split WHERE boundary>0 AND ($hideDot=0 OR substr(tail,1,1)<>'.') GROUP BY name
            """, read, ("$source",sourceId), ("$prefix",prefix), ("$key",Key(prefix)), ("$separator",separator),
            ("$end", prefix.Length == 0 ? "" : Key(prefix[..^1]) + (char)(Path.DirectorySeparatorChar + 1)),
            ("$priv",privacyMode), ("$hideDot",hideDotfiles));
        var folders = new List<SourceFolder>();
        var handle = db.Handle!;
        if (cancellationToken.CanBeCanceled)
            raw.sqlite3_progress_handler(handle, 2048, static state => ((CancellationToken)state).IsCancellationRequested ? 1 : 0, cancellationToken);
        try
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                folders.Add(new(reader.GetString(0), prefix + reader.GetString(0), reader.GetBoolean(1)));
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        finally
        {
            if (cancellationToken.CanBeCanceled) raw.sqlite3_progress_handler(handle, 0, null, null);
        }
        folders.Sort((left,right) => NaturalNameComparer.Compare(left.Name,right.Name));
        return folders;
    }

    public static IReadOnlyList<string> SplitTags(string tags) =>
        tags.Split([',','，',';','；','\r','\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public void EditTags(IEnumerable<string> paths, string tag, bool remove) => EditTags(paths, [tag], remove);

    public void EditTags(IEnumerable<string> paths, IReadOnlyList<string> changes, bool remove,
        CancellationToken cancellationToken = default)
    {
        var edits = changes.Select(tag => tag.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (edits.Length == 0 || edits.Any(tag => tag.Length is 0 or > 1000 ||
            SplitTags(tag) is not [var parsed] || parsed != tag))
            throw new ArgumentException("请输入有效标签。");
        using var db = Open();
        using var tx = db.BeginTransaction();
        foreach (var key in paths.Select(path => Key(Path.GetFullPath(path))).Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var current = Cmd(db, "SELECT tags FROM file_tags WHERE path_key=$key", tx, ("$key",key));
            var tags = SplitTags(current.ExecuteScalar() as string ?? "").ToList();
            bool changed = false;
            foreach (string tag in edits)
            {
                int index = tags.FindIndex(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
                if (remove && index >= 0) { tags.RemoveAt(index); changed = true; }
                if (!remove && index < 0) { tags.Add(tag); changed = true; }
            }
            if (!changed) continue;
            var updated = string.Join(", ", tags);
            if (updated.Length > 1000) throw new ArgumentException("标签最多 1000 个字符。");
            WriteTags(db,tx,key,updated);
        }
        cancellationToken.ThrowIfCancellationRequested();
        tx.Commit();
    }

    public async Task AddBatchTagsAsync(IEnumerable<string> paths, IReadOnlyList<string> tags, CancellationToken cancellationToken)
    {
        await scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await Task.Run(() => EditTags(paths, tags, false, cancellationToken), cancellationToken).ConfigureAwait(false); }
        finally { scanGate.Release(); }
    }

    public IReadOnlyList<string> GetCommonTags(int limit = 8, bool privacyMode = false)
    {
        using var db = Open();
        using var command = Cmd(db, $"""
            SELECT MIN(tag), COUNT(*) AS cnt FROM file_tag_tokens
            WHERE {PrivacyScopeSql("file_tag_tokens.path_key")}
            GROUP BY tag_key ORDER BY cnt DESC, MIN(tag) ASC LIMIT $limit
            """, null, ("$limit", Math.Clamp(limit, 0, 500)), ("$priv", privacyMode));
        using var reader = command.ExecuteReader();
        var tags = new List<string>();
        while (reader.Read()) tags.Add(reader.GetString(0));
        return tags;
    }

    public void SetFavorite(IEnumerable<string> paths, bool favorite)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var command = Cmd(db, """
            INSERT INTO file_state(path_key,favorite) VALUES($key,$favorite)
            ON CONFLICT(path_key) DO UPDATE SET favorite=excluded.favorite
            """, tx, ("$key",""), ("$favorite",favorite));
        foreach (var key in paths.Select(path => Key(Path.GetFullPath(path))).Distinct(StringComparer.Ordinal))
        {
            command.Parameters["$key"].Value = key;
            command.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static void WriteTags(SqliteConnection db, SqliteTransaction tx, string key, string tags)
    {
        WriteTagTokens(db,tx,key,tags);
        using (var command = Cmd(db, "INSERT INTO file_tags VALUES($key,$tags) ON CONFLICT(path_key) DO UPDATE SET tags=excluded.tags",
                   tx, ("$key",key), ("$tags",tags))) command.ExecuteNonQuery();
        using (var command = Cmd(db, "UPDATE entries SET tags=$tags WHERE path_key=$key",
                   tx, ("$key",key), ("$tags",tags))) command.ExecuteNonQuery();
        RebuildSearchTexts(db,tx,key);
    }
}
