using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    public IVideoTools? VideoTools { get; }
    private readonly bool ownsVideoTools;
    private IVideoTools? DiscoverVideoTools()
    {
        var options=FileLibrary.Core.VideoTools.Discover();
        return options is null?null:new FileLibrary.Core.VideoTools(options with { StoryboardCacheDirectory = Path.Combine(DataDirectory, "thumbnails", "video-ai") });
    }
    private async Task<(bool Changed, bool Cancelled)> EnrichVideosAsync(string sourceId,IProgress<ScanProgress>? progress,CancellationToken ct,
        string? branch = null, long? publicRestoreRevision = null)
    {
        if(VideoTools is null)return (false, false);
        var pending=new List<(string Path,long Size,string Modified)>();
        var scope = branch is null ? "" : $"AND {ExclusionRangeSql("e.path_key")}";
        if (publicRestoreRevision.HasValue) scope += $" AND NOT ({PrivatePathSql("e.path_key")})";
        var bounds = branch is null ? [] : ExclusionParameters(branch);
        using(var db=Open())using(var c=Cmd(db,$"""
            SELECT DISTINCT e.full_path,e.size,e.modified FROM entries e LEFT JOIN video_info v
            ON v.path_key=e.path_key AND v.size=e.size AND v.modified=e.modified
            WHERE e.source_id=$source AND e.kind='video' AND (v.path_key IS NULL OR v.status IN ('MissingTool','Offline')) {scope}
            """, null, [("$source",sourceId), ..bounds]))
        using(var r=c.ExecuteReader())while(r.Read())pending.Add((r.GetString(0),r.GetInt64(1),r.GetString(2)));
        int done=0, changed=0;
        try
        {
            await Parallel.ForEachAsync(pending,new ParallelOptions{MaxDegreeOfParallelism=2,CancellationToken=ct},async(file,token)=>
            {
                if (IsIndexPathExcluded(file.Path) || publicRestoreRevision is { } revision &&
                    (revision != PrivacyRevision || !IsPathInPrivacyScope(file.Path))) return;
                var result=await VideoTools.ProbeAsync(file.Path,token);
                token.ThrowIfCancellationRequested();
                if (IsIndexPathExcluded(file.Path)) return;
                // Reject stale probe results if the source changed while the tool was running.
                try
                {
                    SafePath.EnsureNoReparsePoints(file.Path);var info=new FileInfo(file.Path);
                    if(info.Length!=file.Size||Stamp(info.LastWriteTimeUtc)!=file.Modified)return;
                }
                catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){return;}
                using var db=Open();
                using var tx = publicRestoreRevision.HasValue ? db.BeginTransaction() : null;
                if (publicRestoreRevision is { } expected &&
                    (expected != PrivacyRevision || !IsPathInPrivacyScope(db, tx, file.Path, privacyMode: false))) return;
                using var c=Cmd(db,"""
                    INSERT INTO video_info VALUES($key,$size,$modified,$status,$json,$duration,$width,$height)
                    ON CONFLICT(path_key) DO UPDATE SET size=excluded.size,modified=excluded.modified,status=excluded.status,
                      metadata_json=excluded.metadata_json,duration=excluded.duration,width=excluded.width,height=excluded.height
                    WHERE video_info.size IS NOT excluded.size OR video_info.modified IS NOT excluded.modified
                      OR video_info.status IS NOT excluded.status OR video_info.metadata_json IS NOT excluded.metadata_json
                    """,tx,("$key",Key(file.Path)),("$size",file.Size),("$modified",file.Modified),("$status",result.Status),
                    ("$json",result.Metadata is null?null:JsonSerializer.Serialize(result.Metadata)),("$duration",result.Metadata?.DurationSeconds),
                    ("$width",result.Metadata?.Width),("$height",result.Metadata?.Height));
                var rows = c.ExecuteNonQuery();
                tx?.Commit();
                if(rows!=0) Interlocked.Exchange(ref changed,1);
                progress?.Report(new(sourceId,Interlocked.Increment(ref done),$"视频信息 {done:N0} / {pending.Count:N0}"));
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (changed != 0, true);
        }
        return (changed != 0, false);
    }
    public void SetVideoState(string path,bool favorite,string watchState)
    {
        if(watchState is not ("Unmarked" or "ToWatch" or "Watched"))throw new ArgumentException("观看状态无效。");
        using var db=Open();using var c=Cmd(db,"INSERT INTO file_state(path_key,favorite,watch_state) VALUES($key,$favorite,$state) ON CONFLICT(path_key) DO UPDATE SET favorite=excluded.favorite,watch_state=excluded.watch_state",null,("$key",Key(Path.GetFullPath(path))),("$favorite",favorite),("$state",watchState));c.ExecuteNonQuery();
    }
    public void SetCoverSeconds(string path,double? seconds)
    {
        if(seconds is not null&&(!double.IsFinite(seconds.Value)||seconds<0||seconds>7*24*3600))throw new ArgumentException("封面时间无效。");
        using var db=Open();using var c=Cmd(db,"INSERT INTO file_state(path_key,cover_seconds) VALUES($key,$seconds) ON CONFLICT(path_key) DO UPDATE SET cover_seconds=excluded.cover_seconds",null,("$key",Key(Path.GetFullPath(path))),("$seconds",seconds));c.ExecuteNonQuery();
    }
    public async Task RefreshVideoAsync(string path,CancellationToken ct=default)
    {
        await scanGate.WaitAsync(ct);
        try
        {
            if (IsIndexPathExcluded(path)) return;
            using(var db=Open())using(var c=Cmd(db,"DELETE FROM video_info WHERE path_key=$key",null,("$key",Key(path))))c.ExecuteNonQuery();
            var sourceIds=new List<string>();
            using(var db=Open())using(var c=Cmd(db,"SELECT DISTINCT source_id FROM entries WHERE path_key=$key AND kind='video'",null,("$key",Key(path))))
            using(var r=c.ExecuteReader())while(r.Read())sourceIds.Add(r.GetString(0));
            foreach(var sourceId in sourceIds)
            {
                await EnrichVideosAsync(sourceId,null,ct);
                ct.ThrowIfCancellationRequested();
            }
        }
        finally{scanGate.Release();}
    }
    public string CreateBackup()
    {
        using var db=Open();return BackupDatabase(db,"manual");
    }
    // Restore to a new directory only: no live database or WAL can be overwritten.
    public static void RestoreBackup(string backupPath,string newDataDirectory)
    {
        SafePath.EnsureNoReparsePoints(backupPath);
        var directory=Path.GetFullPath(newDataDirectory);Directory.CreateDirectory(directory);
        SafePath.EnsureNoReparsePoints(directory);
        var destination=Path.Combine(directory,"library.db");
        if(Directory.EnumerateFileSystemEntries(directory).Any())throw new IOException("恢复目标必须是空文件夹，请关闭资料库并使用新的数据目录。");
        string temp=destination+".restore";
        try
        {
            using(var source=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=backupPath,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString()))
            using(var target=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=temp,Pooling=false}.ToString()))
            {
                source.Open();using var check=Cmd(source,"PRAGMA quick_check");
                if(check.ExecuteScalar() as string!="ok")throw new IOException("备份数据库完整性检查失败。");
                using var version=Cmd(source,"PRAGMA user_version");int v=Convert.ToInt32(version.ExecuteScalar());
                if(v is <1 or >DatabaseSchemaVersion)throw new IOException("备份版本不受支持。");
                target.Open();source.BackupDatabase(target);
            }
            File.Move(temp,destination,false);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
}
