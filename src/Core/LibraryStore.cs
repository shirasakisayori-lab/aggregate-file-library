using Microsoft.Data.Sqlite;
using SQLitePCL;
using System.Globalization;
using System.Text.Json;

namespace FileLibrary.Core;

public sealed partial class LibraryStore : IDisposable
{
    private const int DatabaseSchemaVersion = 9;
    private readonly SemaphoreSlim scanGate = new(1, 1);
    private readonly string connectionString;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public string DataDirectory { get; }
    public string DatabasePath => Path.Combine(DataDirectory, "library.db");
    public LibraryStore(string dataDirectory, IVideoTools? videoTools = null, TimeProvider? clock = null)
    {
        audioClock = clock ?? TimeProvider.System;
        DataDirectory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(DataDirectory);
        connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = true, DefaultTimeout = 30 }.ToString();
        VideoTools = videoTools ?? DiscoverVideoTools();
        ownsVideoTools = videoTools is null;
        using var db = Open();
        int oldVersion;
        using (var version = Cmd(db, "PRAGMA user_version")) oldVersion = Convert.ToInt32(version.ExecuteScalar());
        if (oldVersion > DatabaseSchemaVersion) throw new InvalidOperationException("资料库版本较新，请使用对应版本的程序。");
        var sourceColumns = new HashSet<string>(StringComparer.Ordinal);
        using(var columns=Cmd(db,"PRAGMA table_info(sources)"))
        using(var reader=columns.ExecuteReader())
            while (reader.Read()) sourceColumns.Add(reader.GetString(1));
        if (sourceColumns.Count > 0 && oldVersion < DatabaseSchemaVersion)
            BackupDatabase(db, oldVersion < 8 ? "before-v8" : "before-v9");
        using(var journal=Cmd(db,"PRAGMA journal_mode=WAL"))journal.ExecuteNonQuery();
        using var tx=db.BeginTransaction();
        var nodeColumns = new HashSet<string>(StringComparer.Ordinal);
        using (var columns = Cmd(db, "PRAGMA table_info(nodes)", tx))
        using (var reader = columns.ExecuteReader())
            while (reader.Read()) nodeColumns.Add(reader.GetString(1));
        if (nodeColumns.Count > 0 && !nodeColumns.Contains("is_private"))
        {
            using var migration = Cmd(db, "ALTER TABLE nodes ADD COLUMN is_private INTEGER NOT NULL DEFAULT 0", tx);
            migration.ExecuteNonQuery();
        }
        if (sourceColumns.Count > 0 && !sourceColumns.Contains("parent_source_id"))
        {
            using var migration=Cmd(db,"ALTER TABLE sources ADD COLUMN parent_source_id TEXT REFERENCES sources(id) ON DELETE SET NULL DEFERRABLE INITIALLY DEFERRED",tx);
            migration.ExecuteNonQuery();
        }
        if (sourceColumns.Count > 0 && !sourceColumns.Contains("allow_recycle"))
        {
            using var migration = Cmd(db, "ALTER TABLE sources ADD COLUMN allow_recycle INTEGER NOT NULL DEFAULT 0", tx);
            migration.ExecuteNonQuery();
        }
        if (sourceColumns.Count > 0 && !sourceColumns.Contains("is_private"))
        {
            using var migration = Cmd(db, "ALTER TABLE sources ADD COLUMN is_private INTEGER NOT NULL DEFAULT 0", tx);
            migration.ExecuteNonQuery();
        }
        using (var groupExists = Cmd(db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='file_groups'", tx))
        {
            if (groupExists.ExecuteScalar() is not null)
            {
                bool hasPrivacy = false;
                using (var columns = Cmd(db, "PRAGMA table_info(file_groups)", tx))
                using (var reader = columns.ExecuteReader()) while (reader.Read()) hasPrivacy |= reader.GetString(1) == "is_private";
                if (!hasPrivacy) { using var migrate = Cmd(db, "ALTER TABLE file_groups ADD COLUMN is_private INTEGER NOT NULL DEFAULT 0", tx); migrate.ExecuteNonQuery(); }
            }
        }
        using (var exists = Cmd(db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='foobar_deliveries'", tx))
        {
            if (exists.ExecuteScalar() is not null)
            {
                bool hasPrivacy = false;
                using (var columns = Cmd(db, "PRAGMA table_info(foobar_deliveries)", tx))
                using (var reader = columns.ExecuteReader()) while (reader.Read()) hasPrivacy |= reader.GetString(1) == "privacy_mode";
                if (!hasPrivacy) { using var migrate = Cmd(db, "ALTER TABLE foobar_deliveries ADD COLUMN privacy_mode INTEGER NOT NULL DEFAULT 0", tx); migrate.ExecuteNonQuery(); }
            }
        }
        using var command = db.CreateCommand();
        command.Transaction=tx;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS nodes(id TEXT PRIMARY KEY,parent_id TEXT REFERENCES nodes(id),name TEXT NOT NULL,is_private INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS sources(id TEXT PRIMARY KEY,node_id TEXT NOT NULL REFERENCES nodes(id),name TEXT NOT NULL,root_path TEXT NOT NULL,root_key TEXT NOT NULL,recursive INTEGER NOT NULL,status TEXT NOT NULL,last_scan TEXT,error TEXT,parent_source_id TEXT REFERENCES sources(id) ON DELETE SET NULL DEFERRABLE INITIALLY DEFERRED,allow_recycle INTEGER NOT NULL DEFAULT 0,is_private INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS entries(id INTEGER PRIMARY KEY,source_id TEXT NOT NULL REFERENCES sources(id),name TEXT NOT NULL,full_path TEXT NOT NULL,path_key TEXT NOT NULL,relative_path TEXT NOT NULL,relative_key TEXT NOT NULL,extension TEXT NOT NULL,kind TEXT NOT NULL,size INTEGER NOT NULL,modified TEXT NOT NULL,created TEXT NOT NULL DEFAULT '',title TEXT NOT NULL,artist TEXT NOT NULL,album TEXT NOT NULL,tags TEXT NOT NULL,name_key TEXT NOT NULL,meta_key TEXT NOT NULL,search_text TEXT NOT NULL,category_path TEXT NOT NULL,UNIQUE(source_id,relative_key));
            CREATE INDEX IF NOT EXISTS entries_source ON entries(source_id);
            CREATE INDEX IF NOT EXISTS entries_path ON entries(path_key);
            CREATE INDEX IF NOT EXISTS entries_kind ON entries(kind,extension);
            CREATE INDEX IF NOT EXISTS entries_name_key ON entries(name_key);
            CREATE INDEX IF NOT EXISTS entries_modified ON entries(modified);
            CREATE VIRTUAL TABLE IF NOT EXISTS entry_fts USING fts5(search_text,tokenize='trigram');
            CREATE TABLE IF NOT EXISTS shortgrams(gram TEXT NOT NULL,entry_id INTEGER NOT NULL,PRIMARY KEY(gram,entry_id)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS grams_entry ON shortgrams(entry_id);
            CREATE TABLE IF NOT EXISTS file_tags(path_key TEXT PRIMARY KEY,tags TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS saved_searches(id TEXT PRIMARY KEY,name TEXT NOT NULL,request_json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS video_info(path_key TEXT PRIMARY KEY,size INTEGER NOT NULL,modified TEXT NOT NULL,status TEXT NOT NULL,metadata_json TEXT,duration REAL,width INTEGER,height INTEGER);
            CREATE TABLE IF NOT EXISTS file_state(path_key TEXT PRIMARY KEY,favorite INTEGER NOT NULL DEFAULT 0,watch_state TEXT NOT NULL DEFAULT 'Unmarked',cover_seconds REAL);
            CREATE TABLE IF NOT EXISTS file_identity(path_key TEXT PRIMARY KEY,size INTEGER NOT NULL,modified TEXT NOT NULL,identity TEXT NOT NULL);
            """ + AudioSchema + GroupSchema + AiSchema + FoobarDeliverySchema + PersonSchema + IndexExclusionSchema + $"PRAGMA user_version={DatabaseSchemaVersion};";
        command.ExecuteNonQuery();
        bool hasCreated = false;
        using (var columns = Cmd(db, "PRAGMA table_info(entries)", tx))
        using (var reader = columns.ExecuteReader())
            while (reader.Read()) hasCreated |= reader.GetString(1) == "created";
        if (!hasCreated)
        {
            using var migration = Cmd(db, """
                ALTER TABLE entries ADD COLUMN created TEXT NOT NULL DEFAULT '';
                UPDATE entries SET created=modified WHERE created='';
                """, tx);
            migration.ExecuteNonQuery();
        }
        using (var index = Cmd(db, "CREATE INDEX IF NOT EXISTS entries_created ON entries(created)", tx))
            index.ExecuteNonQuery();
        EnsureBrowseIndexes(db, tx);
        if (oldVersion < 5) BackfillTagTokens(db, tx);
        tx.Commit();
        indexExclusions = ReadIndexExclusions(db);
        if (!AiJobRunner.IsDataRunning(DataDirectory))
            using (var recover = Cmd(db, "UPDATE ai_jobs SET status='Paused' WHERE status='Running'")) recover.ExecuteNonQuery();
        AiJobs = new AiJobRunner(this);
    }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString); db.Open();
        using var c = db.CreateCommand(); c.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=30000;"; c.ExecuteNonQuery();
        return db;
    }
    private static SqliteCommand Cmd(SqliteConnection db, string sql, SqliteTransaction? tx = null, params (string Name, object? Value)[] parameters)
    {
        var c = db.CreateCommand(); c.CommandText = sql; c.Transaction = tx;
        foreach (var p in parameters) c.Parameters.AddWithValue(p.Name, p.Value ?? DBNull.Value);
        return c;
    }
    private static string Key(string path) => path.ToUpperInvariant();
    private string BackupDatabase(SqliteConnection db,string purpose)
    {
        SafePath.EnsureNoReparsePoints(DataDirectory);
        var backupDir=Path.Combine(DataDirectory,"backups");
        try { SafePath.EnsureNoReparsePoints(backupDir); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Directory.CreateDirectory(backupDir);
            SafePath.EnsureNoReparsePoints(backupDir);
        }
        var file=Path.Combine(backupDir,$"library-{purpose}-{DateTime.UtcNow:yyyyMMdd-HHmmss-ffff}-{Guid.NewGuid():N}.db");
        using var backup=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=file,Pooling=false}.ToString());
        backup.Open();db.BackupDatabase(backup);
        using var check=Cmd(backup,"PRAGMA quick_check");
        if(!string.Equals(check.ExecuteScalar() as string,"ok",StringComparison.Ordinal))throw new IOException("数据库备份未通过完整性检查，操作已停止。");
        return file;
    }
    private static string Stamp(DateTime time) => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTime Time(string value) => DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    public IReadOnlyList<LibraryNode> GetNodes()
    {
        using var db = Open();
        return GetNodes(db, null);
    }
    private static IReadOnlyList<LibraryNode> GetNodes(SqliteConnection db, SqliteTransaction? read)
    {
        using var c = Cmd(db, "SELECT id,parent_id,name,is_private FROM nodes ORDER BY name,id", read); using var r = c.ExecuteReader();
        var items = new List<LibraryNode>(); while (r.Read()) items.Add(new(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetBoolean(3))); return items;
    }
    public IReadOnlyList<SourceRoot> GetSources() => GetSources(includeRetainedSubfolders: false);
    public IReadOnlyList<SourceRoot> GetSources(bool includeRetainedSubfolders) =>
        GetSources(includeRetainedSubfolders, sourceId: null);
    internal IReadOnlyList<SourceRoot> GetSourcesForSupervisor() =>
        GetSources(includeRetainedSubfolders: false, sourceId: null, includeCount: false);
    private IReadOnlyList<SourceRoot> GetSources(bool includeRetainedSubfolders, string? sourceId, bool includeCount = true)
    {
        using var db = Open();
        using var read = db.BeginTransaction(deferred: true);
        var (overlap, hasPrivate, _) = includeCount || includeRetainedSubfolders ? InspectSourcePaths(db, read) : default;
        bool maskPrivatePaths = overlap && hasPrivate;
        using var command = Cmd(db, $"""
            SELECT s.id,s.node_id,s.name,s.root_path,s.recursive,s.status,s.last_scan,
                CASE WHEN NOT $includeCount THEN 0
                    WHEN s.is_private=1 OR NOT $maskPrivatePaths
                        OR (NOT EXISTS(SELECT 1 FROM sources WHERE is_private=1) AND NOT EXISTS(SELECT 1 FROM nodes WHERE is_private=1))
                    THEN (SELECT COALESCE(sum(file_count),0) FROM entry_browse_counts WHERE source_id=s.id)
                    ELSE (SELECT count(*) FROM entries e WHERE e.source_id=s.id AND NOT ({PrivatePathSql("e.path_key")}))
                END,s.error,s.parent_source_id,
                CASE WHEN $includeSubfolders AND s.recursive=0 THEN EXISTS(
                    SELECT 1 FROM entries e WHERE e.source_id=s.id AND (s.is_private=1 OR NOT $maskPrivatePaths OR NOT ({PrivatePathSql("e.path_key")})) AND instr(e.relative_key,$separator)>0
                ) ELSE 0 END,s.allow_recycle,s.is_private
            FROM sources s WHERE $sourceId IS NULL OR s.id=$sourceId ORDER BY name,id
            """, read, ("$includeSubfolders", includeRetainedSubfolders), ("$separator", Path.DirectorySeparatorChar.ToString()),
            ("$sourceId", sourceId), ("$includeCount", includeCount), ("$maskPrivatePaths", maskPrivatePaths));
        using var reader = command.ExecuteReader();
        var items = new List<SourceRoot>();
        while (reader.Read())
            items.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4),
                reader.GetString(5), reader.IsDBNull(6) ? null : Time(reader.GetString(6)), reader.GetInt32(7),
                reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9), reader.GetBoolean(11), reader.GetBoolean(12))
            { RetainedSubfolders = reader.GetBoolean(10), IndexExcluded = indexExclusions.Contains(reader.GetString(3)) });
        return items;
    }
    public LibraryNode AddNode(string name, string? parentId = null, bool isPrivate = false)
    {
        name = ValidateName(name);
        string id = Guid.NewGuid().ToString("N");
        using var db = Open();
        using var insert = Cmd(db, """
            INSERT INTO nodes(id,parent_id,name,is_private)
            VALUES($id,$parent,$name,MAX($priv,COALESCE((SELECT is_private FROM nodes WHERE id=$parent),0)))
            RETURNING is_private
            """, null, ("$id", id), ("$parent", parentId), ("$name", name), ("$priv", isPrivate));
        return new(id, parentId, name, Convert.ToBoolean(insert.ExecuteScalar()));
    }
    private static string ValidateName(string name)
    {
        name = name.Trim(); if (name.Length is < 1 or > 120) throw new ArgumentException("名称长度需为 1～120 个字符。"); return name;
    }
    public void RenameNode(string id, string name)
    {
        using var db = Open(); using var tx = db.BeginTransaction();
        using(var c = Cmd(db,"UPDATE nodes SET name=$name WHERE id=$id",tx,("$id",id),("$name",ValidateName(name)))) c.ExecuteNonQuery();
        RebuildSearchTexts(db,tx); tx.Commit();
    }
    private static HashSet<string> Descendants(IReadOnlyList<LibraryNode> nodes, string id)
    {
        var result = new HashSet<string>{id}; bool added;
        do { added=false; foreach(var n in nodes) if(n.ParentId is not null && result.Contains(n.ParentId)) added |= result.Add(n.Id); } while(added);
        return result;
    }
    public void RemoveNode(string id)
    {
        var nodes = GetNodes(); var ids=Descendants(nodes,id);
        using var db = Open(); using var tx = db.BeginTransaction();
        foreach(var s in GetSources().Where(s=>ids.Contains(s.NodeId))) DeleteSource(db,tx,s.Id);
        foreach(var n in nodes.Where(n=>ids.Contains(n.Id)).OrderByDescending(n=>Depth(nodes,n.Id)))
        { using var c=Cmd(db,"DELETE FROM nodes WHERE id=$id",tx,("$id",n.Id)); c.ExecuteNonQuery(); }
        tx.Commit();
    }
    private static int Depth(IReadOnlyList<LibraryNode> nodes,string id)
    {
        int depth=0; var seen=new HashSet<string>(); var n=nodes.FirstOrDefault(n=>n.Id==id);
        while(n?.ParentId is not null && seen.Add(n.Id)){depth++;n=nodes.FirstOrDefault(x=>x.Id==n.ParentId);} return depth;
    }
    public SourceRoot AddSource(string nodeId,string rootPath,string? name=null,bool recursive=false,string? parentSourceId=null)
    {
        if(!Path.IsPathFullyQualified(rootPath)) throw new ArgumentException("来源必须是完整的绝对路径。");
        rootPath=Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var sources=GetSources();
        if(parentSourceId is not null&&!sources.Any(s=>s.Id==parentSourceId&&s.NodeId==nodeId))throw new ArgumentException("来源父级不存在或不属于此分类。");
        var existing=sources.FirstOrDefault(s=>s.NodeId==nodeId && Key(s.RootPath)==Key(rootPath)); if(existing is not null)return existing;
        name=ValidateName(name ?? new DirectoryInfo(rootPath).Name);
        string id=Guid.NewGuid().ToString("N"); using var db=Open(); using var c=Cmd(db,"INSERT INTO sources(id,node_id,name,root_path,root_key,recursive,status,parent_source_id) VALUES($id,$node,$name,$root,$key,$recursive,'NotIndexed',$parent)",null,("$id",id),("$node",nodeId),("$name",name),("$root",rootPath),("$key",Key(rootPath)),("$recursive",recursive),("$parent",parentSourceId)); c.ExecuteNonQuery();
        return new(id,nodeId,name,rootPath,recursive,"NotIndexed",null,0,null,parentSourceId)
        { IndexExcluded = indexExclusions.Contains(rootPath) };
    }
    public SourceRoot SetSourceRecursive(string sourceId,bool recursive)
    {
        var source=GetSources().FirstOrDefault(s=>s.Id==sourceId)??throw new ArgumentException("来源不存在。");
        if(source.Recursive==recursive)return source;
        using var db=Open();BackupDatabase(db,"before-scope-change");
        using var command = Cmd(db, "UPDATE sources SET recursive=$recursive WHERE id=$id", null, ("$recursive", recursive), ("$id", sourceId));
        if (command.ExecuteNonQuery() != 1) throw new ArgumentException("来源不存在。");
        return source with{Recursive=recursive};
    }
    public void RemoveSource(string id)
    {
        var sources=GetSources();var ids=new HashSet<string>{id};bool added;
        do{added=false;foreach(var s in sources)if(s.ParentSourceId is not null&&ids.Contains(s.ParentSourceId))added|=ids.Add(s.Id);}while(added);
        using var db=Open();using var tx=db.BeginTransaction();foreach(var sourceId in ids)DeleteSource(db,tx,sourceId);tx.Commit();
    }
    private static void DeleteSource(SqliteConnection db,SqliteTransaction tx,string id)
    {
        ClearSourceIndex(db,tx,id);
        using var c=Cmd(db,"DELETE FROM sources WHERE id=$id",tx,("$id",id));c.ExecuteNonQuery();
    }
    private static void ClearSourceIndex(SqliteConnection db,SqliteTransaction tx,string id)
    {
        using(var c=Cmd(db,"DELETE FROM entry_fts WHERE rowid IN (SELECT id FROM entries WHERE source_id=$id)",tx,("$id",id)))c.ExecuteNonQuery();
        using(var c=Cmd(db,"DELETE FROM shortgrams WHERE entry_id IN (SELECT id FROM entries WHERE source_id=$id)",tx,("$id",id)))c.ExecuteNonQuery();
        using(var c=Cmd(db,"DELETE FROM entries WHERE source_id=$id",tx,("$id",id)))c.ExecuteNonQuery();
    }
    public async Task<ScanReport> ScanSourceAsync(string sourceId,IProgress<ScanProgress>? progress=null,CancellationToken cancellationToken=default) =>
        (await ScanSourceAsync(sourceId, progress, background: false, fullScan: true, cancellationToken))!;

    internal Task<ScanReport?> ReconcileSourceAsync(string sourceId, CancellationToken cancellationToken, bool fullScan = false) =>
        ScanSourceAsync(sourceId, progress: null, background: true, fullScan, cancellationToken);

    private async Task<ScanReport?> ScanSourceAsync(string sourceId, IProgress<ScanProgress>? progress, bool background, bool fullScan,
        CancellationToken cancellationToken, string? branch = null, bool? restorePrivacyMode = null, long restoreRevision = 0)
    {
        await scanGate.WaitAsync(cancellationToken);
        try
        {
            var (report, filesCommitted) = await Task.Run(
                () => Scan(sourceId, progress, background, fullScan, cancellationToken, branch, restorePrivacyMode, restoreRevision),
                cancellationToken);
            if (report is null || !filesCommitted || restorePrivacyMode.HasValue && restoreRevision != PrivacyRevision) return report;
            var (metadataChanged, metadataCancelled) = await EnrichVideosAsync(sourceId, progress, cancellationToken, branch,
                publicRestoreRevision: restorePrivacyMode == false ? restoreRevision : null);
            return report with { VideoMetadataChanged = metadataChanged, VideoMetadataCancelled = metadataCancelled };
        }
        finally{scanGate.Release();}
    }
    private sealed record Scanned(string Name,string FullPath,string RelativePath,string Extension,string Kind,long Size,DateTime Modified,DateTime Created,string Title,string Artist,string Album,string Identity);
    private (ScanReport? Report, bool FilesCommitted) Scan(string sourceId,IProgress<ScanProgress>? progress,bool background,bool fullScan,
        CancellationToken ct, string? branch, bool? restorePrivacyMode, long restoreRevision)
    {
        var source=GetSources(includeRetainedSubfolders: background, sourceId).SingleOrDefault()??throw new ArgumentException("来源不存在。");
        ct.ThrowIfCancellationRequested();
        var rules = indexExclusions;
        string scanRoot = branch ?? source.RootPath;
        bool scoped = !StringComparer.OrdinalIgnoreCase.Equals(scanRoot, source.RootPath);
        bool publicRestore = restorePrivacyMode == false;
        ScanReport Changed() => new(sourceId, 0, 0, 0, restorePrivacyMode.HasValue ? 0 : source.FileCount, "ScopeChanged", []);
        if (!AtOrBelow(scanRoot, source.RootPath) || scoped && !source.Recursive ||
            restorePrivacyMode is { } mode && (source.IsPrivate != mode || restoreRevision != PrivacyRevision))
            return (Changed(), false);
        var privateRoots = publicRestore ? GetSourcesForSupervisor().Where(item => item.IsPrivate).Select(item => item.RootPath).ToArray() : [];
        bool PrivateRestorePath(string path) => privateRoots.Any(root => AtOrBelow(path, root));
        if (PrivateRestorePath(scanRoot)) return (Changed(), false);
        if (rules.Contains(scanRoot))
            return (background ? null : new(sourceId, 0, 0, 0, source.FileCount, "Excluded", []), false);
        var (from, to) = scoped ? DescendantKeys(Path.GetRelativePath(source.RootPath, scanRoot)) : ("", "");
        var entryRange = scoped ? "AND e.relative_key >= $from AND e.relative_key < $to" : "";
        if (publicRestore) entryRange += $" AND NOT ({PrivatePathSql("e.path_key")})";
        bool RulesChanged() => !ReferenceEquals(rules, indexExclusions) ||
            restorePrivacyMode.HasValue && restoreRevision != PrivacyRevision;
        bool probeOnly = false;
        if (!fullScan && source.Status == "Online" && source.LastScanUtc.HasValue && !source.RetainedSubfolders)
        {
            using var db = Open();
            using var rule = Cmd(db, "SELECT 1 FROM audio_inbox_sources WHERE source_id=$id AND active=1", null, ("$id", sourceId));
            probeOnly = rule.ExecuteScalar() is null;
        }
        try
        {
            SafePath.EnsureNoReparsePoints(scanRoot);
            var attr=File.GetAttributes(scanRoot);
            if(!attr.HasFlag(FileAttributes.Directory))throw new IOException("来源不是文件夹。");
            if(attr.HasFlag(FileAttributes.ReparsePoint))throw new IOException("来源是重解析点，请选择真实目录。");
            if (source.RetainedSubfolders || probeOnly)
            {
                using var entries = Directory.EnumerateFileSystemEntries(scanRoot).GetEnumerator();
                _ = entries.MoveNext();
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {
            return (scoped ? new(sourceId, 0, 0, 0, source.FileCount, "Partial", [ex.Message]) :
                ReportUnavailableRoot(source, ex, background, ct), false);
        }
        // While child entries are retained, reconcile root availability without applying the new index scope.
        if (source.RetainedSubfolders)
            return (source.Status is "Offline" or "Inaccessible" ? UpdateSourceAvailability(source, "Online", null, background, ct) : null, false);
        if (probeOnly) return (null, false);

        var files=new List<Scanned>();var errors=new List<string>();
        var cachedMetadata = new Dictionary<string, (long Size, string Modified, string Created, MusicMetadata Tags, string Identity)>();
        using (var db = Open())
        using (var command = Cmd(db, $"""
            SELECT e.relative_key,e.size,e.modified,e.created,e.title,e.artist,e.album,COALESCE(i.identity,'')
            FROM entries e LEFT JOIN file_identity i ON i.path_key=e.path_key AND i.size=e.size AND i.modified=e.modified
            WHERE e.source_id=$id {entryRange}
            """, null, ("$id", sourceId), ("$from", from), ("$to", to)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                cachedMetadata[reader.GetString(0)] = (reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                    new(reader.GetString(4), reader.GetString(5), reader.GetString(6)), reader.GetString(7));
            }
        }
        var stack=new Stack<string>();stack.Push(scanRoot);
        while(stack.Count>0)
        {
            ct.ThrowIfCancellationRequested();
            if (RulesChanged()) return (Changed(), false);
            string directory=stack.Pop();
            try
            {
                if (directory != scanRoot) SafePath.EnsureNoReparsePoints(directory);
                foreach(var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    if (RulesChanged()) return (Changed(), false);
                    if (rules.Contains(item.FullName) || publicRestore && PrivateRestorePath(item.FullName)) continue;
                    try
                    {
                        if(item.Attributes.HasFlag(FileAttributes.ReparsePoint))continue;
                        if(item is DirectoryInfo){if(source.Recursive)stack.Push(item.FullName);continue;}
                        if(item is not FileInfo f)continue;
                        string relative=Path.GetRelativePath(source.RootPath,f.FullName);string ext=f.Extension.ToLowerInvariant();
                        var modified = f.LastWriteTimeUtc;
                        var size = f.Length;
                        var created = SafePath.ReadCreationTimeUtc(f, modified);
                        var unchanged = cachedMetadata.TryGetValue(Key(relative), out var cached) && cached.Size == size && cached.Modified == Stamp(modified);
                        var tags = unchanged ? cached.Tags : MediaMetadata.Read(f.FullName, ext);
                        var replaced = unchanged && cached.Created.Length > 0 && cached.Created != cached.Modified && cached.Created != Stamp(created);
                        var identity = unchanged && !replaced && cached.Identity.Length > 0 ? cached.Identity : SafePath.FileIdentity(f.FullName);
                        files.Add(new(f.Name,f.FullName,relative,ext,SearchLanguage.KindFor(ext),size,modified,
                            created,tags.Title,tags.Artist,tags.Album,identity));
                        if(files.Count%100==0)progress?.Report(new(sourceId,files.Count,$"正在扫描 {source.Name} · {files.Count:N0} 个文件"));
                    }
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){errors.Add(item.FullName+"："+ex.Message);}
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {
                if (directory == scanRoot && !scoped)
                    return (ReportUnavailableRoot(source, ex, background, ct), false);
                errors.Add(directory+"："+ex.Message);
            }
        }
        ct.ThrowIfCancellationRequested();
        using var conn=Open();using var tx=conn.BeginTransaction();
        if (RulesChanged() || !rules.SameRules(ReadIndexExclusions(conn, tx))) return (Changed(), false);
        using(var current=Cmd(conn,"SELECT recursive,root_path,is_private FROM sources WHERE id=$id",tx,("$id",sourceId)))
        using(var r=current.ExecuteReader())
        {
            if(!r.Read()||r.GetBoolean(0)!=source.Recursive||r.GetString(1)!=source.RootPath)throw new ArgumentException("来源设置已变化，请重新刷新。");
            if (restorePrivacyMode is { } expectedMode && r.GetBoolean(2) != expectedMode) return (Changed(), false);
        }
        var existing = new Dictionary<string, (long Id, long Size, string Modified, string Path, string Identity, string Created)>();
        using (var c = Cmd(conn, $"""
            SELECT e.id,e.relative_key,e.size,e.modified,e.full_path,COALESCE(i.identity,''),e.created
            FROM entries e LEFT JOIN file_identity i ON i.path_key=e.path_key AND i.size=e.size AND i.modified=e.modified
            WHERE e.source_id=$id {entryRange}
            """, tx, ("$id", sourceId), ("$from", from), ("$to", to)))
        using (var r = c.ExecuteReader())
            while (r.Read()) existing[r.GetString(1)] = (r.GetInt64(0), r.GetInt64(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6));
        if (errors.Count == 0 && existing.Count > 0)
        {
            var currentKeys = files.Select(f => Key(f.RelativePath)).ToHashSet();
            var missing = existing.Where(pair => !currentKeys.Contains(pair.Key) && pair.Value.Identity.Length > 0)
                .ToLookup(pair => pair.Value.Identity);
            if (missing.Count > 0)
            foreach (var sameIdentity in files.Where(f => missing.Contains(f.Identity)).GroupBy(f => f.Identity))
            {
                ct.ThrowIfCancellationRequested();
                if (sameIdentity.Count() != 1 || missing[sameIdentity.Key].Count() != 1) continue;
                var file = sameIdentity.Single();
                var previous = missing[sameIdentity.Key].Single().Value;
                var newKey = Key(file.FullPath);
                if (existing.ContainsKey(Key(file.RelativePath)) || HasAssociations(conn, tx, newKey) ||
                    !SafePath.IsMissing(previous.Path)) continue;
                RelinkAssociatedPath(conn, tx, previous.Path, new FileStamp(file.FullPath, file.Size, file.Modified, file.Identity), file.Identity, sourceId);
            }
        }
        var category=CategoryPath(conn,tx,source.NodeId);int added=0,updated=0,removed=0;
        foreach(var f in files)
        {
            ct.ThrowIfCancellationRequested();string relativeKey=Key(f.RelativePath);string modified=Stamp(f.Modified);
            var indexed = existing.Remove(relativeKey, out var old);
            var sameContentStamp = indexed && old.Size == f.Size && old.Modified == modified;
            var sameIdentity = sameContentStamp && old.Identity == f.Identity;
            if (!sameIdentity) WriteFileIdentity(conn, tx, new FileStamp(f.FullPath, f.Size, f.Modified, f.Identity));
            if (sameContentStamp)
            {
                var created = Stamp(f.Created);
                var backfill = old.Created.Length == 0 || old.Created == old.Modified;
                if (old.Created != created)
                {
                    using var updateCreated = Cmd(conn, "UPDATE entries SET created=$created WHERE id=$id", tx,
                        ("$created", created), ("$id", old.Id));
                    updateCreated.ExecuteNonQuery();
                }
                if (!sameIdentity || (old.Created != created && (!background || !backfill))) updated++;
                continue;
            }
            if (indexed)
            {
                updated++;DeleteEntry(conn,tx,old.Id);
            }
            else added++;
            InsertScannedEntry(conn, tx, source, category, f);
        }
        if(errors.Count==0)foreach(var old in existing.Values){ct.ThrowIfCancellationRequested();DeleteEntry(conn,tx,old.Id);removed++;}
        string finalStatus=errors.Count==0?"Online":"Partial";
        if (!scoped)
        {
            using var update = Cmd(conn,"UPDATE sources SET status=$status,last_scan=$scan,error=$error WHERE id=$id",tx,
                ("$status",finalStatus),("$scan",Stamp(DateTime.UtcNow)),("$error",errors.Count==0?null:string.Join('\n',errors.Take(20))),("$id",sourceId));
            update.ExecuteNonQuery();
        }
        ObserveAudioScan(conn,tx,sourceId,files,errors.Count==0,ct,scoped ? scanRoot : null, publicRestore);
        ct.ThrowIfCancellationRequested();tx.Commit();
        int count=GetSources().First(s=>s.Id==sourceId).FileCount;progress?.Report(new(sourceId,count,$"{source.Name} · 已索引 {count:N0} 个文件"));
        return (new(sourceId,added,updated,removed,count,finalStatus,errors.Take(20).ToArray()), true);
    }

    private static void InsertScannedEntry(SqliteConnection db, SqliteTransaction tx, SourceRoot source, string category, Scanned file)
    {
        var key = Key(file.FullPath);
        using var getTags = Cmd(db, "SELECT tags FROM file_tags WHERE path_key=$key", tx, ("$key", key));
        var tags = getTags.ExecuteScalar() as string ?? "";
        var text = SearchText(file.Name, file.RelativePath, source.RootPath, category, source.Name, file.Title, file.Artist, file.Album, tags);
        var nameKey = SearchLanguage.Normalize(file.Name);
        using var insert = Cmd(db, """
            INSERT INTO entries(source_id,name,full_path,path_key,relative_path,relative_key,extension,kind,size,modified,created,title,artist,
                album,tags,name_key,meta_key,search_text,category_path)
            VALUES($source,$name,$path,$key,$rel,$relkey,$ext,$kind,$size,$modified,$created,$title,$artist,$album,$tags,$namekey,$metakey,$text,$category);
            UPDATE entry_browse SET name_order=$nameOrder WHERE entry_id=last_insert_rowid();
            SELECT last_insert_rowid();
            """, tx, ("$source", source.Id), ("$name", file.Name), ("$path", file.FullPath), ("$key", key), ("$rel", file.RelativePath),
            ("$relkey", Key(file.RelativePath)), ("$ext", file.Extension), ("$kind", file.Kind), ("$size", file.Size),
            ("$modified", Stamp(file.Modified)), ("$created", Stamp(file.Created)), ("$title", file.Title), ("$artist", file.Artist), ("$album", file.Album), ("$tags", tags),
            ("$namekey", nameKey), ("$metakey", SearchLanguage.Normalize(file.Title + " " + file.Artist + " " + file.Album + " " + tags)),
            ("$text", text), ("$category", category), ("$nameOrder", NaturalNameComparer.SortKey(nameKey)));
        IndexText(db, tx, Convert.ToInt64(insert.ExecuteScalar()), text);
    }

    private ScanReport? ReportUnavailableRoot(SourceRoot source, Exception error, bool background, CancellationToken ct) =>
        UpdateSourceAvailability(source, error is DirectoryNotFoundException or FileNotFoundException ? "Offline" : "Inaccessible",
            error.Message, background, ct);

    private ScanReport? UpdateSourceAvailability(SourceRoot source, string status, string? error, bool background, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (background && source.Status == status && source.Error == error) return null;
        using var db = Open();
        using var update = Cmd(db, """
            UPDATE sources SET status=$status,error=$error WHERE id=$id AND root_path=$root AND recursive=$recursive
            """, null, ("$status", status), ("$error", error), ("$id", source.Id), ("$root", source.RootPath), ("$recursive", source.Recursive));
        if (update.ExecuteNonQuery() != 1) throw new ArgumentException("来源设置已变化，请重新刷新。");
        return new(source.Id, 0, 0, 0, source.FileCount, status, error == null ? [] : [error]);
    }
    private static void DeleteEntry(SqliteConnection db,SqliteTransaction tx,long id)
    {
        using(var c=Cmd(db,"DELETE FROM entry_fts WHERE rowid=$id",tx,("$id",id)))c.ExecuteNonQuery();
        using(var c=Cmd(db,"DELETE FROM shortgrams WHERE entry_id=$id",tx,("$id",id)))c.ExecuteNonQuery();
        using(var c=Cmd(db,"DELETE FROM entries WHERE id=$id",tx,("$id",id)))c.ExecuteNonQuery();
    }
    private static void IndexText(SqliteConnection db,SqliteTransaction tx,long id,string text)
    {
        using(var c=Cmd(db,"INSERT INTO entry_fts(rowid,search_text) VALUES($id,$text)",tx,("$id",id),("$text",text)))c.ExecuteNonQuery();
        using var insert=Cmd(db,"INSERT INTO shortgrams VALUES($gram,$id)",tx,("$gram",""),("$id",id));
        foreach(var gram in SearchLanguage.ShortGrams(text)){insert.Parameters["$gram"].Value=gram;insert.ExecuteNonQuery();}
    }
    private static string SearchText(params string[] values)=>SearchLanguage.Normalize(string.Join('\n',values));
    private static string CategoryPath(SqliteConnection db,SqliteTransaction? tx,string nodeId)
    {
        var names=new List<string>();var seen=new HashSet<string>();string? id=nodeId;
        while(id is not null&&seen.Add(id))
        {
            using var c=Cmd(db,"SELECT name,parent_id FROM nodes WHERE id=$id",tx,("$id",id));using var r=c.ExecuteReader();if(!r.Read())break;
            names.Add(r.GetString(0));id=r.IsDBNull(1)?null:r.GetString(1);
        }
        names.Reverse();return string.Join(" / ",names);
    }
    private static void RebuildSearchTexts(SqliteConnection db,SqliteTransaction tx,string? pathKey=null)
    {
        var rows=new List<(long Id,string Name,string Relative,string Root,string Node,string Source,string Title,string Artist,string Album,string Tags)>();
        using(var c=Cmd(db,"SELECT e.id,e.name,e.relative_path,s.root_path,s.node_id,s.name,e.title,e.artist,e.album,e.tags FROM entries e JOIN sources s ON s.id=e.source_id" +
            (pathKey is null ? "" : " WHERE e.path_key=$key"),tx,("$key",pathKey)))
        using(var r=c.ExecuteReader())while(r.Read())rows.Add((r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6),r.GetString(7),r.GetString(8),r.GetString(9)));
        foreach(var row in rows)
        {
            string category=CategoryPath(db,tx,row.Node);
            string text=SearchText(row.Name,row.Relative,row.Root,category,row.Source,row.Title,row.Artist,row.Album,row.Tags);
            string meta=SearchLanguage.Normalize(row.Title+" "+row.Artist+" "+row.Album+" "+row.Tags);
            using(var c=Cmd(db,"UPDATE entries SET search_text=$text,category_path=$cat,meta_key=$meta WHERE id=$id",tx,("$text",text),("$cat",category),("$meta",meta),("$id",row.Id)))c.ExecuteNonQuery();
            using(var c=Cmd(db,"DELETE FROM entry_fts WHERE rowid=$id; DELETE FROM shortgrams WHERE entry_id=$id",tx,("$id",row.Id)))c.ExecuteNonQuery();IndexText(db,tx,row.Id,text);
        }
    }
    public SearchPage Search(SearchRequest request, CancellationToken cancellationToken = default) =>
        Search(request, false, false, 500, cancellationToken);

    public SearchPage SearchPrefix(SearchRequest request, int length, CancellationToken cancellationToken = default) =>
        Search(request with { Offset = 0, Limit = length }, false, false, Math.Max(1, length), cancellationToken);

    public IReadOnlyList<FileItem> GetAllResults(SearchRequest request, bool mediaOnly = false, CancellationToken cancellationToken = default) =>
        Search(request, true, mediaOnly, 500, cancellationToken).Items;

    private SearchPage Search(SearchRequest request, bool allResults, bool mediaOnly, int maxLimit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.UnavailableScope) return new([], 0);
        using var db = Open();
        // A 5,000-row prefix can touch thousands of index and payload pages in name order.
        using (var cache = Cmd(db, "PRAGMA cache_size=-32768")) cache.ExecuteNonQuery();
        using var read = db.BeginTransaction(deferred: true);
        var terms = SearchLanguage.Parse(request.Query);
        var (overlap, hasPrivate, hasPublic) = InspectSourcePaths(db, read);
        if (request.PrivacyMode ? !hasPrivate : !hasPublic) return new([], 0);
        bool filterPrivacy = hasPrivate && hasPublic;
        bool deduplicate = request.SourceId == null && overlap;
        var parameters = new List<(string Name, object? Value)>();
        var where = new List<string>();
        if (filterPrivacy)
        {
            where.Add("s.is_private=$priv");
            parameters.Add(("$priv", request.PrivacyMode));
        }
        if (request.HideDotfiles && request.HideDiscStructure) where.Add("b.browse_flags=0");
        else if (request.HideDotfiles) where.Add("b.browse_flags IN (0,2)");
        else if (request.HideDiscStructure) where.Add("b.browse_flags IN (0,1)");
        if(request.NodeId is not null)
        {
            var ids=Descendants(GetNodes(db,read),request.NodeId).ToArray();var placeholders=new List<string>();
            for(int i=0;i<ids.Length;i++){string p="$node"+i;placeholders.Add(p);parameters.Add((p,ids[i]));}where.Add("s.node_id IN ("+string.Join(',',placeholders)+")");
        }
        if(request.SourceId is not null){where.Add("b.source_id=$source");parameters.Add(("$source",request.SourceId));}
        if(request.OnlineOnly)where.Add("s.status='Online'");
        int browseConditionCount = where.Count;
        // Indexed paths are stored under their source roots. Disjoint roots cannot alias a private entry.
        if (filterPrivacy && overlap && !request.PrivacyMode) where.Add($"NOT ({PrivatePathSql("e.path_key")})");
        var currentLayer = request.SourceId != null && !request.IncludeSubfolders;
        if (currentLayer) parameters.Add(("$separator", Path.DirectorySeparatorChar.ToString()));
        if(!string.IsNullOrWhiteSpace(request.FolderRelativePath))
        {
            string folder=Key(request.FolderRelativePath.Replace(Path.AltDirectorySeparatorChar,Path.DirectorySeparatorChar)
                .TrimEnd(Path.DirectorySeparatorChar))+Path.DirectorySeparatorChar;
            where.Add("e.relative_key >= $folder AND e.relative_key < $folderEnd");
            parameters.Add(("$folder",folder));
            parameters.Add(("$folderEnd",folder[..^1] + (char)(Path.DirectorySeparatorChar + 1)));
            if (currentLayer) where.Add("instr(substr(e.relative_key, length($folder) + 1), $separator) = 0");
        }
        else if (currentLayer) where.Add("instr(e.relative_key, $separator) = 0");
        if(!string.IsNullOrWhiteSpace(request.Kind)){where.Add("e.kind=$kind");parameters.Add(("$kind",request.Kind));}
        if(mediaOnly)where.Add("e.kind IN ('audio','video')");
        if(!string.IsNullOrWhiteSpace(request.Extension))
        {
            var exts=request.Extension.Split(new[]{',',';',' '},StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);var ps=new List<string>();
            for(int i=0;i<exts.Length;i++){string p="$ext"+i;ps.Add(p);parameters.Add((p,"."+exts[i].TrimStart('.').ToLowerInvariant()));}if(ps.Count>0)where.Add("e.extension IN ("+string.Join(',',ps)+")");
        }
        if(request.GroupId is not null)
        {
            where.Add("EXISTS(SELECT 1 FROM group_members gm WHERE gm.group_id=$group AND gm.path_key=e.path_key)");
            parameters.Add(("$group",request.GroupId));
        }
        var requiredTags = FilterTags(request.TagFilter);
        for (int i = 0; i < requiredTags.Count; i++)
        {
            string parameter = "$tag" + i;
            where.Add($"e.path_key IN (SELECT path_key FROM file_tag_tokens WHERE tag_key={parameter})");
            parameters.Add((parameter, requiredTags[i]));
        }
        if(request.UntaggedOnly)where.Add("NOT EXISTS(SELECT 1 FROM file_tag_tokens ft WHERE ft.path_key=e.path_key)");
        if(request.FavoritesOnly)where.Add("COALESCE(st.favorite,0)=1");
        if(request.WatchState is not null){where.Add("COALESCE(st.watch_state,'Unmarked')=$watch");parameters.Add(("$watch",request.WatchState));}
        if(request.UnknownVideo)where.Add("e.kind='video' AND (v.status IS NULL OR v.status<>'Ready' OR v.duration IS NULL OR v.height IS NULL)");
        void VideoBound(string column,string parameter,object? value,string comparison)
        {if(value is not null){where.Add($"v.{column}{comparison}{parameter}");parameters.Add((parameter,value));}}
        VideoBound("duration","$minDuration",request.MinDuration,">=");VideoBound("duration","$maxDuration",request.MaxDuration,"<");
        VideoBound("height","$minHeight",request.MinHeight,">=");VideoBound("height","$maxHeight",request.MaxHeight,"<");
        var positive=terms.Where(t=>!t.Excluded).ToArray();var longTerms=positive.Where(t=>SearchLanguage.RuneLength(t.Text)>=3).ToArray();
        if(longTerms.Length>0){where.Add("e.id IN (SELECT rowid FROM entry_fts WHERE entry_fts MATCH $fts)");parameters.Add(("$fts",string.Join(" AND ",longTerms.Select(t=>"\""+t.Text.Replace("\"","\"\"")+"\""))));}
        var nameChecks=new List<string>();var metaChecks=new List<string>();
        for(int i=0;i<terms.Count;i++)
        {
            var t=terms[i];string p="$term"+i;parameters.Add((p,t.Text));where.Add($"instr(e.search_text,{p})"+(t.Excluded?"=0":">0"));
            if(!t.Excluded)
            {
                nameChecks.Add($"instr(e.name_key,{p})>0");metaChecks.Add($"instr(e.meta_key,{p})>0");
                if(SearchLanguage.RuneLength(t.Text)<3)where.Add($"e.id IN (SELECT entry_id FROM shortgrams WHERE gram={p})");
            }
        }
        parameters.Add(("$exact",positive.Length==1?positive[0].Text:""));
        string rank=positive.Length==0?"0":$"CASE WHEN e.name_key=$exact THEN 0 WHEN {string.Join(" AND ",nameChecks)} THEN 1 WHEN {string.Join(" AND ",metaChecks)} THEN 2 ELSE 3 END";
        const string video = "LEFT JOIN video_info v ON v.path_key=e.path_key AND v.size=e.size AND v.modified=e.modified";
        const string state = "LEFT JOIN file_state st ON st.path_key=e.path_key";
        var filterVideo = request.UnknownVideo || request.MinDuration.HasValue || request.MaxDuration.HasValue ||
            request.MinHeight.HasValue || request.MaxHeight.HasValue;
        var filterState = request.FavoritesOnly || request.WatchState != null;
        var conditions = where.Count == 0 ? "" : $"WHERE {string.Join(" AND ", where)}";

        const string createdColumn = "COALESCE(NULLIF(e.created,''),e.modified)";
        string direction = (request.SortDescending ?? request.Sort is "modified" or "created" or "size") ? "DESC" : "ASC";
        var needsRelevance = positive.Length > 0 && request.Sort is not ("name" or "modified" or "created" or "size" or "kind" or "location");
        // A concurrently running older build can still add rows without a sort key.
        bool useNameKey = false;
        if (request.Sort != "location")
        {
            using var missing = Cmd(db, "SELECT 1 FROM entry_browse WHERE name_order IS NULL LIMIT 1", read);
            useNameKey = missing.ExecuteScalar() is null;
        }
        string nameColumn = useNameKey ? "b.name_order" : "e.name_key";
        bool entryFilter = deduplicate || where.Count != browseConditionCount;
        bool entrySort = !useNameKey || needsRelevance || request.Sort is "modified" or "created" or "size" or "kind" or "location";
        var sources = filterPrivacy || request.NodeId != null || request.OnlineOnly || request.Sort == "location"
            ? "JOIN sources s ON s.id=b.source_id" : "";
        var entryJoin = entryFilter || entrySort ? "JOIN entries e ON e.id=b.entry_id" : "";
        var filtered = $"FROM entry_browse b {entryJoin} {sources} {(filterVideo ? video : "")} {(filterState ? state : "")} {conditions}";
        var sortColumns = request.Sort switch
        {
            "modified" => $"e.modified,{nameColumn}",
            "created" => $"{createdColumn} AS created,{nameColumn}",
            "size" => $"e.size,{nameColumn}",
            "kind" => $"e.kind,{nameColumn}",
            "location" => "s.name AS source_name,e.relative_key",
            _ when needsRelevance => $"{rank} AS relevance,{nameColumn}",
            _ => nameColumn
        };
        string Order(string alias)
        {
            var natural = useNameKey ? $"{alias}name_order" : $"{alias}name_key COLLATE natural_name";
            return request.Sort switch
            {
                "modified" => $"{alias}modified {direction},{natural},{alias}id",
                "created" => $"{alias}created {direction},{natural},{alias}id",
                "size" => $"{alias}size {direction},{natural},{alias}id",
                "kind" => $"{alias}kind {direction},{natural},{alias}id",
                "location" => $"{alias}source_name COLLATE natural_name {direction},{alias}relative_key COLLATE natural_name {direction},{alias}id",
                _ when needsRelevance => $"{alias}relevance,{natural},{alias}id",
                _ => $"{natural} {direction},{alias}id"
            };
        }
        // For a source, a relative key identifies one file. Across sources, choose the best matching
        // representative before pagination. SQLite's single min() also selects its row's sort keys.
        var candidates = (deduplicate, positive.Length > 0) switch
        {
            (false, _) => $"WITH matching AS (SELECT b.entry_id AS id,{sortColumns} {filtered})",
            (true, false) => $"WITH matching AS (SELECT min(e.id) AS id,{sortColumns} {filtered} GROUP BY e.path_key)",
            _ => $"WITH ranked AS (SELECT e.id,{sortColumns},ROW_NUMBER() OVER(PARTITION BY e.path_key ORDER BY {rank},e.id) AS duplicate {filtered}), " +
                "matching AS (SELECT * FROM ranked WHERE duplicate=1)"
        };
        var limit = Math.Clamp(request.Limit, 1, maxLimit);
        var offset = Math.Max(0, request.Offset);
        var page = allResults ? "SELECT * FROM matching"
            : $"SELECT * FROM matching ORDER BY {Order("")} LIMIT $limit OFFSET $offset";

        if (!useNameKey) db.CreateCollation("natural_name", NaturalNameComparer.Compare);
        var handle = db.Handle!;
        if (cancellationToken.CanBeCanceled)
            raw.sqlite3_progress_handler(handle, 2048, static state => ((CancellationToken)state).IsCancellationRequested ? 1 : 0, cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = new List<FileItem>();
            var projection = $"""
                e.id,e.name,e.full_path,e.relative_path,e.extension,e.kind,e.size,e.modified,e.source_id,s.name,
                    s.node_id,e.category_path,s.status,e.title,e.artist,e.album,e.tags,v.metadata_json,v.status,
                    COALESCE(st.favorite,0),COALESCE(st.watch_state,'Unmarked'),st.cover_seconds,COALESCE(i.identity,''),
                    {createdColumn},v.duration,v.height,v.width
                """;
            const string identity = "LEFT JOIN file_identity i ON i.path_key=e.path_key AND i.size=e.size AND i.modified=e.modified";
            bool directPrefix = !allResults && !entryFilter && !entrySort && request.HideDotfiles && request.HideDiscStructure;
            var sql = directPrefix ? $"""
                SELECT {projection}
                FROM entry_browse b CROSS JOIN entries e ON e.id=b.entry_id
                JOIN sources s ON s.id=b.source_id {video} {state} {identity}
                {conditions} ORDER BY b.name_order {direction}, b.entry_id LIMIT $limit OFFSET $offset
                """ : $"""
                {candidates}, page AS {(allResults ? "" : "MATERIALIZED ")}({page})
                SELECT {projection}
                FROM page p JOIN entries e ON e.id=p.id JOIN sources s ON s.id=e.source_id {video} {state}
                {identity} ORDER BY {Order("p.")}
                """;
            using (var query = Cmd(db, sql, read, parameters.ToArray()))
            {
                if (!allResults)
                {
                    query.Parameters.AddWithValue("$limit", limit);
                    query.Parameters.AddWithValue("$offset", offset);
                }
                using var reader = query.ExecuteReader();
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    result.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                        reader.GetString(4), reader.GetString(5), reader.GetInt64(6), Time(reader.GetString(7)),
                        reader.GetString(8), reader.GetString(9), reader.GetString(10), reader.GetString(11),
                        reader.GetString(12), reader.GetString(13), reader.GetString(14), reader.GetString(15),
                        reader.GetString(16), reader.IsDBNull(17) ? null : VideoMetadata.ReadStored(reader.GetString(17),
                             reader.IsDBNull(24) ? null : reader.GetDouble(24), reader.IsDBNull(25) ? null : reader.GetInt32(25),
                             reader.IsDBNull(26) ? null : reader.GetInt32(26)),
                        reader.IsDBNull(18) ? "Pending" : reader.GetString(18), reader.GetBoolean(19), reader.GetString(20),
                        reader.IsDBNull(21) ? null : reader.GetDouble(21), reader.GetString(22))
                    { IsPrivate = request.PrivacyMode, CreatedUtc = Time(reader.GetString(23)) });
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (allResults) return new(result, result.Count);
            if (result.Count < limit && (offset == 0 || result.Count > 0))
                return new(result, offset + result.Count);

            var countSql = entryFilter
                ? $"SELECT count({(deduplicate ? "DISTINCT e.path_key" : "*")}) {filtered}"
                : $"SELECT COALESCE(sum(b.file_count),0) FROM entry_browse_counts b {sources} {conditions}";
            using var count = Cmd(db, countSql, read, parameters.ToArray());
            var total = Convert.ToInt32(count.ExecuteScalar());
            cancellationToken.ThrowIfCancellationRequested();
            return new(result, total);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        finally
        {
            if (cancellationToken.CanBeCanceled) raw.sqlite3_progress_handler(handle, 0, null, null);
        }
    }
    public void SetTags(string fullPath,string tags)
    {
        if(tags.Length>1000)throw new ArgumentException("标签最多 1000 个字符。");string key=Key(Path.GetFullPath(fullPath));using var db=Open();using var tx=db.BeginTransaction();
        WriteTags(db,tx,key,tags.Trim());
        tx.Commit();
    }
    public IReadOnlyList<SavedSearch> GetSavedSearches()
    {
        using var db=Open();using var c=Cmd(db,"SELECT id,name,request_json FROM saved_searches ORDER BY name");using var r=c.ExecuteReader();var list=new List<SavedSearch>();while(r.Read())list.Add(new(r.GetString(0),r.GetString(1),JsonSerializer.Deserialize<SearchRequest>(r.GetString(2))!));return list;
    }
    public SavedSearch SaveSearch(string name,SearchRequest request)
    {
        if (request.UnavailableScope) throw new ArgumentException("当前范围已不可用，不能保存为智能列表。");
        if (request.FolderRelativePath is not null && request.SourceId is null)
            throw new ArgumentException("保存子目录时需指定来源。");
        SearchLanguage.Parse(request.Query);FilterTags(request.TagFilter);name=ValidateName(name);
        var item=new SavedSearch(Guid.NewGuid().ToString("N"),name,request with{Offset=0});using var db=Open();
        if (request.NodeId is not null)
        {
            using var node = Cmd(db, "SELECT 1 FROM nodes WHERE id=$node", null, ("$node", request.NodeId));
            if (node.ExecuteScalar() is null) throw new ArgumentException("分类不存在，不能保存该范围。");
        }
        if (request.SourceId is not null)
        {
            using var source = Cmd(db, "SELECT 1 FROM sources WHERE id=$source", null, ("$source", request.SourceId));
            if (source.ExecuteScalar() is null) throw new ArgumentException("来源不存在，不能保存该范围。");
        }
        if(request.GroupId is not null)
        {
            using var group=Cmd(db,"SELECT 1 FROM file_groups WHERE id=$group",null,("$group",request.GroupId));
            if(group.ExecuteScalar() is null)throw new ArgumentException("分组不存在，不能保存该范围。");
        }
        using var c=Cmd(db,"INSERT INTO saved_searches VALUES($id,$name,$json)",null,("$id",item.Id),("$name",item.Name),("$json",JsonSerializer.Serialize(item.Request)));c.ExecuteNonQuery();return item;
    }
    public void RemoveSavedSearch(string id){using var db=Open();using var c=Cmd(db,"DELETE FROM saved_searches WHERE id=$id",null,("$id",id));c.ExecuteNonQuery();}
    public void ExportConfig(string path, bool includePrivate = false)
    {
        var revision = PrivacyRevision;
        var nodes = GetNodes();
        var searches = GetSavedSearches();
        var groups = GetAllFileGroups();
        LibraryConfig config;
        if (includePrivate)
        {
            config = new(3, nodes, GetSources(), searches, groups, GetGroupMemberships());
        }
        else
        {
            var visibleNodes = nodes.Where(node => !node.IsPrivate).Select(node => node.Id).ToHashSet();
            nodes = nodes.Where(node => visibleNodes.Contains(node.Id))
                .Select(node => node.ParentId is { } parent && !visibleNodes.Contains(parent) ? node with { ParentId = null } : node)
                .ToArray();
            var sources = GetVisibleSources().Where(source => !source.RetainedSubfolders && visibleNodes.Contains(source.NodeId)).ToArray();
            var sourceById = sources.ToDictionary(source => source.Id);
            var privateRoots = GetSources(includeRetainedSubfolders: true).Where(source => source.IsPrivate)
                .Select(source => Key(Path.TrimEndingDirectorySeparator(source.RootPath))).ToArray();
            bool IsPrivateLocation(string fullPath)
            {
                string key = Key(Path.TrimEndingDirectorySeparator(fullPath));
                return privateRoots.Any(root => key == root || key.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) +
                    Path.DirectorySeparatorChar, StringComparison.Ordinal));
            }

            var memberships = ReadGroupMemberships(includePrivate: false);
            groups = groups.Where(group => !group.IsPrivate).Select(group =>
                group with { FileCount = 0 }).ToArray();
            var visibleGroups = groups.Select(group => group.Id).ToHashSet();
            bool CanExportSearch(SearchRequest request)
            {
                if (request.PrivacyMode || request.NodeId is { } node && !visibleNodes.Contains(node) ||
                    request.GroupId is { } group && !visibleGroups.Contains(group)) return false;
                if (request.SourceId is not { } sourceId) return true;
                if (!sourceById.TryGetValue(sourceId, out var source)) return false;
                return request.FolderRelativePath is not { } folder ||
                    !IsPrivateLocation(Path.GetFullPath(Path.Combine(source.RootPath, folder)));
            }

            config = new(3, nodes, sources.Select(source => source.ParentSourceId is { } parent && !sourceById.ContainsKey(parent)
                ? source with { ParentSourceId = null } : source).ToArray(),
                searches.Where(search => CanExportSearch(search.Request)).ToArray(),
                groups, memberships.Where(member => visibleGroups.Contains(member.GroupId)).ToArray());
        }

        if (revision != PrivacyRevision) throw new InvalidOperationException("隐私来源已变化，请重新导出。");
        File.WriteAllText(path, JsonSerializer.Serialize(config, JsonOptions));
    }
    public void ImportConfig(string path)
    {
        var info=new FileInfo(path);if(info.Length>64*1024*1024)throw new ArgumentException("配置文件过大（最多 64 MiB）。");
        var config=JsonSerializer.Deserialize<LibraryConfig>(File.ReadAllText(path))??throw new ArgumentException("配置内容为空。");
        if(config.SchemaVersion is not (1 or 2 or 3)||config.Nodes is null||config.Sources is null||config.SavedSearches is null)throw new ArgumentException("不支持此配置版本。");
        if(config.Nodes.Count>10000||config.Sources.Count>10000||config.SavedSearches.Count>10000)throw new ArgumentException("配置条目过多。");
        var ids=config.Nodes.Select(n=>n.Id).ToHashSet();if(ids.Count!=config.Nodes.Count)throw new ArgumentException("分类标识重复。");
        foreach(var n in config.Nodes)
        {
            ValidateName(n.Name);if(string.IsNullOrWhiteSpace(n.Id)||n.ParentId is not null&&!ids.Contains(n.ParentId))throw new ArgumentException("分类父级不存在。");
            var seen=new HashSet<string>();var cursor=n;while(cursor.ParentId is not null){if(!seen.Add(cursor.Id))throw new ArgumentException("分类中存在循环。");cursor=config.Nodes.First(x=>x.Id==cursor.ParentId);}
        }
        if(config.Sources.Select(s=>s.Id).Distinct().Count()!=config.Sources.Count)throw new ArgumentException("来源标识重复。");
        foreach(var s in config.Sources){ValidateName(s.Name);if(!ids.Contains(s.NodeId)||!Path.IsPathFullyQualified(s.RootPath)||string.IsNullOrWhiteSpace(s.Id))throw new ArgumentException("来源配置不完整。");}
        var mergedSources=GetSources().Where(s=>!config.Sources.Any(x=>x.Id==s.Id)).Concat(config.Sources).ToDictionary(s=>s.Id);
        foreach(var s in mergedSources.Values)
        {
            var seen=new HashSet<string>{s.Id};var cursor=s;
            while(cursor.ParentSourceId is not null)
            {
                if(!mergedSources.TryGetValue(cursor.ParentSourceId,out var parent)||parent.NodeId!=cursor.NodeId)throw new ArgumentException("来源父级不存在或分类不一致。");
                if(!seen.Add(parent.Id))throw new ArgumentException("来源中存在循环。");cursor=parent;
            }
        }
        foreach(var s in config.SavedSearches)
        {
            ValidateName(s.Name);
            if(s.Request is null)throw new ArgumentException("智能列表条件缺失。");
            SearchLanguage.Parse(s.Request.Query);FilterTags(s.Request.TagFilter);
        }
        var groups = config.FileGroups ?? Array.Empty<FileGroup>();
        var memberships = config.GroupMemberships ?? Array.Empty<GroupMembership>();
        if(groups.Any(group=>group is null)||memberships.Any(member=>member is null))throw new ArgumentException("分组配置包含空条目。");
        if(config.SchemaVersion<3&&(groups.Count!=0||memberships.Count!=0))throw new ArgumentException("分组需要版本 3 配置。");
        if(groups.Count>10000||memberships.Count>100000)throw new ArgumentException("分组配置条目过多。");
        var groupIds = groups.Select(g=>g.Id).ToHashSet(StringComparer.Ordinal);
        if(groupIds.Count!=groups.Count||groups.Any(g=>string.IsNullOrWhiteSpace(g.Id)))throw new ArgumentException("分组标识缺失或重复。");
        var mergedGroups = GetAllFileGroups().Where(g=>!groupIds.Contains(g.Id)).Concat(groups).ToArray();
        if(mergedGroups.Select(g=>SearchLanguage.Normalize(ValidateName(g.Name))).Distinct(StringComparer.Ordinal).Count()!=mergedGroups.Length)
            throw new ArgumentException("存在同名分组。");
        var availableGroupIds = mergedGroups.Select(g=>g.Id).ToHashSet(StringComparer.Ordinal);
        foreach(var member in memberships)
            if(!availableGroupIds.Contains(member.GroupId)||!Path.IsPathFullyQualified(member.FullPath))throw new ArgumentException("分组成员配置不完整。");
        using var db=Open();BackupDatabase(db,"before-import");
        using var tx=db.BeginTransaction();
        // Free the incoming unique keys inside the transaction so valid name swaps import atomically.
        string temporaryPrefix = "import-" + Guid.NewGuid().ToString("N") + ":";
        foreach(var group in groups)
        {
            using var temporary=Cmd(db,"UPDATE file_groups SET name_key=$key WHERE id=$id",tx,("$id",group.Id),("$key",temporaryPrefix+group.Id));
            temporary.ExecuteNonQuery();
        }
        foreach(var group in groups)
        {
            string groupName=ValidateName(group.Name);
            using var write=Cmd(db,"INSERT INTO file_groups(id,name,name_key,is_private) VALUES($id,$name,$key,$priv) ON CONFLICT(id) DO UPDATE SET name=excluded.name,name_key=excluded.name_key,is_private=MAX(file_groups.is_private,excluded.is_private)",tx,
                ("$id",group.Id),("$name",groupName),("$key",SearchLanguage.Normalize(groupName)),("$priv",group.IsPrivate));
            write.ExecuteNonQuery();
        }
        foreach(var member in memberships)
        {
            string fullPath=Path.GetFullPath(member.FullPath);
            using var write=Cmd(db,"INSERT OR IGNORE INTO group_members VALUES($group,$key,$path)",tx,
                ("$group",member.GroupId),("$key",Key(fullPath)),("$path",fullPath));
            write.ExecuteNonQuery();
        }
        foreach (var n in config.Nodes.OrderBy(n => Depth(config.Nodes, n.Id)))
        {
            using var upsert = Cmd(db, """
                INSERT INTO nodes(id,parent_id,name,is_private)
                VALUES($id,$parent,$name,MAX($priv,COALESCE((SELECT is_private FROM nodes WHERE id=$parent),0)))
                ON CONFLICT(id) DO UPDATE SET parent_id=excluded.parent_id,name=excluded.name,
                    is_private=MAX(nodes.is_private,excluded.is_private)
                """, tx, ("$id", n.Id), ("$parent", n.ParentId), ("$name", n.Name), ("$priv", n.IsPrivate));
            upsert.ExecuteNonQuery();
        }
        bool privacyChanged = false;
        foreach(var s in config.Sources)
        {
            string? old = null;
            bool wasPrivate = false;
            using (var find = Cmd(db, "SELECT root_key,is_private FROM sources WHERE id=$id", tx, ("$id", s.Id)))
            using (var reader = find.ExecuteReader())
            {
                if (reader.Read())
                {
                    old = reader.GetString(0);
                    wasPrivate = reader.GetBoolean(1);
                }
            }
            privacyChanged |= s.IsPrivate && !wasPrivate;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(s.RootPath));
            if (old is not null && old != Key(root))
            {
                ClearSourceIndex(db,tx,s.Id);
                using var rebind=Cmd(db,"UPDATE sources SET root_path=$root,root_key=$key,status='NotIndexed',last_scan=NULL,error=NULL,allow_recycle=0 WHERE id=$id",tx,("$root",root),("$key",Key(root)),("$id",s.Id));rebind.ExecuteNonQuery();
            }
            using var c=Cmd(db,"INSERT INTO sources(id,node_id,name,root_path,root_key,recursive,status,parent_source_id,is_private) VALUES($id,$node,$name,$root,$key,$recursive,'NotIndexed',$parent,$priv) ON CONFLICT(id) DO UPDATE SET node_id=excluded.node_id,name=excluded.name,recursive=excluded.recursive,parent_source_id=excluded.parent_source_id,is_private=MAX(sources.is_private,excluded.is_private)",tx,("$id",s.Id),("$node",s.NodeId),("$name",s.Name),("$root",Path.TrimEndingDirectorySeparator(Path.GetFullPath(s.RootPath))),("$key",Key(Path.TrimEndingDirectorySeparator(Path.GetFullPath(s.RootPath)))),("$recursive",s.Recursive),("$parent",s.ParentSourceId),("$priv",s.IsPrivate));c.ExecuteNonQuery();
        }
        foreach(var s in config.SavedSearches){using var c=Cmd(db,"INSERT INTO saved_searches VALUES($id,$name,$request) ON CONFLICT(id) DO UPDATE SET name=excluded.name,request_json=excluded.request_json",tx,("$id",s.Id),("$name",s.Name),("$request",JsonSerializer.Serialize(s.Request with{Offset=0})));c.ExecuteNonQuery();}
        RebuildSearchTexts(db,tx);tx.Commit();
        if (privacyChanged)
        {
            AiJobs.Pause();
            Interlocked.Increment(ref privacyRevision);
            PrivacyChanged?.Invoke();
        }
    }
    public void Dispose(){AiJobs.Dispose();if(ownsVideoTools&&(VideoTools is IDisposable disposable))disposable.Dispose();SqliteConnection.ClearAllPools();scanGate.Dispose();}
}
