using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    private readonly SemaphoreSlim personScanGate = new(1, 1);
    private const string PersonFileColumns = """
        e.id,e.name,e.full_path,e.relative_path,e.extension,e.kind,e.size,e.modified,e.source_id,s.name,
        s.node_id,e.category_path,s.status,e.title,e.artist,e.album,e.tags,COALESCE(i.identity,'')
        """;
    private const string PersonFileTables = """
        FROM entries e JOIN sources s ON s.id=e.source_id
        LEFT JOIN file_identity i ON i.path_key=e.path_key AND i.size=e.size AND i.modified=e.modified
        """;

    private static FileItem ReadPersonFile(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2),
        r.GetString(3), r.GetString(4), r.GetString(5), r.GetInt64(6), Time(r.GetString(7)), r.GetString(8),
        r.GetString(9), r.GetString(10), r.GetString(11), r.GetString(12), r.GetString(13), r.GetString(14),
        r.GetString(15), r.GetString(16), Identity: r.GetString(17));

    private static string PersonFilePrivacy => $"s.is_private=$priv AND ($priv=1 OR NOT ({PrivatePathSql("e.path_key")}))";

    private static (string Relative, string FullPath) ResolveVisibleFolder(SqliteConnection db, SqliteTransaction? tx,
        string sourceId, string relative, bool privacyMode)
    {
        if (Path.IsPathRooted(relative)) throw new ArgumentException("文件夹须位于选定来源内。");
        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(part => part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new ArgumentException("文件夹路径无效。");
        relative = string.Join(Path.DirectorySeparatorChar, parts);
        using var source = Cmd(db, "SELECT root_path FROM sources WHERE id=$source AND is_private=$priv",
            tx, ("$source", sourceId), ("$priv", privacyMode));
        if (source.ExecuteScalar() is not string root) throw new IOException("当前空间中找不到此来源。");
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!Within(root, full)) throw new IOException("文件夹已离开当前来源。");
        if (IsIndexPathExcluded(db, tx, full)) throw new IOException("文件夹已从索引排除。");
        if (!privacyMode)
        {
            using var overlaps = Cmd(db, $"SELECT 1 WHERE {PrivatePathSql("$folderPath")}", tx, ("$folderPath", Key(full)));
            if (overlaps.ExecuteScalar() is not null) throw new IOException("当前空间中找不到此文件夹。");
        }
        return (relative, full);
    }

    private static (string Filter, (string, object?)[] Parameters) PersonFilter(
        SqliteConnection db, SqliteTransaction? tx, PersonSelection selection)
    {
        var parameters = new List<(string, object?)> { ("$priv", selection.PrivacyMode) };
        var where = new List<string> { PersonFilePrivacy, "e.kind IN ('image','video')" };
        switch (selection)
        {
            case PersonFolder folder:
                var (relative, _) = ResolveVisibleFolder(db, tx, folder.SourceId, folder.RelativePath, folder.PrivacyMode);
                var prefix = relative.Length == 0 ? "" : Key(relative) + Path.DirectorySeparatorChar;
                parameters.Add(("$source", folder.SourceId));
                where.Add("e.source_id=$source");
                if (prefix.Length > 0)
                {
                    where.Add("e.relative_key >= $prefix AND e.relative_key < $prefixEnd");
                    parameters.Add(("$prefixEnd", prefix[..^1] + (char)(Path.DirectorySeparatorChar + 1)));
                }
                if (!folder.IncludeSubfolders)
                {
                    where.Add("instr(substr(e.relative_key,length($prefix)+1),$separator)=0");
                    parameters.Add(("$separator", Path.DirectorySeparatorChar.ToString()));
                }
                if (prefix.Length > 0 || !folder.IncludeSubfolders) parameters.Add(("$prefix", prefix));
                break;
            case PersonFiles selected:
                var files = selected.Files.Where(f => f.Kind is "image" or "video").DistinctBy(f => Key(f.FullPath));
                parameters.Add(("$selection", JsonSerializer.Serialize(files.Select(f =>
                    new { f.Id, PathKey = Key(f.FullPath), f.SourceId, f.Size, Modified = Stamp(f.ModifiedUtc), f.Identity }))));
                where.Add("""
                    e.id IN (SELECT selected.id FROM json_each($selection)
                        JOIN entries selected ON selected.id=json_extract(value,'$.Id')
                        LEFT JOIN file_identity identity ON identity.path_key=selected.path_key
                            AND identity.size=selected.size AND identity.modified=selected.modified
                        WHERE json_extract(value,'$.PathKey')=selected.path_key
                        AND json_extract(value,'$.SourceId')=selected.source_id
                        AND json_extract(value,'$.Size')=selected.size AND json_extract(value,'$.Modified')=selected.modified
                        AND json_extract(value,'$.Identity')=COALESCE(identity.identity,''))
                    """);
                break;
            default:
                throw new ArgumentException("请选择文件夹或指定的图片、视频。");
        }
        if (selection.HideDotfiles)
        {
            where.Add("e.relative_key NOT LIKE '.%' AND instr(e.relative_key,$dotSeparator)=0");
            parameters.Add(("$dotSeparator", Path.DirectorySeparatorChar + "."));
        }
        return (string.Join(" AND ", where), parameters.ToArray());
    }

    public PersonFolder? GetRememberedPersonFolder(PersonFolder folder, RecognitionDomain domain)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var (relative, _) = ResolveVisibleFolder(db, tx, folder.SourceId, folder.RelativePath, folder.PrivacyMode);
        using var query = Cmd(db, """
            SELECT include_subfolders FROM person_scan_scopes
            WHERE source_id=$source AND folder_relative_key=$folder AND domain=$domain AND is_private=$priv
            """, tx, ("$source", folder.SourceId), ("$folder", Key(relative)), ("$domain", (int)domain), ("$priv", folder.PrivacyMode));
        return query.ExecuteScalar() is long recursive ? folder with { IncludeSubfolders = recursive != 0 } : null;
    }

    [SupportedOSPlatform("windows")]
    public async Task<PersonScanReport> RunPersonScanAsync(PersonSelection selection, IPersonRecognitionEngine engine,
        bool rememberFolder = false, IProgress<PersonScanProgress>? progress = null, CancellationToken token = default)
    {
        if (!Enum.IsDefined(engine.Domain) || string.IsNullOrWhiteSpace(engine.ModelKey))
            throw new ArgumentException("识别模型无效。");
        if (!await personScanGate.WaitAsync(0, token).ConfigureAwait(false))
            throw new InvalidOperationException("另一个人物/角色识别任务正在运行。");
        var revision = PrivacyRevision;
        try
        {
            List<FileItem> files = [];
            using (var db = Open())
            using (var tx = db.BeginTransaction(deferred: !rememberFolder))
            {
                if (selection is PersonFolder folder)
                {
                    var (relative, fullPath) = ResolveVisibleFolder(db, tx, folder.SourceId, folder.RelativePath, folder.PrivacyMode);
                    SafePath.EnsureNoReparsePoints(fullPath);
                    if (!Directory.Exists(fullPath)) throw new IOException("文件夹不可用。");
                    if (rememberFolder)
                    {
                        using var save = Cmd(db, """
                            INSERT INTO person_scan_scopes VALUES($id,$source,$path,$key,$recursive,$domain,$priv,$created)
                            ON CONFLICT(source_id,folder_relative_key,domain) DO UPDATE SET
                                include_subfolders=excluded.include_subfolders,is_private=excluded.is_private
                            """, tx, ("$id", Guid.NewGuid().ToString("N")), ("$source", folder.SourceId), ("$path", relative),
                            ("$key", Key(relative)), ("$recursive", folder.IncludeSubfolders), ("$domain", (int)engine.Domain),
                            ("$priv", folder.PrivacyMode), ("$created", Stamp(DateTime.UtcNow)));
                        save.ExecuteNonQuery();
                    }
                }
                var (where, parameters) = PersonFilter(db, tx, selection);
                using var query = Cmd(db, $"""
                    SELECT {PersonFileColumns} {PersonFileTables} WHERE {where} ORDER BY e.relative_key,e.id
                    """, tx, parameters);
                using var rows = query.ExecuteReader();
                while (rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    files.Add(ReadPersonFile(rows));
                }
                rows.Close();
                token.ThrowIfCancellationRequested();
                tx.Commit();
            }
            int reused = 0, processed = 0, noFace = 0, failed = 0;
            for (int index = 0; index < files.Count; index++)
            {
                CheckPersonRun(revision, token);
                var file = files[index];
                progress?.Report(new(index, files.Count, file.Name));
                if (file.Status is not ("Online" or "Partial")) { failed++; continue; }
                FileStamp stamp;
                try
                {
                    stamp = SafePath.Capture(file.FullPath);
                    if (stamp.Size != file.Size || stamp.ModifiedUtc != file.ModifiedUtc ||
                        file.Identity.Length != 0 && file.Identity != stamp.Identity)
                    { failed++; continue; }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { failed++; continue; }

                using (var db = Open())
                {
                    using var read = db.BeginTransaction(deferred: true);
                    if (!IsCurrentPersonFile(db, read, file, stamp, selection.PrivacyMode)) { failed++; continue; }
                    using var previous = Cmd(db, """
                        SELECT 1 FROM face_scans WHERE source_id=$source AND relative_key=$key AND domain=$domain
                          AND is_private=$priv AND model_key=$model AND file_identity=$identity
                          AND size=$size AND modified=$modified AND status IN ('Processed','NoFace')
                        """, read, ("$source", file.SourceId), ("$key", Key(file.RelativePath)), ("$domain", (int)engine.Domain),
                        ("$priv", selection.PrivacyMode), ("$model", engine.ModelKey), ("$identity", stamp.Identity),
                        ("$size", stamp.Size), ("$modified", Stamp(stamp.ModifiedUtc)));
                    if (previous.ExecuteScalar() is not null) { reused++; continue; }
                }
                CheckPersonRun(revision, token);
                IReadOnlyList<PersonFeature> features = [];
                string status;
                try
                {
                    features = PreparePersonFeatures(engine.Domain, file,
                        await engine.AnalyzeAsync(file, token).ConfigureAwait(false), token);
                    status = features.Count == 0 ? "NoFace" : "Processed";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { status = "Failed"; }
                CheckPersonRun(revision, token);
                try
                {
                    if (SafePath.Capture(file.FullPath) != stamp) { failed++; continue; }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { failed++; continue; }
                if (!SavePersonScan(file, stamp, selection.PrivacyMode, engine, status, features, token)) { failed++; continue; }
                if (status == "Failed") failed++;
                else if (status == "NoFace") noFace++;
                else processed++;
            }
            CheckPersonRun(revision, token);
            ClusterPersonScope(selection, engine.Domain, engine.ModelKey, token);
            progress?.Report(new(files.Count, files.Count, ""));
            return new(files.Count, reused, processed, noFace, failed);
        }
        finally { personScanGate.Release(); }
    }

    private void CheckPersonRun(long revision, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (revision != PrivacyRevision) throw new IOException("来源的隐私归属已变化。请重新选择识别范围。");
    }

    private static bool IsCurrentPersonFile(SqliteConnection db, SqliteTransaction tx, FileItem file, FileStamp stamp, bool privacyMode)
    {
        using var query = Cmd(db, $"""
            SELECT 1 {PersonFileTables}
            WHERE {PersonFilePrivacy} AND e.id=$id AND e.source_id=$source AND e.path_key=$path
                AND e.size=$size AND e.modified=$modified AND (i.identity IS NULL OR i.identity=$identity)
                AND s.status IN ('Online','Partial')
            """, tx, ("$priv", privacyMode), ("$id", file.Id), ("$source", file.SourceId), ("$path", Key(stamp.Path)),
            ("$size", stamp.Size), ("$modified", Stamp(stamp.ModifiedUtc)), ("$identity", stamp.Identity));
        return query.ExecuteScalar() is not null;
    }

    private bool SavePersonScan(FileItem file, FileStamp stamp, bool privacyMode, IPersonRecognitionEngine engine,
        string status, IReadOnlyList<PersonFeature> features, CancellationToken token)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        if (!IsCurrentPersonFile(db, tx, file, stamp, privacyMode)) return false;
        string relative = Key(file.RelativePath), path = Key(file.FullPath);
        using var replace = Cmd(db, """
            DELETE FROM face_scans WHERE source_id=$source AND relative_key=$key AND domain=$domain;
            INSERT INTO face_scans(source_id,relative_key,domain,path_key,size,modified,file_identity,
                model_key,is_private,status,face_count,updated)
            VALUES($source,$key,$domain,$path,$size,$modified,$identity,$model,$priv,$status,$count,$updated);
            """, tx, ("$source", file.SourceId), ("$key", relative), ("$domain", (int)engine.Domain), ("$path", path),
            ("$size", stamp.Size), ("$modified", Stamp(stamp.ModifiedUtc)), ("$identity", stamp.Identity), ("$model", engine.ModelKey),
            ("$priv", privacyMode), ("$status", status), ("$count", features.Count), ("$updated", Stamp(DateTime.UtcNow)));
        replace.ExecuteNonQuery();
        foreach (var feature in features)
        {
            token.ThrowIfCancellationRequested();
            using var add = Cmd(db, """
                INSERT INTO face_occurrences(id,source_id,relative_key,domain,path_key,full_path,media_kind,frame_seconds,
                    bbox_json,embedding_blob,det_score,sharpness,pose_symmetry,area_ratio,crop_cache_key,crop_jpeg,is_private)
                VALUES($id,$source,$relative,$domain,$path,$full,$kind,$seconds,$box,$embedding,$score,$sharpness,
                    $pose,$area,$id,$crop,$priv)
                """, tx, ("$id", Guid.NewGuid().ToString("N")), ("$source", file.SourceId), ("$relative", relative),
                ("$domain", (int)engine.Domain), ("$path", path), ("$full", file.FullPath), ("$kind", file.Kind),
                ("$seconds", feature.FrameSeconds), ("$box", JsonSerializer.Serialize(feature.Box)), ("$embedding", VectorBytes(feature.Embedding)),
                ("$score", feature.DetectionScore), ("$sharpness", feature.Sharpness), ("$pose", feature.PoseSymmetry),
                ("$area", feature.AreaRatio), ("$crop", feature.CropJpeg), ("$priv", privacyMode));
            add.ExecuteNonQuery();
        }
        token.ThrowIfCancellationRequested();
        tx.Commit();
        return true;
    }

    private const string PersonResultsJoin = """
        JOIN face_scans fs ON fs.source_id=e.source_id AND fs.relative_key=e.relative_key
            AND fs.size=e.size AND fs.modified=e.modified AND fs.path_key=e.path_key
            AND (i.identity IS NULL OR fs.file_identity=i.identity) AND fs.is_private=$priv AND fs.domain=$domain
        JOIN face_occurrences f ON f.source_id=fs.source_id AND f.relative_key=fs.relative_key
            AND f.domain=fs.domain AND f.is_private=$priv
        LEFT JOIN person_clusters c ON c.id=f.cluster_id AND c.is_private=$priv AND c.domain=f.domain AND c.model_key=fs.model_key
        """;

    public IReadOnlyList<PersonOccurrence> GetPersonOccurrences(PersonSelection selection, RecognitionDomain domain,
        PersonQualityFilter quality = PersonQualityFilter.All, CancellationToken token = default)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var (where, parameters) = PersonFilter(db, tx, selection);
        var filter = quality switch
        {
            PersonQualityFilter.BestCloseUp => "AND f.sharpness>=0.45 AND f.pose_symmetry>=0.55 AND f.area_ratio>=0.06",
            PersonQualityFilter.Blurry => "AND f.sharpness<0.25",
            _ => ""
        };
        using var query = Cmd(db, $"""
            SELECT {PersonFileColumns},f.id,c.id,COALESCE(c.name,''),f.cluster_confidence,f.frame_seconds,
                f.sharpness,f.pose_symmetry,f.area_ratio
            {PersonFileTables} {PersonResultsJoin}
            WHERE {where} AND f.cluster_confidence<>'Ignored' {filter}
            ORDER BY (c.id IS NULL), (c.name=''),c.name,c.id, f.sharpness DESC,f.area_ratio DESC,f.id
            """, tx, [.. parameters, ("$domain", (int)domain)]);
        using var rows = query.ExecuteReader();
        var list = new List<PersonOccurrence>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            list.Add(new(rows.GetString(18), ReadPersonFile(rows), rows.IsDBNull(19) ? null : rows.GetString(19),
                rows.GetString(20), Enum.Parse<PersonMatch>(rows.GetString(21)), rows.IsDBNull(22) ? null : rows.GetDouble(22),
                rows.GetDouble(23), rows.GetDouble(24), rows.GetDouble(25)));
        }
        return list;
    }

    public byte[]? ReadPersonCrop(PersonSelection selection, RecognitionDomain domain, string id)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var (where, parameters) = PersonFilter(db, tx, selection);
        using var query = Cmd(db, $"""
            SELECT f.crop_jpeg {PersonFileTables} {PersonResultsJoin} WHERE f.id=$id AND {where}
            """, tx, [.. parameters, ("$domain", (int)domain), ("$id", id)]);
        return query.ExecuteScalar() as byte[];
    }

    public async Task<int> ClearPersonFolderAsync(PersonFolder folder, CancellationToken token = default)
    {
        if (!await personScanGate.WaitAsync(0, token).ConfigureAwait(false))
            throw new InvalidOperationException("请先取消正在运行的人物/角色识别。");
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var (relative, _) = ResolveVisibleFolder(db, tx, folder.SourceId, folder.RelativePath, folder.PrivacyMode);
            string prefix = relative.Length == 0 ? "" : Key(relative) + Path.DirectorySeparatorChar;
            using var delete = Cmd(db, """
                DELETE FROM face_scans WHERE source_id=$source AND is_private=$priv AND
                    ($prefix='' OR (relative_key >= $prefix AND relative_key < $end))
                """, tx, ("$source", folder.SourceId), ("$priv", folder.PrivacyMode), ("$prefix", prefix),
                ("$end", prefix.Length == 0 ? "" : prefix[..^1] + (char)(Path.DirectorySeparatorChar + 1)));
            int count = delete.ExecuteNonQuery();
            token.ThrowIfCancellationRequested();
            tx.Commit();
            return count;
        }
        finally { personScanGate.Release(); }
    }

    private static byte[] VectorBytes(float[] vector) => MemoryMarshal.AsBytes(vector.AsSpan()).ToArray();
    private static float[] ReadVector(SqliteDataReader reader, int ordinal) =>
        MemoryMarshal.Cast<byte, float>((byte[])reader.GetValue(ordinal)).ToArray();
}
