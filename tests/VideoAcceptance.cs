using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using FileLibrary.Core;
using Microsoft.Data.Sqlite;

static class VideoAcceptance
{
    public static readonly List<string> Skips=new();

    private static void MetadataEquality()
    {
        var metadata = new VideoMetadata(8, 320, 180, 24, "h264", 0,
            [new(1, "aac", "zh", "main", 2)], [new(2, "srt", "zh", "caption")]);
        string json = System.Text.Json.JsonSerializer.Serialize(metadata);
        var first = System.Text.Json.JsonSerializer.Deserialize<VideoMetadata>(json)!;
        var second = System.Text.Json.JsonSerializer.Deserialize<VideoMetadata>(json)!;
        T.True(first.Equals(second) && first.GetHashCode() == second.GetHashCode(),
            "independently deserialized metadata compares and hashes by value");
        var item = new FileItem(1, "sample.mp4", "sample.mp4", "sample.mp4", ".mp4", "video", 10, DateTime.UnixEpoch,
            "source", "source", "node", "", "Online", "", "", "", "", first);
        var other = item with { Video = second };
        T.True(item.Equals(other) && item.GetHashCode() == other.GetHashCode(), "file value equality includes deserialized video metadata");
        T.True(!first.Equals(second with { AudioTracks = [second.AudioTracks[0] with { Channels = 6 }] }),
            "changing an audio track field changes metadata equality");
        T.True(!first.Equals(second with { SubtitleTracks = [second.SubtitleTracks[0] with { Language = "ja" }] }),
            "changing a subtitle track field changes metadata equality");
    }
    static string Bin => ToolDirectory();
    static string ToolDirectory()
    {
        var configured=Environment.GetEnvironmentVariable("FILE_LIBRARY_FFMPEG_DIR");
        if(!string.IsNullOrWhiteSpace(configured))return configured;
        for(var directory=new DirectoryInfo(AppContext.BaseDirectory);directory is not null;directory=directory.Parent)
        {
            var candidate=Path.Combine(directory.FullName,"runtimes","native","ffmpeg-9.0.2-gyan-win-x64","ffmpeg-9.0.2-essentials_build","bin");
            if(File.Exists(Path.Combine(candidate,"ffmpeg.exe"))&&File.Exists(Path.Combine(candidate,"ffprobe.exe")))return candidate;
        }
        throw new FileNotFoundException("Acceptance requires FFmpeg 9.0.2; set FILE_LIBRARY_FFMPEG_DIR to its bin directory.");
    }
    public static async Task Run(string root)
    {
        MetadataEquality();
        var clock=Stopwatch.StartNew();
        var area = Path.Combine(root, "video-acceptance"); Directory.CreateDirectory(area);
        await RealTools(area);
        await FiltersAndCache(area);
        await Migration(area);
        await Relocation(area);
        await OfflineIdentity(area);
        await ReparseAndPermissions(area);
        ExtraAcceptance.Timings["videoAcceptanceSeconds"]=clock.Elapsed.TotalSeconds;
    }

