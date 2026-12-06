using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FileLibrary.Core;
using FileLibrary.UI;

namespace FileLibrary;

internal static class SmokeRunner
{
    private static T Field<T>(MainWindow window,string name)=>(T)typeof(MainWindow).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
    private static object? Call(MainWindow window,string name,params object[] args)=>typeof(MainWindow).GetMethods(BindingFlags.Instance|BindingFlags.NonPublic).Single(m=>m.Name==name&&m.GetParameters().Length==args.Length).Invoke(window,args);
    public static void Schedule(MainWindow window,LibraryStore store,string outputDirectory)
    {
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = SystemParameters.VirtualScreenLeft - 2500;
        window.Top = SystemParameters.VirtualScreenTop;
        window.Loaded+=async (_,_)=>
        {
            var checks=new List<string>();string? error=null;var timings=new Dictionary<string,double>();
            void Check(bool value,string message){if(!value)throw new InvalidOperationException(message);checks.Add(message);}
            async Task Query(string value,int kind=0)
            {
                Field<TextBox>(window,"_query").Text=value;Field<ComboBox>(window,"_kind").SelectedIndex=kind;
                Field<DispatcherTimer>(window,"_searchDelay").Stop();await (Task)Call(window,"SearchAsync",true)!;
                await Task.Delay(180);
            }
            int Total()=>Field<int>(window,"_total");
            IEnumerable<TextBlock> VisibleText(DependencyObject root)
            {
                if(root is TextBlock text)yield return text;
                for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
                    foreach(var child in VisibleText(VisualTreeHelper.GetChild(root,i)))yield return child;
            }
            async Task Render(string name)
            {
                window.UpdateLayout();await Task.Delay(100);
                var content=(FrameworkElement)window.Content;
                var render=new RenderTargetBitmap((int)content.ActualWidth,(int)content.ActualHeight,96,96,PixelFormats.Pbgra32);render.Render(content);
                var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(render));
                using var output=File.Create(Path.Combine(outputDirectory,name));encoder.Save(output);
            }
            try
            {
                Directory.CreateDirectory(outputDirectory);await Task.Delay(600);
                var settingsDirectory=Path.Combine(outputDirectory,"settings-fixture");var settings=new UiSettingsStore(settingsDirectory);
                Check(settings.Load()==new UiPreferences(),"absent UI preferences use light auto defaults");
                var wanted=new UiPreferences("dark","compact",false,false);settings.Save(wanted);
                Check(new UiSettingsStore(settingsDirectory).Load()==wanted,"UI theme view and panel preferences survive store reload");
                settings.Save(new UiPreferences("invalid","invalid"));
                Check(settings.Load()==new UiPreferences(),"invalid theme and view values normalize safely");
                Check(Directory.GetFiles(Path.Combine(settingsDirectory,"ui-settings-backups")).Length==1,"changing UI preferences preserves previous settings backup");
                var settingsPath=Path.Combine(settingsDirectory,"ui-settings.json");File.WriteAllText(settingsPath,"{ invalid JSON");
                Check(settings.Load()==new UiPreferences()&&settings.Warning!=null&&File.ReadAllText(settingsPath)=="{ invalid JSON","corrupt UI preferences use defaults and preserve original file");
                File.WriteAllText(settingsPath,new string('x',32769));
                Check(settings.Load()==new UiPreferences()&&new FileInfo(settingsPath).Length==32769,"oversized UI preferences rejected without deleting file");
                await Query("");Check(Total()==9,"WPF initial multi-source union has 9 files");
                var filterLine=(WrapPanel)Field<ComboBox>(window,"_kind").Parent;
                window.UpdateLayout();
                Check(filterLine.Children.OfType<FrameworkElement>().All(element => element.Margin == UiTheme.ToolbarItemMargin),
                    "every file filter item shares 6 DIP horizontal and vertical spacing");
                Check(filterLine.Children.OfType<Control>().Where(control => control.IsVisible).All(control => Math.Abs(control.ActualHeight - UiTheme.ControlHeight) < .5),
                    "visible file filter controls all render 28 DIP tall");
                await VerifyCreatedSort(window, store, Check);
                foreach (var name in new[] { "image", "audio", "video", "document", "folder", "privacy", "ai", "favorite", "empty",
                    "search-empty", "queue-empty", "person-empty", "audio-empty" })
                    Check(UiIcons.Source(name, UiTheme.AccentText) is DrawingImage { Drawing: { } drawing } && !drawing.Bounds.IsEmpty,
                        $"source-only {name} badge uses a non-empty vector fallback");
                Call(window,"SetViewMode","large");
                await Task.Delay(450);
                await Render("ui-file-cards.png");
                Call(window,"SetViewMode","auto");
                var clock=Stopwatch.StartNew();await Query("星空");clock.Stop();timings["twoCharacterUiSearchMs"]=clock.Elapsed.TotalMilliseconds;Check(Total()==4,"two-character Chinese query shows 4 files");
                await Query("星空旅");Check(Total()==3,"trigram substring query shows 3 files");
                await Query("星空 -草稿",1);Check(Total()==2,"image filter and negative term show 2 files");
                await Query("原图");Check(Total()==1,"short query includes local tags/name");
                await Query("星空",2);Check(Total()==1,"audio filter finds one WAV");
                Check(Field<string>(window,"_activeView")=="list","automatic audio browsing uses details list");
                await Query("not-in-demo");Check(Total()==0,"empty result state displayed");
                await Render("ui-search-empty.png");
                await Query("",1);Check(Total()==6,"image-only view has six thumbnails");
                Check(Field<string>(window,"_activeView")=="large","automatic image browsing uses thumbnail grid");
                Call(window,"SetViewMode","large");
                var list=Field<ListView>(window,"_results");window.UpdateLayout();list.SelectedIndex=0;
                await Task.Delay(650);window.UpdateLayout();
                Check(list.View==null&&list.ItemContainerGenerator.ContainerFromIndex(0) is ListViewItem,"image grid creates real selectable tile containers");
                var tilePositions=Enumerable.Range(0,list.Items.Count).Select(i=>((ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(i)).TransformToAncestor(list).Transform(new Point())).ToArray();
                Check(tilePositions.Select(p=>Math.Round(p.Y)).Distinct().Count()>1&&tilePositions.Select(p=>Math.Round(p.X)).Distinct().Count()>1,"large thumbnail grid wraps across rows and columns");
                var selectedTile=list.SelectedItem;
                Call(window,"SetViewMode","compact");await Task.Delay(100);window.UpdateLayout();
                Check(list.View==null&&ReferenceEquals(selectedTile,list.SelectedItem)&&Total()==6,"compact thumbnail view preserves selected file and results");
                Call(window,"SetViewMode","list");await Task.Delay(100);window.UpdateLayout();
                Check(list.View is GridView&&ReferenceEquals(selectedTile,list.SelectedItem),"details view preserves selected file");
                await Render("v060-list.png");
                Call(window,"SetViewMode","large");
                foreach(var (theme, _) in UiTheme.Themes)
                {
                    Call(window,"SetTheme",theme);await Task.Delay(100);window.UpdateLayout();
                    Check(UiTheme.CurrentId==theme&&ReferenceEquals(selectedTile,list.SelectedItem)&&Total()==6,$"{theme} theme switches without changing selection or results");
                    Check(list.Background is SolidColorBrush fallback && fallback.Color == UiTheme.Canvas.Color,
                        $"{theme} source-only canvas uses the theme color without an optional texture");
                    var prefs=new UiSettingsStore(store.DataDirectory).Load();Check(prefs.ThemeId==theme&&prefs.ViewMode=="large",$"{theme} theme choice persisted");
                    await Render($"preview-{theme}.png");
                }
                Call(window,"SetTheme","dark");
                var settingsLabel=VisibleText(window).Single(text=>text.Text=="设置");
                Check(settingsLabel.ActualWidth>0&&settingsLabel.TransformToAncestor((Visual)window.Content).Transform(new Point()).Y<60,"settings remains visible in top command bar");
                var moreFilters = Field<System.Windows.Controls.Primitives.ToggleButton>(window, "_advancedFilters");
                moreFilters.IsChecked = true;
                window.UpdateLayout();
                Check(VisibleText(Field<ComboBox>(window,"_source")).Any(t=>t.Text=="全部来源"),"source dropdown renders display name in More filters");
                moreFilters.IsChecked = false;
                window.UpdateLayout();
                var selectedTree=(TreeViewItem)Field<TreeView>(window,"_tree").SelectedItem;
                var selectedHeader=(ContentPresenter)selectedTree.Template.FindName("PART_Header",selectedTree);
                Check(((SolidColorBrush)((Border)selectedHeader.Parent).Background).Color==UiTheme.Selection.Color,"dark selected tree row uses themed selection background");
                var widthWithPanels=list.ActualWidth;
                Call(window,"SetNavigationVisible",false);Call(window,"SetInspectorVisible",false);window.UpdateLayout();
                Check(list.ActualWidth>widthWithPanels+450,"hiding navigation and inspector increases file area width");
                var hiddenPrefs=new UiSettingsStore(store.DataDirectory).Load();Check(!hiddenPrefs.NavigationVisible&&!hiddenPrefs.InspectorVisible,"panel visibility choices persist");
                await Render("preview-wide.png");
                Call(window,"SetNavigationVisible",true);Call(window,"SetInspectorVisible",true);Call(window,"SetTheme","light");window.UpdateLayout();
                Check(Math.Abs(list.ActualWidth-widthWithPanels)<2,"restoring panels restores browsing layout");
                var first=store.Search(new SearchRequest(Kind:"image")).Items[0];var cache=new ThumbnailCache(store.DataDirectory);var thumbnail=await cache.GetAsync(first);
                Check(thumbnail is BitmapSource,"BMP real thumbnail decoded");
                using(var exclusive=new FileStream(first.FullPath,FileMode.Open,FileAccess.Read,FileShare.None))Check(exclusive.Length>0,"thumbnail releases source file handle");
                Check(window.Icon is BitmapSource,"window uses application icon");
                var parent=store.GetSources().First(s=>s.NodeId==first.NodeId);
                var hidden=Path.Combine(parent.RootPath,"未添加的子目录");Directory.CreateDirectory(hidden);
                File.WriteAllText(Path.Combine(hidden,"默认不检索.txt"),"owned smoke fixture");
                await store.ScanSourceAsync(parent.Id);Call(window,"RebuildTree");
                IEnumerable<TreeViewItem> TreeItems(ItemCollection items)
                {
                    foreach(var item in items.OfType<TreeViewItem>()){yield return item;foreach(var child in TreeItems(item.Items))yield return child;}
                }
                SourceRoot? SourceOf(TreeViewItem item)=>item.Tag?.GetType().GetProperty("Model")?.GetValue(item.Tag) as SourceRoot;
                TreeViewItem SourceItem(string id)=>TreeItems(Field<TreeView>(window,"_tree").Items).Single(i=>SourceOf(i)?.Id==id);
                Check(SourceItem(parent.Id).Items.Count==0,"physical subfolders absent from tree");
                Check(store.Search(new SearchRequest(Query:"默认不检索")).Total==0,"the direct-only synthetic source skips its physical subfolders");
                var manual=store.AddSource(parent.NodeId,hidden,"手动添加 · 子目录",parentSourceId:parent.Id);
                await store.ScanSourceAsync(manual.Id);Call(window,"RebuildTree");
                Check(SourceItem(parent.Id).Items.Count==1&&SourceOf((TreeViewItem)SourceItem(parent.Id).Items[0])?.Id==manual.Id,"manual source appears beneath selected parent");
                var sourceItem=SourceItem(parent.Id);sourceItem.IsSelected=true;
                Check(sourceItem.ContextMenu!.Items.OfType<MenuItem>().Any(m=>m.Header?.ToString()=="在此来源下添加来源文件夹…"),"source context menu has add child source action");
                Check(sourceItem.ContextMenu.Items.OfType<MenuItem>().Where(m=>m.IsCheckable).All(m=>!m.IsChecked),"source context menu starts direct-only and read-only");
                Field<ComboBox>(window,"_scopeMode").SelectedIndex=1;await Query("");
                Check(Total()==parent.FileCount,"selected parent source excludes independent child source");
                Field<ComboBox>(window,"_scopeMode").SelectedIndex=0;await Query("",1);
                Exception? optionError=null;
                var optionTimer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(120)};
                optionTimer.Tick+=(_,_)=>
                {
                    var dialog=window.OwnedWindows.Cast<Window>().FirstOrDefault(w=>w.Title=="添加来源文件夹");
                    if(dialog==null)return;
                    optionTimer.Stop();
                    try
                    {
                        var options = LogicalTreeHelper.GetChildren((DependencyObject)((ScrollViewer)((Grid)dialog.Content).Children[0]).Content).OfType<CheckBox>().ToArray();
                        Check(options.Length==3&&options[0].IsChecked==true&&options.Skip(1).All(option=>option.IsChecked!=true),
                            "add-source dialog defaults folders to recursive with writing and privacy unchecked");
                        dialog.UpdateLayout();var optionContent=(FrameworkElement)dialog.Content;
                        var optionRender=new RenderTargetBitmap((int)optionContent.ActualWidth,(int)optionContent.ActualHeight,96,96,PixelFormats.Pbgra32);optionRender.Render(optionContent);
                        var optionEncoder=new PngBitmapEncoder();optionEncoder.Frames.Add(BitmapFrame.Create(optionRender));using(var output=File.Create(Path.Combine(outputDirectory,"source-options.png")))optionEncoder.Save(output);
                    }
                    catch(Exception ex){optionError=ex;}
                    finally{dialog.DialogResult=false;}
                };
                optionTimer.Start();Check(Call(window,"AskSourceOptions",hidden)==null,"cancel add-source dialog keeps configuration unchanged");
                if(optionError!=null)throw optionError;
                foreach(var item in Field<TreeView>(window,"_tree").Items.OfType<TreeViewItem>()) { item.IsExpanded=true; foreach(var child in item.Items.OfType<TreeViewItem>())child.IsExpanded=true; }
                sourceItem=SourceItem(parent.Id);sourceItem.IsExpanded=true;
                Field<ListView>(window,"_results").SelectedIndex=0;
                await Task.Delay(150);
                await Render("preview.png");
                Check(window.ActualWidth>=1000&&window.ActualHeight>=640,"main window layout rendered");
                window.Width=1000;window.Height=640;await Task.Delay(100);window.UpdateLayout();
                Check(Field<TextBox>(window,"_query").ActualWidth>100,"minimum window search input remains usable with both panels visible");
                await Render("preview-minimum.png");
                Call(window,"SetInspectorVisible",false);
                Call(window,"SetTheme","gray");Call(window,"SetViewMode","compact");Call(window,"SetNavigationVisible",false);
                var reopened=new MainWindow(store,true);
                var reopenedPrefs=Field<UiPreferences>(reopened,"_preferences");
                Check(reopenedPrefs.ThemeId=="gray"&&reopenedPrefs.ViewMode=="compact"&&!reopenedPrefs.NavigationVisible&&!reopenedPrefs.InspectorVisible,"new application window restores theme view and panel preferences");
                reopened.Close();
                await VideoSmokeRunner.Run(window,store,outputDirectory,Check,Render);
                await FileManagementSmoke.Run(window,store,outputDirectory,Check,Render);
                await AudioInboxSmoke.Run(window,outputDirectory,Check);
                await OrganizationSmoke.Run(window,store,outputDirectory,Check,Render);
                await V060Smoke.Run(window,store,outputDirectory,Check,Render);
                await PersonRecognitionSmoke.Run(window,store,outputDirectory,Check);
            }
            catch(Exception ex){error=ex.ToString();}
            File.WriteAllText(Path.Combine(outputDirectory,"UI.json"),JsonSerializer.Serialize(new{status=error is null?"pass":"fail",assertions=checks.Count,checks,timings,error},new JsonSerializerOptions{WriteIndented=true}));
            Environment.ExitCode=error is null?0:1;window.Close();
        };
    }

    private static async Task VerifyCreatedSort(MainWindow window, LibraryStore store, Action<bool, string> check)
    {
        var list = Field<ListView>(window, "_results");
        var sort = Field<ComboBox>(window, "_sort");
        var direction = Field<ComboBox>(window, "_direction");
        async Task Search()
        {
            Field<DispatcherTimer>(window, "_searchDelay").Stop();
            await (Task)Call(window, "SearchAsync", true)!;
            window.UpdateLayout();
        }

        Call(window, "SetViewMode", "list");
        sort.SelectedItem = "创建时间";
        check(sort.SelectedIndex == 3 && direction.SelectedIndex == 1, "created sort defaults to descending in the toolbar");
        await Search();
        var header = ((GridView)list.View).Columns.Select(column => column.Header).OfType<GridViewColumnHeader>()
            .Single(column => Equals(column.Content, "创建时间"));
        IEnumerable<FileItem> Rows() => list.Items.Cast<object>()
            .Select(row => (FileItem)row.GetType().GetProperty("Item")!.GetValue(row)!);
        check(Rows().Select(file => file.Id).SequenceEqual(store.GetAllResults(new(Sort: "created")).Select(file => file.Id)),
            "toolbar created sort applies descending order to the whole view");
        header.RaiseEvent(new RoutedEventArgs(GridViewColumnHeader.ClickEvent));
        await Search();
        check(direction.SelectedIndex == 0 &&
            Rows().Select(file => file.Id).SequenceEqual(store.GetAllResults(new(Sort: "created", SortDescending: false)).Select(file => file.Id)),
            "created column header switches the result order to ascending");
        list.SelectedIndex = 0;
        var row = list.SelectedItem!;
        var createdLabel = (string)row.GetType().GetProperty("CreatedDateLabel")!.GetValue(row)!;
        var tooltip = (string)row.GetType().GetProperty("TileDetails")!.GetValue(row)!;
        var detail = Field<StackPanel>(window, "_detail");
        check(detail.Children.OfType<TextBlock>().Any(text => text.Text == "创建时间") &&
            detail.Children.OfType<TextBlock>().Any(text => text.Text == createdLabel),
            "the detail pane shows the file's local creation time");
        check(Equals(row.GetType().GetProperty("TileDateLabel")!.GetValue(row), createdLabel) &&
            tooltip.Contains("修改时间", StringComparison.Ordinal) && tooltip.Contains("创建时间", StringComparison.Ordinal),
            "created sort shows the creation date on tiles and both timestamps in the tooltip");
        list.UnselectAll();
        sort.SelectedItem = "名称（自然序）";
        await Search();
        Call(window, "SetViewMode", "auto");
    }
}
