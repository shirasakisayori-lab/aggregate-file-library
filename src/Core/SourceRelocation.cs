using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    private sealed record RelocationRow(long Id,string SourceId,string Path,string Relative,long Size,DateTime Modified,string Identity);
    private static string NormalizeRoot(string path)
    {
        if(!Path.IsPathFullyQualified(path))throw new ArgumentException("请选择完整的来源目录。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
    private static bool Within(string root,string path)
    {
        string relative=Path.GetRelativePath(root,path);
        return !Path.IsPathFullyQualified(relative)&&relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal);
    }
    private List<RelocationRow> RelocationRows(SqliteConnection db,SqliteTransaction? tx,IReadOnlyList<RelocationMapping> maps)
    {
        var result=new List<RelocationRow>();
        foreach(var map in maps)
        {
            using var c=Cmd(db,"SELECT e.id,e.full_path,e.relative_path,e.size,e.modified,COALESCE(i.identity,'') FROM entries e LEFT JOIN file_identity i ON i.path_key=e.path_key AND i.size=e.size AND i.modified=e.modified WHERE e.source_id=$source ORDER BY e.id",tx,("$source",map.SourceId));
            using var r=c.ExecuteReader();while(r.Read())result.Add(new(r.GetInt64(0),map.SourceId,r.GetString(1),r.GetString(2),r.GetInt64(3),Time(r.GetString(4)),r.GetString(5)));
        }
        return result;
    }
    private string RelocationSnapshot(SqliteConnection db,SqliteTransaction? tx,IReadOnlyList<RelocationMapping> maps)
    {
        var rows=new List<string>();
        foreach(var map in maps.OrderBy(m=>m.SourceId,StringComparer.Ordinal))
        {
            using(var c=Cmd(db,"SELECT * FROM sources WHERE id=$id",tx,("$id",map.SourceId)))
            using(var r=c.ExecuteReader())while(r.Read())rows.Add(JsonSerializer.Serialize(Enumerable.Range(0,r.FieldCount).Select(i=>r.IsDBNull(i)?null:r.GetValue(i)).ToArray()));
            using(var c=Cmd(db,"SELECT group_id,path_key FROM group_members WHERE path_key IN (SELECT path_key FROM entries WHERE source_id=$id) ORDER BY group_id,path_key",tx,("$id",map.SourceId)))
            using(var r=c.ExecuteReader())while(r.Read())rows.Add(JsonSerializer.Serialize(new[]{r.GetString(0),r.GetString(1)}));
            using(var c=Cmd(db,"SELECT e.*,t.tags AS local_tags,st.favorite,st.watch_state,st.cover_seconds,i.identity,v.metadata_json FROM entries e LEFT JOIN file_tags t ON t.path_key=e.path_key LEFT JOIN file_state st ON st.path_key=e.path_key LEFT JOIN file_identity i ON i.path_key=e.path_key LEFT JOIN video_info v ON v.path_key=e.path_key WHERE e.source_id=$id ORDER BY e.id",tx,("$id",map.SourceId)))
            using(var r=c.ExecuteReader())while(r.Read())rows.Add(JsonSerializer.Serialize(Enumerable.Range(0,r.FieldCount).Select(i=>r.IsDBNull(i)?null:r.GetValue(i)).ToArray()));
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',rows))));
    }
    private static async Task<string> HashFileAsync(string path,CancellationToken ct)
    {
        SafePath.EnsureNoReparsePoints(path);
        await using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,128*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(file,ct));
    }
    private void CheckRelocationTargets(SqliteConnection db,SqliteTransaction? tx,IReadOnlyList<RelocationMapping> maps,IReadOnlyList<RelocationRow> rows,List<string> conflicts)
    {
        var moving=maps.Select(m=>m.SourceId).ToHashSet();
        foreach(var source in GetSources())
            if(!moving.Contains(source.Id)&&maps.Any(m=>Key(m.NewRoot)==Key(source.RootPath)))conflicts.Add("目标目录已关联到另一个来源。");
        var oldKeys=rows.Select(r=>Key(r.Path)).ToHashSet();
        var exclusions = ReadIndexExclusions(db, tx);
        foreach(var row in rows)
        {
            var map=maps.Single(m=>m.SourceId==row.SourceId);
            var target=Path.GetFullPath(Path.Combine(map.NewRoot,row.Relative));
            if(!Within(map.NewRoot,target)){conflicts.Add("索引相对路径超出目标来源。");continue;}
            if (exclusions.Contains(target)) { conflicts.Add("目标位于已从索引排除的目录中。"); continue; }
            var targetKey=Key(target);
            if(oldKeys.Contains(targetKey)){conflicts.Add("新旧路径交叠，请选择独立的目标目录。");continue;}
            using var c=Cmd(db,"SELECT (SELECT count(*) FROM entries WHERE path_key=$key)+(SELECT count(*) FROM file_tags WHERE path_key=$key)+(SELECT count(*) FROM file_state WHERE path_key=$key)+(SELECT count(*) FROM group_members WHERE path_key=$key)",tx,("$key",targetKey));
            if(Convert.ToInt64(c.ExecuteScalar())>0)conflicts.Add("目标文件已有资料库关联、分组、标签或观看状态，拒绝覆盖。");
        }
    }
    public async Task<RelocationPreview> PreviewRelocationAsync(string sourceId,string newRoot,bool includeNestedRoots=true,CancellationToken cancellationToken=default)
    {
        await scanGate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(async()=>
            {
                var sources=GetSources();var source=sources.SingleOrDefault(s=>s.Id==sourceId)??throw new ArgumentException("来源不存在。");
                newRoot=NormalizeRoot(newRoot);
                if(Key(newRoot)==Key(source.RootPath))throw new ArgumentException("目标与原来源相同。");
                if(Within(source.RootPath,newRoot)||Within(newRoot,source.RootPath))throw new ArgumentException("新旧来源不能互相包含。");
                var ids=new HashSet<string>{source.Id};bool added;
                do{added=false;foreach(var s in sources)if(s.ParentSourceId is not null&&ids.Contains(s.ParentSourceId))added|=ids.Add(s.Id);}while(added);
                var maps=sources.Where(s=>s.Id==source.Id||(includeNestedRoots&&ids.Contains(s.Id)&&Within(source.RootPath,s.RootPath))).Select(s=>new RelocationMapping(s.Id,s.RootPath,s.Id==source.Id?newRoot:Path.GetFullPath(Path.Combine(newRoot,Path.GetRelativePath(source.RootPath,s.RootPath))))).ToArray();
                var conflicts=new List<string>();var entries=new List<RelocationEntry>();List<RelocationRow> rows;string snapshot;
                using(var db=Open())
                {
                    rows=RelocationRows(db,null,maps);snapshot=RelocationSnapshot(db,null,maps);
                    CheckRelocationTargets(db,null,maps,rows,conflicts);
                }
                foreach(var map in maps)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsIndexPathExcluded(map.NewRoot)) { conflicts.Add("目标来源已从索引排除。"); continue; }
                    try{SafePath.EnsureNoReparsePoints(map.NewRoot);if(!Directory.Exists(map.NewRoot))throw new IOException("目标离线或不是目录。");}
                    catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){conflicts.Add("目标来源不可用："+ex.Message);}
                }
                if(conflicts.Count>0)return new RelocationPreview(maps,entries,conflicts.Distinct().Take(30).ToArray(),snapshot);
                var hashes=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                foreach(var row in rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();var map=maps.Single(m=>m.SourceId==row.SourceId);string target=Path.GetFullPath(Path.Combine(map.NewRoot,row.Relative));
                    try
                    {
                        SafePath.EnsureNoReparsePoints(target);var f=new FileInfo(target);
                        if(f.Length!=row.Size||f.LastWriteTimeUtc!=row.Modified)throw new IOException("大小或修改时间与索引不符。");
                        var targetIdentity=SafePath.FileIdentity(target);
                        if(!hashes.TryGetValue(target,out var hash)){hash=await HashFileAsync(target,cancellationToken);hashes[target]=hash;}
                        if(File.Exists(row.Path))
                        {
                            var original=new FileInfo(row.Path);
                            if(original.Length!=row.Size||original.LastWriteTimeUtc!=row.Modified||await HashFileAsync(row.Path,cancellationToken)!=hash)throw new IOException("原文件与目标内容不同。");
                        }
                        else if(string.IsNullOrEmpty(row.Identity)||row.Identity!=targetIdentity)
                            throw new IOException("无法证明同一文件。请先让旧来源上线刷新；跨盘副本需在原文件可读时核对内容。");
                        entries.Add(new(row.Id,row.SourceId,row.Path,target,row.Size,row.Modified,hash));
                    }
                    catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){conflicts.Add($"第 {row.Id} 项：{ex.Message}");if(conflicts.Count>=30)break;}
                }
                return new RelocationPreview(maps,entries,conflicts,snapshot);
            },cancellationToken);
        }
        finally{scanGate.Release();}
    }
    public async Task<RelocationResult> ApplyRelocationAsync(RelocationPreview preview,CancellationToken cancellationToken=default)
    {
        if(preview.Conflicts.Count>0||preview.Mappings.Count==0)throw new ArgumentException("预览有冲突，不能应用。");
        await scanGate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(async()=>
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach(var map in preview.Mappings){if (IsIndexPathExcluded(map.NewRoot)) throw new IOException("目标来源已从索引排除。"); SafePath.EnsureNoReparsePoints(map.NewRoot);if(!Directory.Exists(map.NewRoot))throw new IOException("目标来源已离线。");}
                using var db=Open();
                if(RelocationSnapshot(db,null,preview.Mappings)!=preview.Snapshot)throw new IOException("资料库已变化，请重新生成预览。");
                var rows=RelocationRows(db,null,preview.Mappings);var conflicts=new List<string>();CheckRelocationTargets(db,null,preview.Mappings,rows,conflicts);
                if(conflicts.Count>0||rows.Count!=preview.Entries.Count)throw new IOException("目标冲突或索引已变化，请重新预览。");
                foreach(var row in rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();var mapped=preview.Entries.Single(e=>e.EntryId==row.Id);var map=preview.Mappings.Single(m=>m.SourceId==row.SourceId);
                    if(mapped.SourceId!=row.SourceId||mapped.OldPath!=row.Path||mapped.Size!=row.Size||mapped.ModifiedUtc!=row.Modified||Key(mapped.NewPath)!=Key(Path.GetFullPath(Path.Combine(map.NewRoot,row.Relative)))||!Within(map.NewRoot,mapped.NewPath)||await HashFileAsync(mapped.NewPath,cancellationToken)!=mapped.ContentHash)throw new IOException("目标文件已变化，请重新预览。");
                    var f=new FileInfo(mapped.NewPath);if(f.Length!=row.Size||f.LastWriteTimeUtc!=row.Modified)throw new IOException("目标文件已变化。");
                    if(File.Exists(row.Path))
                    {
                        if(await HashFileAsync(row.Path,cancellationToken)!=mapped.ContentHash)throw new IOException("原文件在预览后已变化，请重新预览。");
                    }
                    else if(string.IsNullOrEmpty(row.Identity)||row.Identity!=SafePath.FileIdentity(mapped.NewPath))throw new IOException("文件身份在预览后已变化。");
                }
                var backup=BackupDatabase(db,"before-relocate");
                using var tx=db.BeginTransaction();
                if(RelocationSnapshot(db,tx,preview.Mappings)!=preview.Snapshot)throw new IOException("资料库已变化，请重新预览。");
                CheckRelocationTargets(db, tx, preview.Mappings, rows, conflicts);
                if (conflicts.Count != 0 || preview.Mappings.Any(map => IsIndexPathExcluded(db, tx, map.NewRoot)))
                    throw new IOException("目标冲突或索引排除规则已变化，请重新预览。");
                var identities = rows.ToDictionary(row => row.Id, row => row.Identity);
                foreach(var map in preview.Mappings)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var c=Cmd(db,"UPDATE sources SET root_path=$root,root_key=$key,status='Online',error=NULL,allow_recycle=0 WHERE id=$id AND root_path=$old",tx,("$root",map.NewRoot),("$key",Key(map.NewRoot)),("$id",map.SourceId),("$old",map.OldRoot));
                    if(c.ExecuteNonQuery()!=1)throw new IOException("来源已变化。");
                }
                foreach(var e in preview.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();SafePath.EnsureNoReparsePoints(e.NewPath);
                    var f=new FileInfo(e.NewPath);if(f.Length!=e.Size||f.LastWriteTimeUtc!=e.ModifiedUtc)throw new IOException("目标文件已变化。");
                    var old=Key(e.OldPath);var next=Key(e.NewPath);
                    using(var c=Cmd(db,"UPDATE entries SET full_path=$path,path_key=$next,created=$created WHERE id=$id",tx,
                        ("$path",e.NewPath),("$next",next),("$created",Stamp(SafePath.ReadCreationTimeUtc(f, e.ModifiedUtc))),("$id",e.EntryId)))c.ExecuteNonQuery();
                    RelinkAiJobPath(db,tx,e.OldPath,e.NewPath);
                    // Other indexes may still refer to the old path; copy associations first.
                    foreach(var table in new[]{"file_tags","file_state","video_info","file_identity"})
                    {
                        var columns=table switch{"file_tags"=>"tags","file_state"=>"favorite,watch_state,cover_seconds","video_info"=>"size,modified,status,metadata_json,duration,width,height",_=>"size,modified,identity"};
                        using var c=Cmd(db,$"INSERT OR IGNORE INTO {table}(path_key,{columns}) SELECT $next,{columns} FROM {table} WHERE path_key=$old",tx,("$next",next),("$old",old));c.ExecuteNonQuery();
                    }
                    using(var copy=Cmd(db,"INSERT OR IGNORE INTO group_members(group_id,path_key,full_path) SELECT group_id,$next,$path FROM group_members WHERE path_key=$old",tx,
                        ("$next",next),("$path",e.NewPath),("$old",old)))copy.ExecuteNonQuery();
                    using(var copy=Cmd(db,"INSERT OR IGNORE INTO file_tag_tokens(path_key,tag_key,tag) SELECT $next,tag_key,tag FROM file_tag_tokens WHERE path_key=$old",tx,
                        ("$next",next),("$old",old)))copy.ExecuteNonQuery();
                    var nextIdentity = SafePath.FileIdentity(e.NewPath);
                    WriteFileIdentity(db, tx, new FileStamp(e.NewPath, e.Size, e.ModifiedUtc, nextIdentity));
                    using var audio = Cmd(db, """
                        UPDATE audio_inbox SET path=$path,path_key=$next,identity=$identity
                        WHERE path_key=$old AND source_id=$source AND identity=$previousIdentity
                            AND NOT EXISTS(SELECT 1 FROM audio_inbox other WHERE other.identity=$identity AND other.id<>audio_inbox.id)
                        """, tx, ("$path", e.NewPath), ("$next", next), ("$identity", nextIdentity), ("$old", old),
                        ("$source", e.SourceId), ("$previousIdentity", identities[e.EntryId]));
                    audio.ExecuteNonQuery();
                }
                foreach(var oldKey in preview.Entries.Select(e=>Key(e.OldPath)).Distinct())
                {
                    foreach(var table in new[]{"file_tags","file_state","video_info","file_identity","group_members","file_tag_tokens"})
                    {using var c=Cmd(db,$"DELETE FROM {table} WHERE path_key=$old AND NOT EXISTS(SELECT 1 FROM entries WHERE path_key=$old)",tx,("$old",oldKey));c.ExecuteNonQuery();}
                }
                RebuildSearchTexts(db,tx);cancellationToken.ThrowIfCancellationRequested();tx.Commit();
                return new RelocationResult(preview.Mappings.Count,preview.Entries.Count,backup);
            },cancellationToken);
        }
        finally{scanGate.Release();}
    }
}
