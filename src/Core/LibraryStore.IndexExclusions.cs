using Microsoft.Data.Sqlite;

namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    private const string IndexExclusionSchema = """
        CREATE TABLE IF NOT EXISTS index_exclusions(
            path_key TEXT PRIMARY KEY, full_path TEXT NOT NULL
        ) WITHOUT ROWID;
        """;

    private readonly object indexExclusionGate = new();
    private volatile IndexExclusions indexExclusions = new([]);
    private long indexExclusionRevision;

    public long IndexExclusionRevision => Interlocked.Read(ref indexExclusionRevision);

    public bool IsIndexPathExcluded(string fullPath)
    {
        var current = indexExclusions;
        return current.Paths.Length != 0 && Path.IsPathFullyQualified(fullPath) && current.Contains(NormalizeRoot(fullPath));
    }

    public IReadOnlyList<string> GetIndexExclusions(string sourceId)
    {
        var source = IndexExclusionSource(sourceId);
        var otherSpaceRoots = source.IsPrivate ? [] : GetSourcesForSupervisor().Where(item => item.IsPrivate).Select(item => item.RootPath).ToArray();
        return indexExclusions.Paths
            .Where(path => (AtOrBelow(path, source.RootPath) || AtOrBelow(source.RootPath, path)) &&
                !otherSpaceRoots.Any(root => AtOrBelow(path, root)))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public int AddIndexExclusion(string sourceId, string folder, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = IndexExclusionSource(sourceId);
        var path = ResolveExclusionFolder(source.RootPath, folder);
        if (!source.IsPrivate && IsPrivateSourceFolder(source, Path.GetRelativePath(source.RootPath, path)))
            throw new ArgumentException("请选择当前空间中的目录。");

        string? affectedJob = null;
        int removed;
        lock (indexExclusionGate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var bounds = ExclusionParameters(path);
            if (!source.IsPrivate)
            {
                using var privateScope = Cmd(db, $"""
                    SELECT 1 WHERE ({PrivatePathSql("$key")}) OR
                        EXISTS(SELECT 1 FROM sources WHERE is_private=1 AND {ExclusionRangeSql("root_key")})
                    """, tx, bounds);
                if (privateScope.ExecuteScalar() is not null) throw new ArgumentException("请选择当前空间中的目录。");
            }
            var current = ReadIndexExclusions(db, tx);
            if (current.Paths.Any(item => StringComparer.OrdinalIgnoreCase.Equals(item, path))) return 0;
            if (current.Contains(path)) throw new ArgumentException("此目录已由上级排除项覆盖。");
            var fileScope = source.IsPrivate ? "" : $"AND NOT ({PrivatePathSql("e.path_key")})";
            using (var exists = Cmd(db, $"SELECT 1 FROM entries e WHERE e.path_key=$key {fileScope} LIMIT 1", tx, ("$key", Key(path))))
                if (exists.ExecuteScalar() is not null) throw new ArgumentException("请选择目录，当前路径指向已索引文件。");
            using (var insert = Cmd(db, "INSERT INTO index_exclusions VALUES($key,$path)", tx, ("$key", Key(path)), ("$path", path)))
                insert.ExecuteNonQuery();

            var ids = new List<long>();
            using (var find = Cmd(db, $"SELECT id FROM entries WHERE {ExclusionRangeSql("path_key")}", tx, bounds))
            using (var reader = find.ExecuteReader())
                while (reader.Read()) { cancellationToken.ThrowIfCancellationRequested(); ids.Add(reader.GetInt64(0)); }
            foreach (long id in ids)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DeleteEntry(db, tx, id);
            }
            removed = ids.Count;
            using (var audio = Cmd(db, $"UPDATE audio_inbox SET present=0 WHERE present=1 AND {ExclusionRangeSql("path_key")}", tx, bounds))
                audio.ExecuteNonQuery();
            if (AiJobs.ActiveJobId is { } jobId)
            {
                using var job = Cmd(db, $"SELECT 1 FROM ai_job_items WHERE job_id=$job AND {ExclusionRangeSql("path_key")} LIMIT 1",
                    tx, [("$job", jobId), ..bounds]);
                if (job.ExecuteScalar() is not null) affectedJob = jobId;
            }
            var updated = ReadIndexExclusions(db, tx);
            cancellationToken.ThrowIfCancellationRequested();
            tx.Commit();
            PublishIndexExclusions(updated);
        }

        if (affectedJob is not null && AiJobs.ActiveJobId == affectedJob) AiJobs.Pause();
        return removed;
    }

    public bool RemoveIndexExclusion(string sourceId, string fullPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(fullPath)) throw new ArgumentException("请选择已保存的排除项。");
        string path = NormalizeRoot(fullPath);
        lock (indexExclusionGate)
        {
            if (!GetIndexExclusions(sourceId).Contains(path, StringComparer.OrdinalIgnoreCase)) return false;
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var delete = Cmd(db, "DELETE FROM index_exclusions WHERE path_key=$key", tx, ("$key", Key(path)));
            if (delete.ExecuteNonQuery() != 1) return false;
            var updated = ReadIndexExclusions(db, tx);
            cancellationToken.ThrowIfCancellationRequested();
            tx.Commit();
            PublishIndexExclusions(updated);
            return true;
        }
    }

    public async Task<IReadOnlyList<ScanReport>> ScanRestoredIndexFolderAsync(string fullPath,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default, bool? privacyMode = null)
    {
        if (!Path.IsPathFullyQualified(fullPath)) throw new ArgumentException("请提供恢复目录的完整路径。");
        string path = NormalizeRoot(fullPath);
        var reports = new List<ScanReport>();
        var revision = PrivacyRevision;
        var sources = GetSourcesForSupervisor();
        var privateRoots = privacyMode == false ? sources.Where(source => source.IsPrivate).Select(source => source.RootPath).ToArray() : [];
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (privacyMode.HasValue && PrivacyRevision != revision) return [];
            if (privacyMode is { } mode && source.IsPrivate != mode) continue;
            string? branch = AtOrBelow(source.RootPath, path) ? source.RootPath :
                source.Recursive && AtOrBelow(path, source.RootPath) ? path : null;
            if (branch is null || IsIndexPathExcluded(branch) || privateRoots.Any(root => AtOrBelow(branch, root))) continue;
            var report = await ScanSourceAsync(source.Id, progress, background: false, fullScan: true,
                cancellationToken, branch, privacyMode, revision).ConfigureAwait(false);
            if (privacyMode.HasValue && PrivacyRevision != revision) return [];
            if (report is not null) reports.Add(report);
        }
        return reports;
    }
    private SourceRoot IndexExclusionSource(string sourceId) =>
        GetSources(includeRetainedSubfolders: false, sourceId, includeCount: false).SingleOrDefault()
            ?? throw new ArgumentException("来源不存在。");

    private void PublishIndexExclusions(IndexExclusions updated)
    {
        indexExclusions = updated;
        Interlocked.Increment(ref indexExclusionRevision);
    }

    private static IndexExclusions ReadIndexExclusions(SqliteConnection db, SqliteTransaction? tx = null)
    {
        var paths = new List<string>();
        using var read = Cmd(db, "SELECT full_path FROM index_exclusions", tx);
        using var rows = read.ExecuteReader();
        while (rows.Read()) paths.Add(rows.GetString(0));
        return new(paths.ToArray());
    }

    private static string ResolveExclusionFolder(string sourceRoot, string folder)
    {
        string value = folder.Trim().Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        if (value.Length is 0 or > 32760 || value.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            value.StartsWith(@"\\.\", StringComparison.Ordinal) || Path.IsPathRooted(value) && !Path.IsPathFullyQualified(value))
            throw new ArgumentException("请输入来源下的相对目录或完整目录路径。");
        string root = Path.GetPathRoot(value) ?? "";
        foreach (string part in value[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException("目录路径包含无效的部分。");
        }
        string target = NormalizeRoot(Path.IsPathFullyQualified(value) ? value : Path.Combine(sourceRoot, value));
        if (!AtOrBelow(target, sourceRoot) || StringComparer.OrdinalIgnoreCase.Equals(target, sourceRoot))
            throw new ArgumentException("只能排除该来源下的子目录。");
        return target;
    }

    private static bool AtOrBelow(string path, string root) =>
        StringComparer.OrdinalIgnoreCase.Equals(path, root) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static (string From, string To) DescendantKeys(string path)
    {
        var prefix = Key(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return (prefix + Path.DirectorySeparatorChar, prefix + (char)(Path.DirectorySeparatorChar + 1));
    }

    private static (string Name, object? Value)[] ExclusionParameters(string path)
    {
        var (from, to) = DescendantKeys(path);
        return [("$key", Key(path)), ("$from", from), ("$to", to)];
    }

    private static string ExclusionRangeSql(string field) => $"({field}=$key OR ({field}>=$from AND {field}<$to))";

    private static string IndexExcludedSql(string field) => $"""
        EXISTS(SELECT 1 FROM index_exclusions excluded WHERE
            {field}=excluded.path_key OR
            substr({field},1,length(excluded.path_key)+1)=excluded.path_key||char({(int)Path.DirectorySeparatorChar}))
        """;

    private static bool IsIndexPathExcluded(SqliteConnection db, SqliteTransaction? tx, string path)
    {
        using var command = Cmd(db, $"SELECT 1 WHERE {IndexExcludedSql("$path")}", tx, ("$path", Key(path)));
        return command.ExecuteScalar() is not null;
    }

    private sealed class IndexExclusions(string[] paths)
    {
        internal string[] Paths { get; } = paths;
        private readonly HashSet<string> keys = paths.Select(Key).ToHashSet(StringComparer.Ordinal);

        internal bool Contains(string path)
        {
            if (keys.Count == 0) return false;
            for (string? key = Key(Path.TrimEndingDirectorySeparator(path)); key is not null; key = Path.GetDirectoryName(key))
                if (keys.Contains(key)) return true;
            return false;
        }

        internal bool SameRules(IndexExclusions other) => keys.SetEquals(other.keys);
    }
}
