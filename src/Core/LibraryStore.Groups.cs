using Microsoft.Data.Sqlite;

namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    private const string GroupSchema = """
        CREATE TABLE IF NOT EXISTS file_groups(id TEXT PRIMARY KEY,name TEXT NOT NULL,name_key TEXT NOT NULL UNIQUE,is_private INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS group_members(group_id TEXT NOT NULL REFERENCES file_groups(id) ON DELETE CASCADE,path_key TEXT NOT NULL,full_path TEXT NOT NULL,PRIMARY KEY(group_id,path_key)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS group_members_path ON group_members(path_key,group_id);
        CREATE TABLE IF NOT EXISTS file_tag_tokens(path_key TEXT NOT NULL,tag_key TEXT NOT NULL,tag TEXT NOT NULL,PRIMARY KEY(path_key,tag_key)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS file_tag_tokens_tag ON file_tag_tokens(tag_key,path_key);
        """;

    /// <summary>Manual groups contain references to indexed paths; they never own or change files.</summary>
    public IReadOnlyList<FileGroup> GetFileGroups(bool privacyMode = false) => ReadFileGroups(privacyMode);

    private IReadOnlyList<FileGroup> GetAllFileGroups() => ReadFileGroups(null);

    private IReadOnlyList<FileGroup> ReadFileGroups(bool? privacyMode)
    {
        using var db = Open();
        using var command = Cmd(db, $"""
            SELECT g.id,g.name,(SELECT count(*) FROM group_members m
                WHERE m.group_id=g.id AND EXISTS(SELECT 1 FROM entries e WHERE e.path_key=m.path_key)
                AND ($all=1 OR ({PrivacyScopeSql("m.path_key")}))),g.is_private
            FROM file_groups g WHERE $all=1 OR EXISTS(SELECT 1 FROM group_members m WHERE m.group_id=g.id AND ({PrivacyScopeSql("m.path_key")}))
                OR (g.is_private=$priv AND NOT EXISTS(SELECT 1 FROM group_members m JOIN entries e ON e.path_key=m.path_key WHERE m.group_id=g.id))
            ORDER BY g.name_key,g.id
            """, null, ("$all", privacyMode is null), ("$priv", privacyMode ?? false));
        using var reader = command.ExecuteReader();
        var groups = new List<FileGroup>();
        while (reader.Read()) groups.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetBoolean(3)));
        return groups;
    }

    public FileGroup CreateFileGroup(string name, bool privacyMode = false)
    {
        name = ValidateName(name);
        string id = Guid.NewGuid().ToString("N");
        using var db = Open();
        using var command = Cmd(db, "INSERT INTO file_groups(id,name,name_key,is_private) VALUES($id,$name,$key,$priv)", null,
            ("$id", id), ("$name", name), ("$key", SearchLanguage.Normalize(name)), ("$priv",privacyMode));
        try { command.ExecuteNonQuery(); }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) { throw new ArgumentException("已存在同名分组。", e); }
        return new(id, name, IsPrivate: privacyMode);
    }

    public void RenameFileGroup(string id, string name)
    {
        name = ValidateName(name);
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var command = Cmd(db, "UPDATE file_groups SET name=$name,name_key=$key WHERE id=$id", tx,
            ("$id", id), ("$name", name), ("$key", SearchLanguage.Normalize(name)));
        try { if (command.ExecuteNonQuery() != 1) throw new ArgumentException("分组不存在。"); }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) { throw new ArgumentException("已存在同名分组。", e); }
        TouchAiCreatedGroup(db,tx,id);
        tx.Commit();
    }

    public void RemoveFileGroup(string id)
    {
        using var db = Open();
        using var command = Cmd(db, "DELETE FROM file_groups WHERE id=$id", null, ("$id", id));
        command.ExecuteNonQuery();
    }

    public int AddToFileGroup(string groupId, IEnumerable<string> fullPaths) => ChangeFileGroup(groupId, fullPaths, false);
    public int RemoveFromFileGroup(string groupId, IEnumerable<string> fullPaths) => ChangeFileGroup(groupId, fullPaths, true);

    private int ChangeFileGroup(string groupId, IEnumerable<string> fullPaths, bool remove)
    {
        // Materialize and validate before writes; a failed batch rolls back all membership changes.
        var paths = fullPaths.Select(path =>
        {
            if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("分组成员必须是已索引的绝对路径。");
            return Path.GetFullPath(path);
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using (var exists = Cmd(db, "SELECT 1 FROM file_groups WHERE id=$id", transaction, ("$id", groupId)))
            if (exists.ExecuteScalar() == null) throw new ArgumentException("分组不存在。");
        TouchAiCreatedGroup(db,transaction,groupId);
        using var indexed = Cmd(db, "SELECT 1 FROM entries WHERE path_key=$key LIMIT 1", transaction, ("$key", ""));
        using var command = remove
            ? Cmd(db, "DELETE FROM group_members WHERE group_id=$group AND path_key=$key", transaction, ("$group", groupId), ("$key", ""))
            : Cmd(db, "INSERT OR IGNORE INTO group_members(group_id,path_key,full_path) VALUES($group,$key,$path)", transaction,
                ("$group", groupId), ("$key", ""), ("$path", ""));
        int changed = 0;
        foreach (string path in paths)
        {
            string key = Key(path);
            if (!remove)
            {
                indexed.Parameters["$key"].Value = key;
                if (indexed.ExecuteScalar() == null) throw new ArgumentException("只能把已索引的文件加入分组；请先添加来源并刷新。");
                command.Parameters["$path"].Value = path;
            }
            command.Parameters["$key"].Value = key;
            changed += command.ExecuteNonQuery();
        }
        transaction.Commit();
        return changed;
    }

    public IReadOnlyList<GroupMembership> GetGroupMemberships() => ReadGroupMemberships(includePrivate: true);

    private IReadOnlyList<GroupMembership> ReadGroupMemberships(bool includePrivate)
    {
        using var db = Open();
        using var command = Cmd(db, $"""
            SELECT group_id,full_path FROM group_members m
            WHERE $all=1 OR NOT ({PrivatePathSql("m.path_key")})
            ORDER BY group_id,path_key
            """, null, ("$all", includePrivate));
        using var reader = command.ExecuteReader();
        var memberships = new List<GroupMembership>();
        while (reader.Read()) memberships.Add(new(reader.GetString(0), reader.GetString(1)));
        return memberships;
    }

    public void RenameSavedSearch(string id, string name)
    {
        using var db = Open();
        using var command = Cmd(db, "UPDATE saved_searches SET name=$name WHERE id=$id", null,
            ("$id", id), ("$name", ValidateName(name)));
        if (command.ExecuteNonQuery() != 1) throw new ArgumentException("智能列表不存在。");
    }

    private static IReadOnlyList<string> FilterTags(string? value)
    {
        if (value == null) return Array.Empty<string>();
        if (value.Length > 1000) throw new ArgumentException("标签筛选最多 1000 个字符。");
        var tags = SplitTags(value).Select(SearchLanguage.Normalize).Distinct(StringComparer.Ordinal).ToArray();
        if (tags.Length > 32) throw new ArgumentException("一次最多组合 32 个标签。");
        return tags;
    }

    private static void WriteTagTokens(SqliteConnection db, SqliteTransaction transaction, string key, string tags)
    {
        using (var clear = Cmd(db, "DELETE FROM file_tag_tokens WHERE path_key=$key", transaction, ("$key", key))) clear.ExecuteNonQuery();
        using var insert = Cmd(db, "INSERT OR IGNORE INTO file_tag_tokens VALUES($key,$tagKey,$tag)", transaction,
            ("$key", key), ("$tagKey", ""), ("$tag", ""));
        foreach (string tag in SplitTags(tags))
        {
            insert.Parameters["$tagKey"].Value = SearchLanguage.Normalize(tag);
            insert.Parameters["$tag"].Value = tag;
            insert.ExecuteNonQuery();
        }
    }

    private static void BackfillTagTokens(SqliteConnection db, SqliteTransaction transaction)
    {
        using var command = Cmd(db, "SELECT path_key,tags FROM file_tags", transaction);
        var rows = new List<(string Key, string Tags)>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) rows.Add((reader.GetString(0), reader.GetString(1)));
        foreach (var row in rows) WriteTagTokens(db, transaction, row.Key, row.Tags);
    }
}
