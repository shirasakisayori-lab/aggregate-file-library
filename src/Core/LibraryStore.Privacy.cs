using Microsoft.Data.Sqlite;

namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    public event Action? PrivacyChanged;
    public long PrivacyRevision => Interlocked.Read(ref privacyRevision);
    private long privacyRevision;

    // A private root wins over a public alias or overlapping parent, even before its next scan.
    private static string PrivatePathSql(string path) => $"""
        EXISTS(SELECT 1 FROM sources private_root WHERE private_root.is_private=1 AND (
          {path}=private_root.root_key OR
          substr({path},1,length(rtrim(private_root.root_key,char(92)||char(47)))+1)=
            rtrim(private_root.root_key,char(92)||char(47))||char(92)))
        OR EXISTS(SELECT 1 FROM entries private_entry JOIN sources private_source ON private_source.id=private_entry.source_id
          WHERE private_entry.path_key={path} AND private_source.is_private=1)
        """;

    private static string PrivacyScopeSql(string path) => $"""
        EXISTS(SELECT 1 FROM entries scope_entry JOIN sources scope_source ON scope_source.id=scope_entry.source_id
          WHERE scope_entry.path_key={path} AND scope_source.is_private=$priv)
        AND ($priv=1 OR NOT ({PrivatePathSql(path)}))
        """;

    public IReadOnlyList<SourceRoot> GetVisibleSources(bool privacyMode = false)
    {
        var sources = GetSources(includeRetainedSubfolders: true);
        var privateRoots = sources.Where(source => source.IsPrivate).Select(source => Key(Path.TrimEndingDirectorySeparator(source.RootPath))).ToArray();
        return sources.Where(source => source.IsPrivate == privacyMode && (privacyMode || !privateRoots.Any(root =>
            Key(Path.TrimEndingDirectorySeparator(source.RootPath)) == root ||
            Key(source.RootPath).StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))))
            .Select(source => !privacyMode && source.Error is not null ? source with { Error = "部分文件无法读取，请刷新后重试。" } : source).ToArray();
    }

    private string PrivacyFingerprint()
    {
        using var db = Open(); using var query = Cmd(db, "SELECT id,root_key,is_private FROM sources ORDER BY id");
        using var reader = query.ExecuteReader(); var value = new System.Text.StringBuilder();
        while (reader.Read()) value.Append(reader.GetString(0)).Append('|').Append(reader.GetString(1)).Append('|').Append(reader.GetInt32(2)).Append('\n');
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value.ToString())));
    }

    public bool IsPrivateSourceFolder(SourceRoot source, string relativeFolder)
    {
        try
        {
            var key = Key(Path.GetFullPath(Path.Combine(source.RootPath, relativeFolder)));
            using var db = Open();
            using var command = Cmd(db, $"SELECT 1 WHERE {PrivatePathSql("$path")}", null, ("$path", key));
            return command.ExecuteScalar() is not null;
        }
        catch (ArgumentException) { return true; }
    }

    public bool HasPrivateData()
    {
        using var db = Open();
        using var query = Cmd(db, """
            SELECT 1 WHERE
                EXISTS(SELECT 1 FROM sources WHERE is_private=1)
                OR EXISTS(SELECT 1 FROM nodes WHERE is_private=1)
                OR EXISTS(SELECT 1 FROM file_groups WHERE is_private=1)
                OR EXISTS(SELECT 1 FROM ai_jobs WHERE privacy_mode=1)
                OR EXISTS(SELECT 1 FROM foobar_deliveries WHERE privacy_mode=1)
            """);
        return query.ExecuteScalar() is not null || GetSavedSearches().Any(search => search.Request.PrivacyMode);
    }

    public SourceRoot SetSourcePrivate(string sourceId, bool isPrivate)
    {
        using var db = Open();
        using var command = Cmd(db, "UPDATE sources SET is_private=$private WHERE id=$id", null,
            ("$private", isPrivate), ("$id", sourceId));
        if (command.ExecuteNonQuery() != 1) throw new ArgumentException("来源不存在。");
        AiJobs.Pause();
        Interlocked.Increment(ref privacyRevision);
        PrivacyChanged?.Invoke();
        return GetSources().Single(source => source.Id == sourceId);
    }

    public bool IsPathInPrivacyScope(string fullPath, bool privacyMode = false)
    {
        using var db = Open();
        return IsPathInPrivacyScope(db, null, fullPath, privacyMode);
    }

    private static bool IsPathInPrivacyScope(SqliteConnection db, SqliteTransaction? tx, string path, bool privacyMode)
    {
        using var query = Cmd(db, $"SELECT 1 WHERE {PrivacyScopeSql("$path")}", tx,
            ("$path", Key(Path.GetFullPath(path))), ("$priv", privacyMode));
        return query.ExecuteScalar() is not null;
    }
}