    static async Task RealTools(string area)
    {
        var media = Path.Combine(area, "合成 video & % [测试].mkv");
        var srt = Path.Combine(area, "subtitle.srt");
        File.WriteAllText(srt, "1\n00:00:00,000 --> 00:00:03,500\nSynthetic acceptance fixture\n");
        await RunProcess(Path.Combine(Bin,"ffmpeg.exe"), ["-v","error","-nostdin","-y","-f","lavfi","-i","color=c=black:s=320x180:r=25:d=1","-f","lavfi","-i","color=c=yellow:s=320x180:r=25:d=3","-f","lavfi","-i","sine=frequency=440:duration=4","-f","lavfi","-i","sine=frequency=660:duration=4","-i",srt,"-filter_complex","[0:v][1:v]concat=n=2:v=1:a=0[v]","-map","[v]","-map","2:a","-map","3:a","-map","4:s","-c:v","mpeg4","-c:a","aac","-c:s","srt","-metadata:s:a:0","language=eng","-metadata:s:a:0","title=English tone","-metadata:s:a:1","language=jpn","-metadata:s:a:1","title=Japanese tone","-metadata:s:s:0","language=zho",media]);
        var original = SHA256.HashData(File.ReadAllBytes(media));
        using var tools = new VideoTools(new(Path.Combine(Bin,"ffprobe.exe"),Path.Combine(Bin,"ffmpeg.exe")));
        var result = await tools.ProbeAsync(media); T.Eq("Ready",result.Status,"real probe ready");
        var m = result.Metadata!; T.True(m.DurationSeconds is >3.9 and <4.2,"real duration");
        T.Eq(320,m.Width,"real width"); T.Eq(180,m.Height,"real height"); T.Eq(25d,m.FrameRate,"real fps"); T.Eq("mpeg4",m.Codec,"real codec"); T.Eq(0,m.VideoStreamIndex,"video stream index");
        T.Eq(2,m.AudioTracks.Count,"two audio tracks"); T.Eq("eng",m.AudioTracks[0].Language,"audio language"); T.Eq("English tone",m.AudioTracks[0].Title,"audio title"); T.Eq("jpn",m.AudioTracks[1].Language,"second language"); T.True(m.AudioTracks.All(t=>t.Channels==1 && t.Codec=="aac"),"audio channels/codec"); T.Eq(1,m.SubtitleTracks.Count,"subtitle track"); T.Eq("zho",m.SubtitleTracks[0].Language,"subtitle language");
        using(var exclusive = new FileStream(media,FileMode.Open,FileAccess.ReadWrite,FileShare.None)) T.True(exclusive.Length>0,"probe releases input handle");
        var info = new FileInfo(media);
        var item = new FileItem(1,info.Name,media,info.Name,".mkv","video",info.Length,info.LastWriteTimeUtc,"s","s","n","n","Online","","","","",m,"Ready");
        var cover = Path.Combine(area,"cover.bmp"); T.True(await tools.CreateCoverAsync(item,cover),"cover created after black intro");
        var bmp=File.ReadAllBytes(cover); T.True(bmp[0]=='B'&&bmp[1]=='M',"cover BMP signature");
        T.True(BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(18))<=320 && Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(22)))<=180,"cover bounded dimensions");
        var offset=BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(10)); T.True(bmp.Skip(offset).Average(b=>(double)b)>40,"cover nonblack");
        T.True(!await tools.CreateCoverAsync(item,Path.Combine(area,"black.bmp"),0),"manual black frame rejected");
        T.True(!await tools.CreateCoverAsync(item,cover,double.NaN),"invalid cover seconds rejected");
        T.True(original.SequenceEqual(SHA256.HashData(File.ReadAllBytes(media))),"tools preserve media bytes");
        var corrupt=Path.Combine(area,"corrupt.mp4"); File.WriteAllText(corrupt,"not media"); T.Eq("Invalid",(await tools.ProbeAsync(corrupt)).Status,"corrupt status");
        using(var missing=new VideoTools(new(Path.Combine(area,"missing.exe"),Path.Combine(area,"missing.exe"))))
        { T.Eq("MissingTool",(await missing.ProbeAsync(media)).Status,"missing probe"); T.True(!await missing.CreateCoverAsync(item,cover),"missing encoder"); }
        var mode=Environment.GetEnvironmentVariable("FILE_LIBRARY_TEST_TOOL_MODE"); var oldPid=Environment.GetEnvironmentVariable("FILE_LIBRARY_TEST_TOOL_PID");
        var pidPath=Path.Combine(area,"tool.pid");
        try
        {
            Environment.SetEnvironmentVariable("FILE_LIBRARY_TEST_TOOL_PID",pidPath);
            Environment.SetEnvironmentVariable("FILE_LIBRARY_TEST_TOOL_MODE","json");
            using var stub=new VideoTools(new(Environment.ProcessPath!,Environment.ProcessPath!,1));
            var unknown=await stub.ProbeAsync(media); T.Eq("Ready",unknown.Status,"missing numeric fields accepted"); T.True(unknown.Metadata!.DurationSeconds is null&&unknown.Metadata.Height is null&&unknown.Metadata.FrameRate is null,"unknown numeric values remain null");
            Environment.SetEnvironmentVariable("FILE_LIBRARY_TEST_TOOL_MODE","sleep");
            var clock=Stopwatch.StartNew(); T.Eq("Timeout",(await stub.ProbeAsync(media)).Status,"probe timeout"); T.True(clock.Elapsed.TotalSeconds<5,"probe timeout bounded"); AssertChildExited(pidPath);
            using(var cancel=new CancellationTokenSource(300)) { clock.Restart(); await Throws<OperationCanceledException>(()=>stub.ProbeAsync(media,cancel.Token),"probe cancellation"); T.True(clock.Elapsed.TotalSeconds<5,"cancel bounded"); AssertChildExited(pidPath); }
            clock.Restart(); T.True(!await stub.CreateCoverAsync(item,Path.Combine(area,"timeout.bmp"),2),"cover timeout"); T.True(clock.Elapsed.TotalSeconds<5,"cover timeout bounded"); AssertChildExited(pidPath);
            using(var cancel=new CancellationTokenSource(300)) { await Throws<OperationCanceledException>(()=>stub.CreateCoverAsync(item,cover,2,cancel.Token),"cover cancellation"); AssertChildExited(pidPath); }
        }
        finally { Environment.SetEnvironmentVariable("FILE_LIBRARY_TEST_TOOL_MODE",mode); Environment.SetEnvironmentVariable("FILE_LIBRARY_TEST_TOOL_PID",oldPid); }
    }

    static async Task FiltersAndCache(string area)
    {
        var folder=Path.Combine(area,"paging"); Directory.CreateDirectory(folder);
        for(int i=0;i<205;i++)File.WriteAllText(Path.Combine(folder,$"{i:000}.mp4"),i.ToString());
        var fake=new FakeTools(); var data=Path.Combine(area,"paging-db"); string sourceId;
        using(var store=new LibraryStore(data,fake))
        {
            var node=store.AddNode("Video"); sourceId=store.AddSource(node.Id,folder).Id;
            T.True((await store.ScanSourceAsync(sourceId)).VideoMetadataChanged,"scan reports committed video metadata");
            T.Eq(205,fake.Calls,"all videos enriched");
            var request=new SearchRequest(Kind:"video",MinDuration:60,MinHeight:720,Sort:"name");
            var first=store.Search(request); var last=store.Search(request with{Offset=200});
            T.Eq(201,first.Total,"filtered total before pagination"); T.Eq(200,first.Items.Count,"filtered first page"); T.Eq(1,last.Items.Count,"filtered final page"); T.True(!first.Items.Select(x=>x.Id).Contains(last.Items.Single().Id),"pages disjoint");
            T.Eq(2,store.Search(new(UnknownVideo:true)).Total,"unknown video count"); T.Eq(202,store.Search(new(MinDuration:60,MaxDuration:61)).Total,"duration bounds"); T.Eq(1,store.Search(new(MaxHeight:720)).Total,"height upper exclusive");
            var selected=first.Items[0]; store.SetTags(selected.FullPath,"local-tag"); store.SetVideoState(selected.FullPath,true,"Watched"); store.SetCoverSeconds(selected.FullPath,1.25);
            T.Eq(1,store.Search(new(FavoritesOnly:true,WatchState:"Watched")).Total,"favorite watch filters");
            T.True(!(await store.ScanSourceAsync(sourceId)).VideoMetadataChanged,"unchanged scan does not report metadata changes");
            T.Eq(205,fake.Calls,"unchanged probe cache reused including invalid");
            var invalid=Path.Combine(folder,"204.mp4"); File.AppendAllText(invalid,"changed"); await store.ScanSourceAsync(sourceId); T.Eq(206,fake.Calls,"invalid cache re-probed after size change");
            File.AppendAllText(selected.FullPath,"changed"); await store.ScanSourceAsync(sourceId); T.Eq(207,fake.Calls,"ready cache invalidated on change");
            await store.RefreshVideoAsync(selected.FullPath); T.Eq(208,fake.Calls,"forced refresh probes again");
            File.SetLastWriteTimeUtc(selected.FullPath,File.GetLastWriteTimeUtc(selected.FullPath).AddSeconds(2)); await store.ScanSourceAsync(sourceId); T.Eq(209,fake.Calls,"timestamp-only metadata invalidation");
            await store.RefreshVideoAsync(Path.Combine(folder,"204.mp4")); T.Eq(210,fake.Calls,"forced refresh beyond first 200 items");
        }
        using(var store=new LibraryStore(data,fake))
        { var selected=store.Search(new(FavoritesOnly:true)).Items.Single(); T.Eq("Watched",selected.WatchState,"watch persists"); T.Eq(1.25,selected.CoverSeconds,"manual cover persists"); T.Eq("local-tag",selected.Tags,"tags persist"); }
        var transientFolder=Path.Combine(area,"transient-offline");Directory.CreateDirectory(transientFolder);File.WriteAllText(Path.Combine(transientFolder,"000.mp4"),"transient fixture");var transient=new FakeTools{OfflineResponses=1};
        using(var store=new LibraryStore(Path.Combine(area,"transient-db"),transient))
        {
            var source=store.AddSource(store.AddNode("Transient").Id,transientFolder);await store.ScanSourceAsync(source.Id);T.Eq("Offline",store.Search(new()).Items.Single().VideoStatus,"transient probe offline cached");
            transient.OfflineResponses=1;
            T.True(!(await store.ScanSourceAsync(source.Id)).VideoMetadataChanged,"repeating the same offline probe does not report a change");
            T.Eq(2,transient.Calls,"cached offline retried on unchanged scan");
            var recovered=await store.ScanSourceAsync(source.Id);
            T.True(recovered is { Added: 0, Updated: 0, Removed: 0, VideoMetadataChanged: true },
                "video metadata recovery reports a change even when no file stamp changed");
            T.Eq("Ready",store.Search(new()).Items.Single().VideoStatus,"transient offline recovers");
        }
    }

    static async Task Migration(string area)
    {
        var folder=Path.Combine(area,"migration-media"); Directory.CreateDirectory(Path.Combine(folder,"child")); var file=Path.Combine(folder,"old.txt"); File.WriteAllText(file,"v2");
        var data=Path.Combine(area,"migration-db"); string nodeId,sourceId,childId,savedId; long entryId;
        using(var store=new LibraryStore(data))
        { var node=store.AddNode("Preserved"); nodeId=node.Id; var source=store.AddSource(node.Id,folder); sourceId=source.Id; childId=store.AddSource(node.Id,Path.Combine(folder,"child"),parentSourceId:source.Id).Id; await store.ScanSourceAsync(source.Id); store.SetTags(file,"v2 tag"); entryId=store.Search(new()).Items.Single().Id; savedId=store.SaveSearch("v2 search",new(Query:"v2")).Id; }
        Sql(Path.Combine(data,"library.db"),PersonMigrationFixture.RemoveV8Objects + "DROP TABLE ai_batch_job_items; DROP TABLE ai_batch_created_groups; DROP TABLE audio_inbox; DROP TABLE audio_inbox_sources; DROP TABLE audio_inbox_settings; DROP TABLE video_info; DROP TABLE file_state; DROP TABLE file_identity; DROP TABLE group_members; DROP TABLE file_groups; DROP TABLE file_tag_tokens; DROP TABLE ai_batch_items; DROP TABLE ai_batches; ALTER TABLE sources DROP COLUMN allow_recycle; PRAGMA user_version=2;");
        using(var store=new LibraryStore(data))
        {
            T.Eq(9,Convert.ToInt32(Scalar(store.DatabasePath,"PRAGMA user_version")),"schema migrated to v9"); T.Eq(nodeId,store.GetNodes().Single().Id,"v2 node id"); T.Eq(sourceId,store.GetSources().Single(s=>s.Id==childId).ParentSourceId,"v2 parent source retained"); T.Eq(entryId,store.Search(new()).Items.Single().Id,"v2 entry retained"); T.Eq("v2 tag",store.Search(new()).Items.Single().Tags,"v2 tag retained"); T.Eq(savedId,store.GetSavedSearches().Single().Id,"v2 saved search retained");
            var backup=Directory.GetFiles(Path.Combine(data,"backups"),"*before-v8*.db").Single(); T.Eq(2,Convert.ToInt32(Scalar(backup,"PRAGMA user_version")),"backup preserves schema2");
            var restored=Path.Combine(area,"restored-v2"); LibraryStore.RestoreBackup(backup,restored); T.Eq(2,Convert.ToInt32(Scalar(Path.Combine(restored,"library.db"),"PRAGMA user_version")),"restore before auto migration"); T.Eq(1L,Convert.ToInt64(Scalar(Path.Combine(restored,"library.db"),"SELECT count(*) FROM entries")),"restored entries");
            await Throws<IOException>(()=>{LibraryStore.RestoreBackup(backup,restored);return Task.CompletedTask;},"restore refuses nonempty target");
        }
    }

    static async Task Relocation(string area)
    {
        var old=Path.Combine(area,"old-root"); var next=Path.Combine(area,"new-root"); Directory.CreateDirectory(Path.Combine(old,"child")); Directory.CreateDirectory(Path.Combine(next,"child"));
        var file=Path.Combine(old,"large.mp4"); var bytes=new byte[3*1024*1024]; new Random(42).NextBytes(bytes); File.WriteAllBytes(file,bytes);
        var childFile=Path.Combine(old,"child","small.txt"); File.WriteAllText(childFile,"child content");
        foreach(var p in new[]{file,childFile}) { var target=Path.Combine(next,Path.GetRelativePath(old,p)); File.Copy(p,target); File.SetLastWriteTimeUtc(target,File.GetLastWriteTimeUtc(p)); }
        using var store=new LibraryStore(Path.Combine(area,"relocate-db"),new FakeTools()); var category=store.AddNode("Relocation"); var parent=store.AddSource(category.Id,old); var child=store.AddSource(category.Id,Path.Combine(old,"child"),parentSourceId:parent.Id); await store.ScanSourceAsync(parent.Id); await store.ScanSourceAsync(child.Id);
        store.SetTags(file,"retained"); store.SetVideoState(file,true,"ToWatch"); store.SetCoverSeconds(file,2);
        var ids=store.Search(new()).Items.ToDictionary(x=>x.Name,x=>x.Id);
        var preview=await store.PreviewRelocationAsync(parent.Id,next); T.Eq(0,preview.Conflicts.Count,"relocation preview valid"); T.Eq(2,preview.Mappings.Count,"nested root included"); T.Eq(Convert.ToHexString(SHA256.HashData(bytes)),preview.Entries.Single(e=>e.OldPath==file).ContentHash,"full streaming hash proof");
        using(var cancel=new CancellationTokenSource()){cancel.Cancel();await Throws<OperationCanceledException>(()=>store.PreviewRelocationAsync(parent.Id,next,cancellationToken:cancel.Token),"preview cancelled");}
        using(var cancel=new CancellationTokenSource()){cancel.Cancel();await Throws<OperationCanceledException>(()=>store.ApplyRelocationAsync(preview,cancel.Token),"relocation cancelled");}
        T.Eq(old,store.GetSources().Single(s=>s.Id==parent.Id).RootPath,"cancel preserves root");
        var targetFile=Path.Combine(next,"large.mp4"); var stamp=File.GetLastWriteTimeUtc(targetFile); bytes[^1]^=1; File.WriteAllBytes(targetFile,bytes); File.SetLastWriteTimeUtc(targetFile,stamp);
        await Throws<IOException>(()=>store.ApplyRelocationAsync(preview),"same size timestamp target tamper rejected"); T.True((await store.PreviewRelocationAsync(parent.Id,next)).Conflicts.Count>0,"same relative different content rejected"); bytes[^1]^=1; File.WriteAllBytes(targetFile,bytes); File.SetLastWriteTimeUtc(targetFile,stamp);
        var originalStamp=File.GetLastWriteTimeUtc(file);bytes[bytes.Length/2]^=1;File.WriteAllBytes(file,bytes);File.SetLastWriteTimeUtc(file,originalStamp);
        await Throws<IOException>(()=>store.ApplyRelocationAsync(preview),"same size timestamp original tamper after preview rejected");T.Eq(old,store.GetSources().Single(s=>s.Id==parent.Id).RootPath,"stale original leaves root unchanged");
        bytes[bytes.Length/2]^=1;File.WriteAllBytes(file,bytes);File.SetLastWriteTimeUtc(file,originalStamp);
        store.SetTags(file,"changed after preview"); await Throws<IOException>(()=>store.ApplyRelocationAsync(preview),"database changes reject stale preview"); store.SetTags(file,"retained"); preview=await store.PreviewRelocationAsync(parent.Id,next);
        Sql(store.DatabasePath,"CREATE TRIGGER acceptance_abort BEFORE UPDATE ON entries BEGIN SELECT RAISE(ABORT,'test rollback'); END;");
        await Throws<SqliteException>(()=>store.ApplyRelocationAsync(preview),"transaction abort injected"); T.Eq(old,store.GetSources().Single(s=>s.Id==parent.Id).RootPath,"transaction rollback restores source roots"); T.True(store.Search(new()).Items.All(x=>x.FullPath.StartsWith(old)),"transaction rollback restores entry paths"); Sql(store.DatabasePath,"DROP TRIGGER acceptance_abort;");
        var hidden=next+"-hidden"; Directory.Move(next,hidden); await Throws<IOException>(()=>store.ApplyRelocationAsync(preview),"offline destination rejected"); Directory.Move(hidden,next);
        var unavailable=old+"-offline"; Directory.Move(old,unavailable); T.True((await store.PreviewRelocationAsync(parent.Id,next)).Conflicts.Count>0,"offline copied identity cannot prove original"); Directory.Move(unavailable,old);
        store.SetTags(targetFile,"conflict"); T.True((await store.PreviewRelocationAsync(parent.Id,next)).Conflicts.Count>0,"target local state conflict"); Sql(store.DatabasePath,"DELETE FROM file_tags WHERE path_key='"+targetFile.ToUpperInvariant().Replace("'","''")+"';");
        preview=await store.PreviewRelocationAsync(parent.Id,next); var applied=await store.ApplyRelocationAsync(preview); T.Eq(2,applied.Sources,"relocated root count"); T.Eq(2,applied.Entries,"relocated entry count"); T.True(File.Exists(applied.BackupPath),"relocation backup exists");
        var moved=store.Search(new()).Items; foreach(var item in moved) { T.Eq(ids[item.Name],item.Id,"entry id retained"); T.Eq(category.Id,item.NodeId,"category retained"); T.True(item.FullPath.StartsWith(next),"new path retained"); }
        var state=moved.Single(x=>x.Name=="large.mp4"); T.Eq("retained",state.Tags,"relocated tags"); T.True(state.Favorite,"relocated favorite"); T.Eq("ToWatch",state.WatchState,"relocated watch state"); T.Eq(2d,state.CoverSeconds,"relocated cover seconds"); T.Eq(parent.Id,store.GetSources().Single(s=>s.Id==child.Id).ParentSourceId,"relocated parent relation"); T.True(File.Exists(file),"original remains untouched");
        var reverse=await store.PreviewRelocationAsync(parent.Id,old); T.Eq(0,reverse.Conflicts.Count,"return mapping has no orphan state conflict");
        await store.ApplyRelocationAsync(reverse);
        var returned=store.Search(new(FavoritesOnly:true)).Items.Single(); T.Eq(file,returned.FullPath,"reverse relocation path"); T.Eq(ids["large.mp4"],returned.Id,"reverse relocation id"); T.Eq("retained",returned.Tags,"reverse relocation tags"); T.Eq("ToWatch",returned.WatchState,"reverse relocation state"); T.Eq(2d,returned.CoverSeconds,"reverse relocation cover"); T.Eq(parent.Id,store.GetSources().Single(s=>s.Id==child.Id).ParentSourceId,"reverse parent relation");
    }

    static async Task OfflineIdentity(string area)
    {
        var old=Path.Combine(area,"offline-original");var next=Path.Combine(area,"offline-moved");Directory.CreateDirectory(old);
        var file=Path.Combine(old,"identity.mp4");File.WriteAllText(file,"same Windows file identity, moved on same volume");var bytes=File.ReadAllBytes(file);var identity=SafePath.FileIdentity(file);
        using var store=new LibraryStore(Path.Combine(area,"offline-identity-db"),new FakeTools());var node=store.AddNode("Offline identity");var source=store.AddSource(node.Id,old);await store.ScanSourceAsync(source.Id);store.SetTags(file,"offline tag");store.SetVideoState(file,true,"Watched");var id=store.Search(new()).Items.Single().Id;
        Directory.Move(old,next);var moved=Path.Combine(next,"identity.mp4");T.True(!Directory.Exists(old),"offline original absent");T.Eq(identity,SafePath.FileIdentity(moved),"Windows move preserves identity");
        var preview=await store.PreviewRelocationAsync(source.Id,next);T.Eq(0,preview.Conflicts.Count,"offline same identity preview accepted");await store.ApplyRelocationAsync(preview);
        var item=store.Search(new()).Items.Single();T.Eq(id,item.Id,"offline relocation id");T.Eq(moved,item.FullPath,"offline relocation path");T.Eq("offline tag",item.Tags,"offline relocation tag");T.True(item.Favorite&&item.WatchState=="Watched","offline relocation state");T.True(bytes.SequenceEqual(File.ReadAllBytes(moved)),"offline relocation source bytes unchanged");
    }

    static async Task ReparseAndPermissions(string area)
    {
        if(!OperatingSystem.IsWindows()){Skips.Add("Windows junction and ACL tests require Windows.");return;}
        var outside=Path.Combine(area,"junction-target");var folder=Path.Combine(area,"junction-scan");Directory.CreateDirectory(outside);Directory.CreateDirectory(folder);File.WriteAllText(Path.Combine(outside,"excluded.txt"),"junction target");File.WriteAllText(Path.Combine(folder,"included.txt"),"ordinary file");
        var link=Path.Combine(folder,"linked");
        var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"WindowsPowerShell","v1.0","powershell.exe")){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in new[]{"-NoProfile","-NonInteractive","-Command","$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:FILE_LIBRARY_TEST_JUNCTION -Target $env:FILE_LIBRARY_TEST_JUNCTION_TARGET | Out-Null"})start.ArgumentList.Add(arg);
        start.Environment["FILE_LIBRARY_TEST_JUNCTION"]=link;start.Environment["FILE_LIBRARY_TEST_JUNCTION_TARGET"]=outside;
        bool created=false;
        try
        {
            using var process=Process.Start(start)!;var error=process.StandardError.ReadToEndAsync();var output=process.StandardOutput.ReadToEndAsync();await process.WaitForExitAsync();await output;var detail=await error;
            created=Directory.Exists(link)&&(File.GetAttributes(link)&FileAttributes.ReparsePoint)!=0;
            if(!created)Skips.Add("Junction unavailable: exit "+process.ExitCode+" "+detail);
            else
            {
                using var store=new LibraryStore(Path.Combine(area,"junction-db"));var node=store.AddNode("Junction");var source=store.AddSource(node.Id,folder,recursive:true);var scan=await store.ScanSourceAsync(source.Id);T.Eq(1,scan.Count,"recursive scan ignores nested junction");T.Eq(0,store.Search(new(Query:"excluded")).Total,"junction content not indexed");
                var linked=store.AddSource(node.Id,link,recursive:true);var rejected=await store.ScanSourceAsync(linked.Id);T.Eq("Inaccessible",rejected.Status,"junction root rejected");T.Eq(0,rejected.Count,"junction root reads no files");
            }
        }
        finally{if(created)Directory.Delete(link,false);}
        var denied=Path.Combine(area,"acl-denied");Directory.CreateDirectory(denied);File.WriteAllText(Path.Combine(denied,"private-fixture.txt"),"synthetic permission fixture");var directory=new DirectoryInfo(denied);DirectorySecurity? saved=null;bool changed=false;
        var expectedArea=Path.GetFullPath(area);var expectedDenied=Path.GetFullPath(Path.Combine(expectedArea,"acl-denied"));
        if(!string.Equals(directory.FullName,expectedDenied,StringComparison.OrdinalIgnoreCase)||!Path.GetFileName(Path.GetDirectoryName(expectedArea)!).StartsWith("file-library-tests-",StringComparison.Ordinal)||!string.Equals(Path.GetDirectoryName(Path.GetDirectoryName(expectedArea)!),Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.GetEnvironmentVariable("FILE_LIBRARY_TEST_ROOT") ?? AppContext.BaseDirectory)),StringComparison.OrdinalIgnoreCase))throw new IOException("ACL fixture path is outside the generated test directory.");
        SafePath.EnsureNoReparsePoints(directory.FullName);
        try
        {
            saved=directory.GetAccessControl();var acl=directory.GetAccessControl();using var user=WindowsIdentity.GetCurrent();acl.AddAccessRule(new FileSystemAccessRule(user.User!,FileSystemRights.ListDirectory,AccessControlType.Deny));directory.SetAccessControl(acl);changed=true;
            bool blocked=false;try{Directory.GetFiles(denied);}catch(UnauthorizedAccessException){blocked=true;}
            if(!blocked){Skips.Add("ACL ListDirectory denial not enforced for current Windows token.");return;}
            using var store=new LibraryStore(Path.Combine(area,"acl-db"));var node=store.AddNode("Permission");var source=store.AddSource(node.Id,denied);var scan=await store.ScanSourceAsync(source.Id);T.True(scan.Errors.Count>0,"permission failure reported");T.Eq(0,scan.Count,"permission failure indexes no unreadable fixture");
        }
        catch(Exception ex)when(ex is UnauthorizedAccessException or PlatformNotSupportedException or PrivilegeNotHeldException){Skips.Add("ACL test unavailable: "+ex.GetType().Name+": "+ex.Message);}
        finally{if(changed&&saved is not null)directory.SetAccessControl(saved);}
    }

    sealed class FakeTools : IVideoTools
    {
        public int Calls;
        public int OfflineResponses;
        public Task<VideoProbeResult> ProbeAsync(string path,CancellationToken cancellationToken=default)
        {
            cancellationToken.ThrowIfCancellationRequested(); Interlocked.Increment(ref Calls); int.TryParse(Path.GetFileNameWithoutExtension(path),out var i);
            if(Interlocked.Exchange(ref OfflineResponses,0)>0)return Task.FromResult(new VideoProbeResult("Offline"));
            return Task.FromResult(i==204?new VideoProbeResult("Invalid"):new("Ready",new(i==203?null:i==202?30:60,1280,i==203?null:i==201?480:720,25,"fake",0,[],[])));
        }
        public Task<bool> CreateCoverAsync(FileItem file,string destination,double? manualSeconds=null,CancellationToken cancellationToken=default)=>Task.FromResult(false);
    }
    static void AssertChildExited(string pidPath)
    { T.True(File.Exists(pidPath),"fake child started"); int pid=int.Parse(File.ReadAllText(pidPath)); bool exited; try{using var p=Process.GetProcessById(pid);exited=p.HasExited;}catch(ArgumentException){exited=true;} T.True(exited,"tool child terminated"); }
    static async Task Throws<TException>(Func<Task> action,string message) where TException:Exception
    { bool thrown=false;try{await action();}catch(TException){thrown=true;}T.True(thrown,message); }
    static object? Scalar(string dbPath,string sql)
    { using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=dbPath,Pooling=false}.ToString());db.Open();using var c=db.CreateCommand();c.CommandText=sql;return c.ExecuteScalar(); }
    static void Sql(string dbPath,string sql)
    { using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=dbPath,Pooling=false}.ToString());db.Open();using var c=db.CreateCommand();c.CommandText=sql;c.ExecuteNonQuery(); }
    static async Task RunProcess(string executable,string[] arguments)
    { using var process=new Process{StartInfo=new(executable){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true}};foreach(var arg in arguments)process.StartInfo.ArgumentList.Add(arg);process.Start();var errors=process.StandardError.ReadToEndAsync();using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));try{await process.WaitForExitAsync(timeout.Token);}catch{process.Kill(true);throw;}T.Eq(0,process.ExitCode,"synthetic media generation: "+await errors); }
}
