using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FileLibrary.Core;
using FileLibrary.UI;

namespace FileLibrary;

internal static class VideoSmokeRunner
{
    private static T Field<T>(MainWindow w,string name)=>(T)typeof(MainWindow).GetField(name,BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(w)!;
    private static object? Call(MainWindow w,string name,params object?[] args)=>typeof(MainWindow).GetMethods(BindingFlags.NonPublic|BindingFlags.Instance).Single(m=>m.Name==name&&m.GetParameters().Length==args.Length).Invoke(w,args);
    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T:DependencyObject
    {
        if(root is T match)yield return match;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)foreach(var item in Visuals<T>(VisualTreeHelper.GetChild(root,i)))yield return item;
    }
    internal static async Task Run(MainWindow w,LibraryStore store,string output,Action<bool,string> check,Func<string,Task> render)
    {
        check(store.VideoTools is not null,"bundled video tools discovered without workspace path");
        var sourceDirectory=Path.Combine(store.DataDirectory,"synthetic-video");Directory.CreateDirectory(sourceDirectory);
        var videoPath=Path.Combine(sourceDirectory,"合成 sample & [视频].mp4");
        using(var p=new Process{StartInfo=new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"tools","ffmpeg.exe")){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true}})
        {
            foreach(var arg in new[]{"-v","error","-nostdin","-y","-f","lavfi","-i","testsrc2=size=320x180:rate=25","-t","4","-c:v","mpeg4",videoPath})p.StartInfo.ArgumentList.Add(arg);
            p.Start();var error=p.StandardError.ReadToEndAsync();await p.WaitForExitAsync();check(p.ExitCode==0,"WPF synthetic video generated: "+await error);
        }
        File.WriteAllText(Path.Combine(sourceDirectory,"损坏 sample.mp4"),"owned corrupt fixture");
        var category=store.AddNode("视频验收");var source=store.AddSource(category.Id,sourceDirectory,"合成视频");await store.ScanSourceAsync(source.Id);
        Call(w,"RebuildTree");Call(w,"SetTheme","light");Call(w,"SetNavigationVisible",true);Call(w,"SetInspectorVisible",true);Call(w,"SetViewMode","auto");
        w.Width=1380;w.Height=850;
        var query=Field<TextBox>(w,"_query");var kind=Field<ComboBox>(w,"_kind");var list=Field<ListView>(w,"_results");
        Field<ComboBox>(w,"_scopeMode").SelectedIndex=0;Field<ComboBox>(w,"_source").SelectedIndex=0;query.Text="";kind.SelectedIndex=3;
        async Task Search(){Field<DispatcherTimer>(w,"_searchDelay").Stop();await (Task)Call(w,"SearchAsync",true)!;w.UpdateLayout();await Task.Delay(100);}
        async Task Wait(Func<bool> condition){var timer=Stopwatch.StartNew();while(!condition()&&timer.Elapsed<TimeSpan.FromSeconds(12))await Task.Delay(80);check(condition(),"WPF asynchronous result completed");}
        FileItem Item(object row)=>(FileItem)row.GetType().GetProperty("Item")!.GetValue(row)!;
        void SelectVideo(){list.SelectedItem=list.Items.Cast<object>().First(x=>Item(x).Name.StartsWith("合成 sample",StringComparison.Ordinal));w.UpdateLayout();}
        await Search();check(Field<int>(w,"_total")==2&&Field<string>(w,"_activeView")=="large","video filter uses cover grid with two files");
        check(Field<WrapPanel>(w,"_videoFilters").Visibility==Visibility.Visible,"video controls visible in video view");
        SelectVideo();await Wait(()=>list.SelectedItem?.GetType().GetProperty("Thumbnail")?.GetValue(list.SelectedItem) is BitmapSource);
        var details=Field<StackPanel>(w,"_detail");
        check(Visuals<TextBlock>(details).Any(t=>t.Text.Contains("180p")),"video duration and resolution visible in details");
        var favorite=details.Children.OfType<CheckBox>().Single();favorite.IsChecked=true;favorite.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await Wait(()=>store.Search(new(Kind:"video",FavoritesOnly:true)).Total==1);await Search();SelectVideo();
        check(store.Search(new(Kind:"video",FavoritesOnly:true)).Total==1,"WPF favorite persists in store");
        details=Field<StackPanel>(w,"_detail");details.Children.OfType<ComboBox>().Single().SelectedIndex=1;await Search();SelectVideo();
        check(Item(list.SelectedItem!).WatchState=="ToWatch","WPF watch status persists");
        var watched=Field<ComboBox>(w,"_watch");watched.SelectedIndex=2;await Search();check(list.Items.Count==1,"WPF watch filter applies");watched.SelectedIndex=0;
        Field<CheckBox>(w,"_favorites").IsChecked=true;await Search();check(list.Items.Count==1,"WPF favorite filter applies");Field<CheckBox>(w,"_favorites").IsChecked=false;
        Field<ComboBox>(w,"_duration").SelectedIndex=4;await Search();check(list.Items.Count==1&&Item(list.Items[0]).VideoStatus=="Invalid","unknown-video filter retains corrupt video");
        Field<ComboBox>(w,"_duration").SelectedIndex=1;await Search();check(list.Items.Count==1,"duration filter excludes unknown values");
        Field<ComboBox>(w,"_resolution").SelectedIndex=3;await Search();check(list.Items.Count==0,"resolution lower bound filters WPF results");
        Field<ComboBox>(w,"_resolution").SelectedIndex=0;Field<ComboBox>(w,"_duration").SelectedIndex=0;await Search();SelectVideo();
        details=Field<StackPanel>(w,"_detail");var advanced=details.Children.OfType<Expander>().Single();check(!advanced.IsExpanded,"advanced video details initially collapsed");advanced.IsExpanded=true;w.UpdateLayout();
        var coverButton=Visuals<Button>(advanced).Single(b=>b.Content?.ToString()=="指定封面时间…");
        var dialogTimer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(80)};bool dialogUsed=false;
        dialogTimer.Tick+=(_,_)=>
        {
            var dialog=Application.Current.Windows.Cast<Window>().FirstOrDefault(x=>x.Title=="指定封面时间");if(dialog is null)return;
            dialogTimer.Stop();Visuals<TextBox>(dialog).Single().Text="2";Visuals<Button>(dialog).Single(b=>b.Content?.ToString()=="确定").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));dialogUsed=true;
        };
        dialogTimer.Start();coverButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));await Search();SelectVideo();
        check(dialogUsed&&Item(list.SelectedItem!).CoverSeconds==2,"manual cover dialog saves chosen timestamp");
        var cache=Field<ThumbnailCache>(w,"_thumbs");var item=Item(list.SelectedItem!);var bitmap=await cache.GetAsync(item);check(bitmap is BitmapSource,"manual video cover decoded");
        using(var exclusive=new FileStream(videoPath,FileMode.Open,FileAccess.ReadWrite,FileShare.None))check(exclusive.Length>0,"WPF video pipeline releases original handle");
        var cacheDir=Path.Combine(store.DataDirectory,"thumbnails","video");var cover=Directory.GetFiles(cacheDir,"*.bmp").First();
        using(var exclusive=new FileStream(cover,FileMode.Open,FileAccess.ReadWrite,FileShare.None))check(exclusive.Length>0,"cached cover releases bitmap file handle");
        await render("preview-video.png");Call(w,"SetTheme","dark");await render("preview-video-dark.png");Call(w,"SetTheme","light");
        w.Width=1000;w.Height=640;await Task.Delay(100);w.UpdateLayout();check(Field<TextBox>(w,"_query").ActualWidth>100,"minimum video layout keeps search usable");await render("preview-video-minimum.png");w.Width=1380;w.Height=850;
        Directory.Move(sourceDirectory,sourceDirectory+"-offline");await store.ScanSourceAsync(source.Id);await Search();SelectVideo();
        check(Item(list.SelectedItem!).Status=="Offline"&&await cache.GetAsync(Item(list.SelectedItem!)) is BitmapSource,"offline video retains metadata and cached cover");
        var preview=await store.PreviewRelocationAsync(source.Id,sourceDirectory+"-offline");check(preview.Conflicts.Count==0,"same-volume moved source identity can be previewed offline");
        var relocation=(Window)Call(w,"BuildRelocationPreview",preview)!;
        relocation.Loaded+=(_,_)=>relocation.Dispatcher.BeginInvoke(new Action(()=>Visuals<Button>(relocation).Single(b=>b.Content?.ToString()=="取消").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent))));
        check(relocation.ShowDialog()==false&&store.GetSources().Single(s=>s.Id==source.Id).RootPath==sourceDirectory,"relocation preview cancel preserves mapping");
        var conflict=(Window)Call(w,"BuildRelocationPreview",preview with{Conflicts=new[]{"synthetic conflict"}})!;conflict.Show();conflict.UpdateLayout();check(!Visuals<Button>(conflict).Single(b=>b.Content?.ToString()=="应用映射").IsEnabled,"conflicted relocation cannot be applied");conflict.Close();
        Directory.Move(sourceDirectory+"-offline",sourceDirectory);await store.ScanSourceAsync(source.Id);
        for(int i=0;i<260;i++)File.Copy(cover,Path.Combine(cacheDir,i.ToString("x64")+".bmp"),true);await cache.SetVideoCacheLimitAsync(16);check(Directory.GetFiles(cacheDir,"*.bmp").Length<=256,"video cache count cap enforced");
        await cache.ClearVideoCacheAsync();check(Directory.GetFiles(cacheDir,"*.bmp").Length==0,"video cache cleanup removes only generated covers");
        check(File.Exists(videoPath),"cache cleanup preserves original video");
    }
}
