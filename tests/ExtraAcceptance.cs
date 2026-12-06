using System.Diagnostics;
using FileLibrary.Core;

static class ExtraAcceptance
{
    public static readonly Dictionary<string,double> Timings=new();
    public static async Task Run(string root)
    {
        await DotfileFiltering(root);
        var media=Path.Combine(root,"music-metadata");Directory.CreateDirectory(media);
        File.WriteAllBytes(Path.Combine(media,"001.mp3"),Fixture.Id3("夜航序曲","示例歌手","演示专辑"));
        File.WriteAllBytes(Path.Combine(media,"002.flac"),Fixture.Flac("庭院回声","第二歌手","另一专辑"));
        var originals=Directory.GetFiles(media).ToDictionary(p=>p,File.ReadAllBytes);
        using(var store=new LibraryStore(Path.Combine(root,"metadata-db")))
        {
            var cat=store.AddNode("音频");var source=store.AddSource(cat.Id,media);await store.ScanSourceAsync(source.Id);
            T.Eq(1,store.Search(new SearchRequest(Query:"夜航序曲")).Total,"MP3 title indexed");
            T.Eq(1,store.Search(new SearchRequest(Query:"第二歌手")).Total,"FLAC artist indexed");
            T.Eq(1,store.Search(new SearchRequest(Query:"另一专辑")).Total,"FLAC album indexed");
            foreach(var item in originals)T.True(File.ReadAllBytes(item.Key).SequenceEqual(item.Value),"metadata scan preserves originals");
        }
        var folder=Path.Combine(root,"watch-fixture");Directory.CreateDirectory(folder);
        using(var store=new LibraryStore(Path.Combine(root,"watch-db")))
        {
            var cat=store.AddNode("监视测试");var source=store.AddSource(cat.Id,folder);await store.ScanSourceAsync(source.Id);
            using var supervisor=new LibrarySupervisor(store);await Task.Delay(900);
            var file=Path.Combine(folder,"监听新增.txt");File.WriteAllText(file,"fixture");
            async Task Until(Func<bool> condition,string message)
            {
                var clock=Stopwatch.StartNew();while(!condition()&&clock.Elapsed<TimeSpan.FromSeconds(12))await Task.Delay(100);
                T.True(condition(),message);Timings[message+"Ms"]=clock.Elapsed.TotalMilliseconds;
            }
            await Until(()=>store.Search(new SearchRequest(Query:"监听新增")).Total==1,"watcher create reconciliation");
            File.WriteAllText(file,"changed fixture with a different indexed length");
            long changedLength=new FileInfo(file).Length;
            await Until(()=>store.Search(new SearchRequest(Query:"监听新增")).Items.FirstOrDefault()?.Size==changedLength,"watcher modification reconciliation");
            var renamed=Path.Combine(folder,"监听改名.txt");File.Move(file,renamed);
            await Until(()=>store.Search(new SearchRequest(Query:"监听改名")).Total==1&&store.Search(new SearchRequest(Query:"监听新增")).Total==0,"watcher rename reconciliation");
            File.Delete(renamed);await Until(()=>store.Search(new SearchRequest(Query:"监听改名")).Total==0,"watcher delete reconciliation");
        }
        var scale=Path.Combine(root,"scale-fixture");Directory.CreateDirectory(scale);
        for(int i=0;i<1200;i++)File.WriteAllText(Path.Combine(scale,$"图片资料{i:0000}.txt"),"synthetic");
        using(var store=new LibraryStore(Path.Combine(root,"scale-db")))
        {
            var cat=store.AddNode("规模验证");var source=store.AddSource(cat.Id,scale);var watch=Stopwatch.StartNew();await store.ScanSourceAsync(source.Id);watch.Stop();Timings["index1200FilesMs"]=watch.Elapsed.TotalMilliseconds;
            foreach(var word in new[]{"图","图片","图片资料"})T.Eq(1200,store.Search(new SearchRequest(Query:word)).Total,"scale query "+word);
            var times=new List<double>();for(int i=0;i<20;i++){watch.Restart();var page=store.Search(new SearchRequest(Query:"图片资料"));watch.Stop();T.Eq(1200,page.Total,"warm result count");times.Add(watch.Elapsed.TotalMilliseconds);}
            Timings["warmSearchMeanMs"]=times.Average();Timings["warmSearchMaxMs"]=times.Max();
        }
    }

    private static async Task DotfileFiltering(string root)
    {
        var media = Directory.CreateDirectory(Path.Combine(root, "dotfile-media")).FullName;
        var thumbnails = Directory.CreateDirectory(Path.Combine(media, ".thumbnails")).FullName;
        var ordinary = Directory.CreateDirectory(Path.Combine(media, "ordinary")).FullName;
        var nestedHidden = Directory.CreateDirectory(Path.Combine(ordinary, ".cache")).FullName;
        var nestedVisible = Directory.CreateDirectory(Path.Combine(ordinary, "subfolder")).FullName;
        foreach (var path in new[]
        {
            Path.Combine(media, ".nomedia"),
            Path.Combine(media, ".database_uuid"),
            Path.Combine(media, "normal.txt"),
            Path.Combine(media, "report.final.txt"),
            Path.Combine(thumbnails, "pic.jpg"),
            Path.Combine(ordinary, "keep.txt"),
            Path.Combine(nestedHidden, "hidden.txt"),
            Path.Combine(nestedVisible, "visible.txt")
        })
            File.WriteAllText(path, "synthetic dotfile fixture");

        using var store = new LibraryStore(Path.Combine(root, "dotfile-db"));
        var source = store.AddSource(store.AddNode("Dotfile fixture").Id, media, recursive: true);
        await store.ScanSourceAsync(source.Id);
        T.Eq(8, store.Search(new(SourceId: source.Id)).Total, "core search keeps dotfiles by default");
        var visible = store.Search(new(SourceId: source.Id, HideDotfiles: true));
        T.True(visible.Total == 4 && visible.Items.Select(file => file.Name).ToHashSet().SetEquals(
            ["normal.txt", "report.final.txt", "keep.txt", "visible.txt"]),
            "dotfile filter excludes files and folders beginning with a dot while keeping ordinary dots");
        T.Eq(2, store.Search(new(SourceId: source.Id, FolderRelativePath: "ordinary", HideDotfiles: true)).Total,
            "dotfile filter applies inside a selected folder");
        T.True(store.GetSourceFolders(source.Id).Select(folder => folder.Name).ToHashSet().SetEquals(
            [".thumbnails", "ordinary"]), "source folders include dot folders by default");
        T.True(store.GetSourceFolders(source.Id, hideDotfiles: true).Select(folder => folder.Name).SequenceEqual(
            ["ordinary"]), "source folders hide dot folders when selected");
        T.True(store.GetSourceFolders(source.Id, "ordinary", hideDotfiles: true).Select(folder => folder.Name).SequenceEqual(
            ["subfolder"]), "nested source folders hide dot folders");
    }
}
