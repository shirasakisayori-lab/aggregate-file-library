using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;

namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    public void SetSourceAllowRecycle(string sourceId, bool allowRecycle)
    {
        using var db = Open();
        using var update = Cmd(db, "UPDATE sources SET allow_recycle=$allow WHERE id=$id", null,
            ("$allow", allowRecycle), ("$id", sourceId));
        if (update.ExecuteNonQuery() != 1) throw new ArgumentException("来源不存在。");
    }

    [SupportedOSPlatform("windows")]
    public FileStamp PrepareFolderCreation(string sourceId, string relativePath, bool privacyMode)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var (_, parent) = ResolveVisibleFolder(db, tx, sourceId, relativePath, privacyMode);
        RequireWritableFolder(db, tx, sourceId, parent, privacyMode);
        using var directory = SafePath.OpenDirectory(parent, out var stamp);
        return stamp;
    }

    [SupportedOSPlatform("windows")]
    public async Task CreateFolderAsync(string sourceId, string relativePath, bool privacyMode, FileStamp expectedParent,
        string name, CancellationToken token = default)
    {
        name = ValidateFileName(name);
        await scanGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var (relative, parent) = ResolveVisibleFolder(db, tx, sourceId, relativePath, privacyMode);
            var child = Path.Combine(parent, name);
            RequireWritableFolder(db, tx, sourceId, child, privacyMode);
            using var directory = SafePath.OpenDirectory(parent, out var current);
            if (current != expectedParent) throw new IOException("目标文件夹已变化，请重新选择。");
            token.ThrowIfCancellationRequested();
            SafePath.CreateChildDirectory(child);
            var childRelative = Path.Combine(relative, name);
            try
            {
                using var insert = Cmd(db, """
                    INSERT INTO created_source_folders(source_id,relative_key,relative_path) VALUES($source,$key,$path)
                    ON CONFLICT(source_id,relative_key) DO UPDATE SET relative_path=excluded.relative_path
                    """, tx, ("$source", sourceId), ("$key", Key(childRelative)), ("$path", childRelative));
                insert.ExecuteNonQuery();
                tx.Commit();
            }
            catch (SqliteException ex)
            {
                throw new IOException("文件夹已创建，但未能更新目录视图。可在资源管理器中查看。", ex);
            }
        }
        finally { scanGate.Release(); }
    }

    private void RequireWritableFolder(SqliteConnection db, SqliteTransaction tx, string sourceId, string path, bool privacyMode)
    {
        if (Within(DataDirectory, path)) throw new IOException("无法写入资料库内部目录。");
        if (IsIndexPathExcluded(db, tx, path)) throw new IOException("该目录已从索引排除，请选择其他目录。");
        var roots = ReadWriteSources(db, tx).Where(s => Within(s.Source.RootPath, path)).ToArray();
        if (!roots.Any(s => s.Source.Id == sourceId) || roots.Any(s => !s.Source.AllowRecycle))
            throw new IOException("请先为目标目录及重叠来源启用文件写入权限。");
        if (!privacyMode)
        {
            using var query = Cmd(db, $"SELECT 1 WHERE {PrivatePathSql("$path")}", tx, ("$path", Key(path)));
            if (query.ExecuteScalar() is not null) throw new IOException("此目录无法在当前空间写入。");
        }
    }

    public IReadOnlyList<FileWriteItem> PrepareRecycleBatch(IEnumerable<FileItem> selection, CancellationToken cancellationToken = default)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var sources = ReadWriteSources(db, tx);
        var items = new List<FileWriteItem>();
        foreach (var item in selection.DistinctBy(f => Key(f.FullPath)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = new FileStamp(item.FullPath, item.Size, item.ModifiedUtc, item.Identity);
            var associated = AssociatedSources(db, tx, sources, file.Path);
            items.Add(new(file, associated));
        }
        tx.Commit();
        return items;
    }

    [SupportedOSPlatform("windows")]
    public IReadOnlyList<FileWriteItem> PrepareExternalFiles(IEnumerable<string> paths) =>
        paths.Select(Path.GetFullPath).DistinctBy(Key).Select(path => new FileWriteItem(SafePath.Capture(path), [])).ToArray();

    [SupportedOSPlatform("windows")]
    public Task<IReadOnlyList<FileWriteResult>> RecycleFilesAsync(IReadOnlyList<FileWriteItem> items,
        IReadOnlyCollection<string>? approveSourceIds = null, CancellationToken cancellationToken = default) =>
        RunFileWritesAsync(items, ShellWriteMode.Recycle, null, approveSourceIds ?? [], cancellationToken);

    [SupportedOSPlatform("windows")]
    public Task<IReadOnlyList<FileWriteResult>> MoveOrCopyFilesAsync(IReadOnlyList<FileWriteItem> items, string destination,
        bool move, CancellationToken cancellationToken = default) =>
        RunFileWritesAsync(items, move ? ShellWriteMode.Move : ShellWriteMode.Copy, NormalizeRoot(destination), [], cancellationToken);

    [SupportedOSPlatform("windows")]
    public async Task<FileWriteResult> RenameFileAsync(FileWriteItem item, string newFileName,
        IReadOnlyCollection<string>? approveSourceIds = null, CancellationToken cancellationToken = default)
    {
        string name = ValidateFileName(newFileName);
        string original = item.File.Path;
        string target = Path.Combine(Path.GetDirectoryName(original)!, name);
        bool caseOnly = Key(target) == Key(original);
        await scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ShellFileOperations.RunAsync(() =>
            {
                using var db = Open();
                using var tx = db.BeginTransaction();
                foreach (string id in (approveSourceIds ?? []).Distinct())
                {
                    string[] roots = item.Sources.Where(s => s.Id == id).Select(s => s.RootPath)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    if (roots.Length != 1) throw new ArgumentException("来源权限确认已失效。");
                    using var update = Cmd(db, "UPDATE sources SET allow_recycle=1 WHERE id=$id AND root_key=$root", tx,
                        ("$id", id), ("$root", Key(roots[0])));
                    if (update.ExecuteNonQuery() != 1) throw new ArgumentException("来源已变化，请重新确认。");
                }
                var sources = ReadWriteSources(db, tx);
                FileWriteResult result;
                try
                {
                    if (cancellationToken.IsCancellationRequested) throw new IOException("操作已取消。");
                    ValidateFileWrite(db, tx, sources, item, ShellWriteMode.Move, target, caseOnly);
                    result = string.Equals(original, target, StringComparison.Ordinal)
                        ? new(original, FileWriteStatus.Succeeded, original, null)
                        : ShellFileOperations.Execute(new(ShellWriteMode.Move, item.File, target, StrictTarget: true), cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    result = new(original, FileWriteStatus.Skipped, null, ex.Message);
                }
                if (result.Status == FileWriteStatus.Unconfirmed && !string.Equals(original, target, StringComparison.Ordinal) &&
                    !ShellFileOperations.HasExactEntry(original) && ShellFileOperations.HasExactEntry(target))
                {
                    var displaced = SafePath.Capture(target);
                    if (displaced != item.File with { Path = target })
                        throw new IOException("重命名结果未能核对，请检查文件位置。");
                    RecoverSingleRename(displaced, original, new IOException(result.Message ?? "Windows 未确认重命名结果。"));
                }
                if (result.Status == FileWriteStatus.Succeeded && !string.Equals(original, target, StringComparison.Ordinal))
                {
                    FileStamp? moved = null;
                    try
                    {
                        moved = SafePath.Capture(result.NewPath!);
                        if (moved != item.File with { Path = moved.Path })
                            throw new IOException("重命名后的文件身份或内容已变化。");
                        IndexTransfer(db, tx, sources, item.File, moved.Path, move: true);
                        tx.Commit();
                    }
                    catch (Exception ex)
                    {
                        if (moved is not null && moved == item.File with { Path = moved.Path })
                            RecoverSingleRename(moved, original, ex);
                        throw;
                    }
                }
                else tx.Commit();
                return result;
            }).ConfigureAwait(false);
        }
        finally { scanGate.Release(); }
    }

    [SupportedOSPlatform("windows")]
    private static void RecoverSingleRename(FileStamp moved, string original, Exception cause)
    {
        if (!StringComparer.OrdinalIgnoreCase.Equals(moved.Path, original))
        {
            RecoverRenames([(moved, original)], cause);
            return;
        }
        _ = ShellFileOperations.Execute(new(ShellWriteMode.Move, moved, original, StrictTarget: true), CancellationToken.None);
        if (!ShellFileOperations.HasExactEntry(original) || ShellFileOperations.HasExactEntry(moved.Path))
            throw new IOException($"重命名后索引未能保存，文件位置需人工核对：{Path.GetFileName(moved.Path)}。{cause.Message}", cause);
    }

    [SupportedOSPlatform("windows")]
    private async Task<IReadOnlyList<FileWriteResult>> RunFileWritesAsync(IReadOnlyList<FileWriteItem> items, ShellWriteMode mode,
        string? folder, IReadOnlyCollection<string> approveSourceIds, CancellationToken token)
    {
        await scanGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await ShellFileOperations.RunAsync<IReadOnlyList<FileWriteResult>>(() =>
            {
                using var db = Open();
                using var tx = db.BeginTransaction();
                if (approveSourceIds.Count > 0)
                {
                    var reviewed = items.SelectMany(item => item.Sources).ToLookup(s => s.Id);
                    foreach (string id in approveSourceIds.Distinct())
                    {
                        string[] roots = reviewed[id].Select(s => s.RootPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                        if (roots.Length != 1) throw new ArgumentException("来源权限确认已失效。");
                        using var update = Cmd(db, "UPDATE sources SET allow_recycle=1 WHERE id=$id AND root_key=$root", tx,
                            ("$id", id), ("$root", Key(roots[0])));
                        if (update.ExecuteNonQuery() != 1) throw new ArgumentException("来源已变化，请重新确认。");
                    }
                }
                var sources = ReadWriteSources(db, tx);
                var recycleLimits = mode == ShellWriteMode.Recycle ? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) : null;
                var results = new List<FileWriteResult>();
                foreach (var item in items.DistinctBy(item => Key(item.File.Path)))
                {
                    var file = item.File;
                    var target = folder is null ? null : Path.Combine(folder, Path.GetFileName(file.Path));
                    FileWriteResult result;
                    try
                    {
                        if (token.IsCancellationRequested) throw new IOException("操作已取消。");
                        ValidateFileWrite(db, tx, sources, item, mode, target);
                        result = ShellFileOperations.Execute(new(mode, file, target), token, recycleLimits);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        result = new(file.Path, FileWriteStatus.Skipped, null, ex.Message);
                    }

                    if (result.Status == FileWriteStatus.Succeeded)
                    {
                        if (mode == ShellWriteMode.Recycle) RemoveIndexedPath(db, tx, file.Path);
                        else IndexTransfer(db, tx, sources, file, result.NewPath!, mode == ShellWriteMode.Move);
                    }
                    results.Add(result);
                }
                tx.Commit();
                return results;
            }).ConfigureAwait(false);
        }
        finally { scanGate.Release(); }
    }

    private sealed record WriteScope(SourceRoot Source, bool IsFolderSync)
    {
        public FileWriteSource Authorization => new(Source.Id, Source.Name, Source.RootPath, Source.AllowRecycle, IsFolderSync);

        public bool Covers(string path) => Within(Source.RootPath, path) &&
            (Source.Recursive || Key(Path.GetDirectoryName(path)!) == Key(Source.RootPath));
    }

    private static WriteScope[] ReadWriteSources(SqliteConnection db, SqliteTransaction tx)
    {
        using var query = Cmd(db, """
            SELECT s.id,s.node_id,s.name,s.root_path,s.recursive,s.status,s.allow_recycle,COALESCE(a.linked_sync,0)
            FROM sources s LEFT JOIN audio_inbox_sources a ON a.source_id=s.id ORDER BY s.name,s.id
            """, tx);
        using var rows = query.ExecuteReader();
        var result = new List<WriteScope>();
        while (rows.Read())
            result.Add(new(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetBoolean(4),
                rows.GetString(5), null, 0, null, AllowRecycle: rows.GetBoolean(6)), rows.GetBoolean(7)));
        return result.ToArray();
    }

    private static FileWriteSource[] AssociatedSources(SqliteConnection db, SqliteTransaction tx, WriteScope[] sources, string path)
    {
        using var query = Cmd(db, "SELECT source_id FROM entries WHERE path_key=$key", tx, ("$key", Key(path)));
        using var rows = query.ExecuteReader();
        var indexed = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read()) indexed.Add(rows.GetString(0));
        return sources.Where(s => s.Covers(path) || indexed.Contains(s.Source.Id)).Select(s => s.Authorization).ToArray();
    }

    [SupportedOSPlatform("windows")]
    private void ValidateFileWrite(SqliteConnection db, SqliteTransaction tx, WriteScope[] sources,
        FileWriteItem item, ShellWriteMode mode, string? target, bool sameKeyRename = false)
    {
        var file = item.File;
        if (file.Identity.Length == 0 || SafePath.Capture(file.Path) != file)
            throw new IOException("文件身份、大小或修改时间已变化，请重新刷新并选择。");
        if (Within(DataDirectory, file.Path)) throw new IOException("无法用文件整理操作处理资料库内部文件。");
        if (mode != ShellWriteMode.Copy)
        {
            ValidateIndexedFile(db, tx, file);
            var associated = AssociatedSources(db, tx, sources, file.Path);
            if (associated.Length == 0 || associated.Any(s => !s.AllowRecycle || !Within(s.RootPath, file.Path)))
                throw new IOException("文件关联的来源未全部允许写入。");
            if (associated.Any(s => !item.Sources.Any(previous => previous.Id == s.Id &&
                StringComparer.OrdinalIgnoreCase.Equals(previous.RootPath, s.RootPath) && previous.IsFolderSync == s.IsFolderSync)))
                throw new IOException("文件关联的来源已变化，请重新确认。");
        }
        if (target is null) return;
        if (Within(DataDirectory, target)) throw new IOException("无法写入资料库内部目录。");
        if (IsIndexPathExcluded(db, tx, target))
            throw new IOException("目标位于已从索引排除的目录中。");
        var destinationSources = AssociatedSources(db, tx, sources, target);
        if (destinationSources.Length == 0 || !sources.Any(s => s.Covers(target)) ||
            destinationSources.Any(s => !s.AllowRecycle || !Within(s.RootPath, target)))
            throw new IOException("目标目录必须属于已允许写入的来源，重叠来源也须允许写入。");
        if (!sameKeyRename && (!SafePath.IsMissing(target) || HasAssociations(db, tx, Key(target), includeDerivedState: false)))
            throw new IOException("目标位置已有同名项目或保留的资料库关联。");
    }

    private static void ValidateIndexedFile(SqliteConnection db, SqliteTransaction tx, FileStamp file)
    {
        using var exists = Cmd(db, """
            SELECT 1 FROM entries e JOIN sources s ON s.id=e.source_id JOIN file_identity i
                ON i.path_key=e.path_key AND i.size=e.size AND i.modified=e.modified
            WHERE e.path_key=$key AND e.size=$size AND e.modified=$modified AND i.identity=$identity
                AND s.status IN ('Online','Partial') LIMIT 1
            """, tx, ("$key", Key(file.Path)), ("$size", file.Size), ("$modified", Stamp(file.ModifiedUtc)), ("$identity", file.Identity));
        if (exists.ExecuteScalar() is null) throw new IOException("索引与文件不一致，请重新刷新并选择。");
    }

    private static void RemoveIndexedPath(SqliteConnection db, SqliteTransaction tx, string path)
    {
        using var delete = Cmd(db, """
            DELETE FROM entry_fts WHERE rowid IN (SELECT id FROM entries WHERE path_key=$key);
            DELETE FROM shortgrams WHERE entry_id IN (SELECT id FROM entries WHERE path_key=$key);
            DELETE FROM entries WHERE path_key=$key;
            UPDATE audio_inbox SET present=0 WHERE path_key=$key;
            """, tx, ("$key", Key(path)));
        delete.ExecuteNonQuery();
    }

    private const string AssociationTables = """
        SELECT EXISTS(SELECT 1 FROM entries WHERE path_key=$key)
            OR EXISTS(SELECT 1 FROM file_tags WHERE path_key=$key AND tags<>'')
            OR EXISTS(SELECT 1 FROM file_tag_tokens WHERE path_key=$key)
            OR EXISTS(SELECT 1 FROM file_state WHERE path_key=$key)
            OR EXISTS(SELECT 1 FROM group_members WHERE path_key=$key)
            OR ($includeDerivedState AND (EXISTS(SELECT 1 FROM file_identity WHERE path_key=$key)
                OR EXISTS(SELECT 1 FROM video_info WHERE path_key=$key)))
            OR EXISTS(SELECT 1 FROM audio_inbox WHERE path_key=$key)
        """;

    private static bool HasAssociations(SqliteConnection db, SqliteTransaction tx, string pathKey, bool includeDerivedState = true)
    {
        using var query = Cmd(db, AssociationTables, tx, ("$key", pathKey), ("$includeDerivedState", includeDerivedState));
        return Convert.ToBoolean(query.ExecuteScalar());
    }

    private static void RelinkAssociatedPath(SqliteConnection db, SqliteTransaction tx, string previousPath,
        FileStamp next, string oldIdentity, string? newSourceId)
    {
        using var move = Cmd(db, """
            UPDATE file_tags SET path_key=$next WHERE path_key=$old;
            UPDATE file_tag_tokens SET path_key=$next WHERE path_key=$old;
            UPDATE file_state SET path_key=$next WHERE path_key=$old;
            UPDATE group_members SET path_key=$next,full_path=$path WHERE path_key=$old;
            UPDATE video_info SET path_key=$next WHERE path_key=$old;
            DELETE FROM file_identity WHERE path_key=$old;
            UPDATE audio_inbox SET identity=$identity,source_id=COALESCE($source,source_id),name=$name,name_key=$nameKey,path=$path,path_key=$next,
                size=$size,modified=$modified,present=1 WHERE path_key=$old AND identity=$oldIdentity;
            """, tx, ("$next", Key(next.Path)), ("$old", Key(previousPath)), ("$path", next.Path),
            ("$identity", next.Identity), ("$oldIdentity", oldIdentity), ("$source", newSourceId), ("$name", Path.GetFileName(next.Path)),
            ("$nameKey", Key(Path.GetFileName(next.Path))), ("$size", next.Size), ("$modified", Stamp(next.ModifiedUtc)));
        move.ExecuteNonQuery();
        RelinkAiJobPath(db,tx,previousPath,next.Path);
        WriteFileIdentity(db, tx, next);
    }

    private static void WriteFileIdentity(SqliteConnection db, SqliteTransaction tx, FileStamp file)
    {
        using var identity = Cmd(db, """
            INSERT INTO file_identity VALUES($key,$size,$modified,$identity)
            ON CONFLICT(path_key) DO UPDATE SET size=excluded.size,modified=excluded.modified,identity=excluded.identity
            """, tx, ("$key", Key(file.Path)), ("$size", file.Size), ("$modified", Stamp(file.ModifiedUtc)), ("$identity", file.Identity));
        identity.ExecuteNonQuery();
    }

    [SupportedOSPlatform("windows")]
    private void IndexTransfer(SqliteConnection db, SqliteTransaction tx, WriteScope[] sources, FileStamp original,
        string newPath, bool move)
    {
        if (IsIndexPathExcluded(db, tx, newPath)) throw new IOException("目标位于已从索引排除的目录中。");
        var next = SafePath.Capture(newPath, out var createdUtc);
        var destinations = sources.Where(s => s.Covers(next.Path)).OrderByDescending(s => s.Source.RootPath.Length).ToArray();
        using (var clear = Cmd(db, """
            DELETE FROM file_tags WHERE path_key=$next AND tags='';
            DELETE FROM video_info WHERE path_key=$next AND $next<>$old;
            """, tx, ("$next", Key(next.Path)), ("$old", Key(original.Path))))
            clear.ExecuteNonQuery();
        if (move)
        {
            RemoveIndexedPath(db, tx, original.Path);
            bool sameDirectory = StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(original.Path), Path.GetDirectoryName(next.Path));
            RelinkAssociatedPath(db, tx, original.Path, next, original.Identity, sameDirectory ? null : destinations[0].Source.Id);
        }
        else WriteFileIdentity(db, tx, next);
        string name = Path.GetFileName(newPath), ext = Path.GetExtension(newPath).ToLowerInvariant();
        var metadata = MediaMetadata.Read(newPath, ext);
        foreach (var scope in destinations)
        {
            var source = scope.Source;
            var scanned = new Scanned(name, newPath, Path.GetRelativePath(source.RootPath, newPath), ext,
                SearchLanguage.KindFor(ext), next.Size, next.ModifiedUtc, createdUtc, metadata.Title, metadata.Artist, metadata.Album, next.Identity);
            InsertScannedEntry(db, tx, source, CategoryPath(db, tx, source.NodeId), scanned);
            using var update = Cmd(db, "UPDATE sources SET status='Online',error=NULL WHERE id=$id AND status IN ('NotIndexed','Offline','Inaccessible')",
                tx, ("$id", source.Id));
            update.ExecuteNonQuery();
        }
    }
}
