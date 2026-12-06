using System.Text;
using FileLibrary.Core;

if (args is ["--foobar-qa", .. var foobarArgs])
{
    try { await FoobarDeliveryAcceptance.Run(foobarArgs); }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
    return;
}

// The test executable also acts as a deterministic, killable external-tool fixture.
if (args.Contains("-show_streams") || args.Contains("image2pipe"))
{
    var pidFile = Environment.GetEnvironmentVariable("FILE_LIBRARY_TEST_TOOL_PID");
    if (pidFile is not null) File.WriteAllText(pidFile, Environment.ProcessId.ToString());
    if (Environment.GetEnvironmentVariable("FILE_LIBRARY_TEST_TOOL_MODE") == "sleep") await Task.Delay(10000);
    else Console.Write("{\"streams\":[{\"index\":0,\"codec_type\":\"video\",\"avg_frame_rate\":\"0/0\"}],\"format\":{\"duration\":\"N/A\"}}");
    return;
}

var outputIndex=Array.IndexOf(args,"--output");
var output=outputIndex>=0&&outputIndex+1<args.Length?args[outputIndex+1]:null;
var root = Path.Combine(Environment.GetEnvironmentVariable("FILE_LIBRARY_TEST_ROOT") ?? AppContext.BaseDirectory, "file-library-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
if (args.Contains("--exclusions-only"))
{
    try
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Index exclusion acceptance requires Windows.");
        await IndexExclusionAcceptance.Run(root);
        Console.WriteLine($"PASS index exclusions assertions={T.n}");
        if (output is not null) File.WriteAllText(output, System.Text.Json.JsonSerializer.Serialize(new { status = "pass", assertions = T.n, root }));
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
    finally { if (Environment.GetEnvironmentVariable("FILE_LIBRARY_KEEP_FIXTURES") != "1") Directory.Delete(root, true); }
    return;
}
if (args.Contains("--person-only"))
{
    try
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Person recognition acceptance requires Windows.");
        await PersonRecognitionAcceptance.Run(root);
        Console.WriteLine($"PASS person recognition assertions={T.n}");
        if (output is not null) File.WriteAllText(output, System.Text.Json.JsonSerializer.Serialize(new { status = "pass", assertions = T.n }));
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
    finally { if (Environment.GetEnvironmentVariable("FILE_LIBRARY_KEEP_FIXTURES") != "1") Directory.Delete(root, true); }
    return;
}
if (args.Contains("--review-fixes-only"))
{
    try
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Review write acceptance requires Windows.");
        await ReviewFixAcceptance.Run(root, T.True);
        await VideoCacheAcceptance.Run(root, T.True);
        Console.WriteLine($"PASS review-fixes assertions={T.n}");
        if (output is not null) File.WriteAllText(output, System.Text.Json.JsonSerializer.Serialize(new { status = "pass", assertions = T.n, root }));
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
    return;
}
if (args.Contains("--v070-only"))
{
    try
    {
        await AiProtocolAcceptance.Run(root);
        await PrivacyAcceptance.Run(root, T.True);
        if (OperatingSystem.IsWindows()) await AiJobAcceptance.Run(root, T.True);
        if (OperatingSystem.IsWindows()) await ReviewFixAcceptance.Run(root, T.True);
        await VideoStoryboardAcceptance.Run(root, T.True);
        await VideoCacheAcceptance.Run(root, T.True);
        Console.WriteLine($"PASS v070 assertions={T.n}");
        if (output is not null) File.WriteAllText(output,System.Text.Json.JsonSerializer.Serialize(new {status="pass",assertions=T.n,root}));
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode=1; }
    return;
}
if(args.Contains("--video-only"))
{
    try
    {
        await VideoAcceptance.Run(root);
        Console.WriteLine($"PASS assertions={T.n}");
        if(output is not null)File.WriteAllText(output,System.Text.Json.JsonSerializer.Serialize(new{status="pass",assertions=T.n,timings=ExtraAcceptance.Timings,skips=VideoAcceptance.Skips},new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
    }
    catch(Exception ex){Console.Error.WriteLine(ex);Environment.ExitCode=1;}
    finally{try{Directory.Delete(root,true);}catch{}}
    return;
}
var data = Path.Combine(root, "data");
var a = Path.Combine(root, "alpha"); var b = Path.Combine(root, "beta");
Directory.CreateDirectory(Path.Combine(a, "nested")); Directory.CreateDirectory(Path.Combine(b, "日本"));
File.WriteAllText(Path.Combine(a, "Report Ａ.TXT"), "a", Encoding.UTF8);
File.WriteAllText(Path.Combine(a, "nested", "中国音乐.txt"), "b", Encoding.UTF8);
File.WriteAllText(Path.Combine(a, "nested", "quote%_x.md"), "c", Encoding.UTF8);
File.WriteAllText(Path.Combine(a, "nested", "索引三字.txt"), "e", Encoding.UTF8);
File.WriteAllText(Path.Combine(b, "日本", "音楽.flac"), "d", Encoding.UTF8);
File.WriteAllText(Path.Combine(b, "beta.txt"), "f", Encoding.UTF8);
File.WriteAllBytes(Path.Combine(a, "cover.jpg"), [1, 2, 3]);
var mp3 = Path.Combine(root, "meta.mp3"); File.WriteAllBytes(mp3, Fixture.Id3("标题", "歌手", "专辑"));
var flac = Path.Combine(root, "meta.flac"); File.WriteAllBytes(flac, Fixture.Flac("标题F", "歌手F", "专辑F"));
T.Eq("标题", MediaMetadata.Read(mp3, ".mp3").Title, "ID3 title"); T.Eq("歌手F", MediaMetadata.Read(flac, ".flac").Artist, "FLAC artist");

try
{
    using var store = new LibraryStore(data);
    T.Eq(0, store.GetNodes().Count, "initial nodes"); T.Eq(0, store.GetSources().Count, "initial sources");
    var cat = store.AddNode("音乐"); var child = store.AddNode("精选", cat.Id);
    var sa = store.AddSource(cat.Id, a, "Alpha", recursive:true); var sb = store.AddSource(child.Id, b, "Beta", recursive:true);
    var ra = await store.ScanSourceAsync(sa.Id); var rb = await store.ScanSourceAsync(sb.Id);
    T.Eq("Online", ra.Status, "scan status"); T.Eq(5, ra.Count, "alpha count"); T.Eq(2, rb.Count, "beta count");
    T.Eq(7, store.Search(new SearchRequest()).Total, "union total");
    var overlap = store.AddSource(cat.Id, a, "Overlap", recursive:true); await store.ScanSourceAsync(overlap.Id); T.Eq(7, store.Search(new SearchRequest()).Total, "overlapping source dedupe");
    T.Eq(7, store.Search(new SearchRequest(NodeId: cat.Id)).Total, "category scope");
    T.Eq(2, store.Search(new SearchRequest(NodeId: child.Id)).Total, "nested category scope");
    T.Has(store.Search(new SearchRequest(Query: "中国")), "中国音乐.txt");
    T.Has(store.Search(new SearchRequest(Query: "日本")), "音楽.flac");
    T.Has(store.Search(new SearchRequest(Query: "report a")), "Report Ａ.TXT");
    T.Has(store.Search(new SearchRequest(Query: "音乐 alpha")), "中国音乐.txt");
    T.Has(store.Search(new SearchRequest(Query: "\"中国音乐\"")), "中国音乐.txt");
    T.True(store.Search(new SearchRequest(Query: "音乐 -中国")).Items.All(x => !x.Name.Contains("中国")), "exclusion");
    T.Has(store.Search(new SearchRequest(Query: "%_")), "quote%_x.md");
    T.Eq(1, store.Search(new SearchRequest(Kind: "image")).Total, "kind filter");
    T.Eq(1, store.Search(new SearchRequest(Extension: ".flac")).Total, "extension filter");
    T.Eq(2, store.Search(new SearchRequest(SourceId: sb.Id)).Total, "source filter");
    var page = store.Search(new SearchRequest(Sort: "name", Limit: 2, Offset: 1)); T.Eq(2, page.Items.Count, "paging"); T.Eq(7, page.Total, "paging total");
    File.WriteAllText(Path.Combine(a, "new.txt"), "new", Encoding.UTF8); File.Delete(Path.Combine(a, "cover.jpg"));
    var rescan = await store.ScanSourceAsync(sa.Id); T.Eq(1, rescan.Added, "rescan added"); T.Eq(1, rescan.Removed, "rescan removed");
    var missing = Path.Combine(root, "gone"); var sg = store.AddSource(cat.Id, missing); var mr = await store.ScanSourceAsync(sg.Id); T.Eq("Offline", mr.Status, "missing status");
    T.True(store.GetSources().Single(x => x.Id == sg.Id).Error is not null, "missing error");
    var moved = Path.Combine(root, "beta-offline"); Directory.Move(b, moved); var offline = await store.ScanSourceAsync(sb.Id); T.Eq("Offline", offline.Status, "existing source offline"); T.Eq(7, store.Search(new SearchRequest()).Total, "offline preserves index"); Directory.Move(moved, b);
    using (var cancelled = new CancellationTokenSource()) { cancelled.Cancel(); try { await store.ScanSourceAsync(sa.Id, cancellationToken: cancelled.Token); } catch (OperationCanceledException) { } T.Eq(7, store.Search(new SearchRequest()).Total, "cancel preserves index"); }
    var bytes = File.ReadAllBytes(Path.Combine(a, "Report Ａ.TXT")); store.SetTags(Path.Combine(a, "Report Ａ.TXT"), "收藏 demo"); T.Has(store.Search(new SearchRequest(Query: "收藏")), "Report Ａ.TXT"); T.True(bytes.SequenceEqual(File.ReadAllBytes(Path.Combine(a, "Report Ａ.TXT"))), "source bytes unchanged");
    store.RenameNode(cat.Id, "新音乐"); T.Has(store.Search(new SearchRequest(Query: "新音乐")), "中国音乐.txt");
    var saved = store.SaveSearch("中文", new SearchRequest(Query: "中国")); T.Eq(1, store.GetSavedSearches().Count, "saved search");
    var cfg = Path.Combine(root, "config.json"); store.ExportConfig(cfg); using (var reopened = new LibraryStore(Path.Combine(root, "reopen"))) { reopened.ImportConfig(cfg); T.Eq(store.GetNodes().Count, reopened.GetNodes().Count, "config nodes"); T.Eq(store.GetSources().Count, reopened.GetSources().Count, "config sources"); T.Eq(1, reopened.GetSavedSearches().Count, "saved persistence"); }
    var beforeNodes = store.GetNodes().Count; var beforeFiles = store.Search(new SearchRequest()).Total; var badCfg = Path.Combine(root, "bad.json"); File.WriteAllText(badCfg, "{\"SchemaVersion\":1,\"Nodes\":[{\"Id\":\"x\",\"ParentId\":\"x\",\"Name\":\"loop\"}],\"Sources\":[],\"SavedSearches\":[]}"); var rejected = false; try { store.ImportConfig(badCfg); } catch (ArgumentException) { rejected = true; } T.True(rejected, "cyclic config rejected"); T.Eq(beforeNodes, store.GetNodes().Count, "config rejection preserves nodes"); T.Eq(beforeFiles, store.Search(new SearchRequest()).Total, "config rejection preserves index");
    store.RemoveSavedSearch(saved.Id); store.RemoveSource(sb.Id); store.RemoveNode(cat.Id); T.True(File.Exists(Path.Combine(b, "日本", "音楽.flac")), "source retained");
    var invalid = false; try { store.Search(new SearchRequest(Query: "\"unclosed")); } catch (ArgumentException) { invalid = true; } T.True(invalid, "unclosed quote validation");
    await ExtraAcceptance.Run(root);
    await V082Acceptance.Run(root);
    await SourceScopeAcceptance.Run(root);
    if (OperatingSystem.IsWindows()) await IndexExclusionAcceptance.Run(root);
    await FileManagementAcceptance.Run(root);
    await CreatedTimeAcceptance.Run(root);
    await AudioInboxAcceptance.Run(root);
    await VideoAcceptance.Run(root);
    await OrganizationAcceptance.Run(root);
    if (OperatingSystem.IsWindows()) await CoreWriteAcceptance.Run(root);
    if (OperatingSystem.IsWindows()) await PersonRecognitionAcceptance.Run(root);
    await AiProtocolAcceptance.Run(root);
    await PrivacyAcceptance.Run(root, T.True);
    if (OperatingSystem.IsWindows()) await AiJobAcceptance.Run(root, T.True);
    if (OperatingSystem.IsWindows()) await ReviewFixAcceptance.Run(root, T.True);
    await VideoStoryboardAcceptance.Run(root, T.True);
    await VideoCacheAcceptance.Run(root, T.True);
}
catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
finally { if (Environment.GetEnvironmentVariable("FILE_LIBRARY_KEEP_FIXTURES") != "1") { try { Directory.Delete(root, true); } catch { } } }
if (Environment.ExitCode == 0) { Console.WriteLine($"PASS assertions={T.n}"); if (output is not null) File.WriteAllText(output, System.Text.Json.JsonSerializer.Serialize(new{status="pass",assertions=T.n,timings=ExtraAcceptance.Timings},new System.Text.Json.JsonSerializerOptions{WriteIndented=true})); }

static class T
{
    public static int n;
    public static void True(bool ok, string message) { n++; if (!ok) throw new Exception(message); }
    public static void Eq<TV>(TV expected, TV actual, string message) => True(EqualityComparer<TV>.Default.Equals(expected, actual), $"{message}: expected {expected}, got {actual}");
    public static void Has(SearchPage p, string name) => True(p.Items.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)), $"missing {name}");
}

static class Fixture
{
    public static byte[] Id3(string title, string artist, string album)
    {
        static byte[] Frame(string id, string value) { var text = Encoding.UTF8.GetBytes("\x03" + value); using var m = new MemoryStream(); m.Write(Encoding.ASCII.GetBytes(id)); m.Write([(byte)(text.Length >> 24), (byte)(text.Length >> 16), (byte)(text.Length >> 8), (byte)text.Length, 0, 0]); m.Write(text); return m.ToArray(); }
        var body = Frame("TIT2", title).Concat(Frame("TPE1", artist)).Concat(Frame("TALB", album)).ToArray();
        return [ (byte)'I',(byte)'D',(byte)'3',3,0,0,(byte)(body.Length>>21),(byte)(body.Length>>14&127),(byte)(body.Length>>7&127),(byte)(body.Length&127), ..body ];
    }
    public static byte[] Flac(string title, string artist, string album)
    {
        var pairs = new[] { "TITLE=" + title, "ARTIST=" + artist, "ALBUM=" + album }; using var p = new MemoryStream(); p.Write(BitConverter.GetBytes(0)); p.Write(BitConverter.GetBytes(pairs.Length)); foreach (var s in pairs) { var b=Encoding.UTF8.GetBytes(s); p.Write(BitConverter.GetBytes(b.Length)); p.Write(b); } var x=p.ToArray(); return [(byte)'f',(byte)'L',(byte)'a',(byte)'C',4,(byte)(x.Length>>16),(byte)(x.Length>>8),(byte)x.Length,..x];
    }
}
