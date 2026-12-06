using System.Collections.ObjectModel;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FileLibrary.Core;
using FileLibrary.UI;

namespace FileLibrary;

internal static class V070Smoke
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, Private)!.GetValue(owner)!;
    private static object? Call(object owner, string name, params object[] args) => owner.GetType().GetMethods(Private)
        .Single(method => method.Name == name && method.GetParameters().Length == args.Length).Invoke(owner, args);

    internal static async Task Run(MainWindow window, LibraryStore store, string output, Action<bool, string> check)
    {
        async Task Until(Func<bool> condition, string label, int seconds = 8)
        {
            var timer = Stopwatch.StartNew();
            while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(seconds)) await Task.Delay(40);
            check(condition(), label);
        }
        var image = store.Search(new(Kind: "image")).Items.First(file => File.Exists(file.FullPath));
        var fixture = Path.Combine(output, "v070-fixtures"); Directory.CreateDirectory(fixture);
        await CheckV071(window, store, fixture, image, check);
        LocalFastSettings(store, fixture, check);
        var privateRoot = Path.Combine(fixture, "private"); Directory.CreateDirectory(privateRoot);
        File.Copy(image.FullPath, Path.Combine(privateRoot, "私密测试编号_0008.bmp"), true);
        var node = store.AddNode("隔离的隐私测试"); var source = store.AddSource(node.Id, privateRoot);
        await store.ScanSourceAsync(source.Id); store.SetSourcePrivate(source.Id, true);
        store.SetTags(Path.Combine(privateRoot, "私密测试编号_0008.bmp"), "私密唯一词");
        await (Task)Call(window, "SearchAsync", true)!;
        var tree = Field<TreeView>(window, "_tree");
        check(!TreeText(tree).Contains("隔离的隐私测试") && !TreeText(tree).Contains("私密测试"), "normal source tree hides private-only categories and sources");
        Call(window, "SetPrivacyMode", true, false);
        await (Task)Call(window, "SearchAsync", true)!;
        check(Field<bool>(window, "_privacyMode") && Field<TextBlock>(window, "_privacyHeader").IsVisible, "vault header and mode are visible");
        var request = (SearchRequest)Call(window, "Request")!;
        check(request.PrivacyMode && store.Search(request).Items.All(file => file.SourceId == source.Id), "vault request shows private content exclusively");
        Field<ComboBox>(window, "_scopeMode").SelectedIndex = 0;
        await (Task)Call(window, "SearchAsync", true)!;
        check(((SearchRequest)Call(window, "Request")!).PrivacyMode && store.Search((SearchRequest)Call(window, "Request")!).Total == 1,
            "global search retains exclusive vault scope");
        await V070ReviewFixSmoke.Privacy(window,store,source,check);
        window.Hide();
        check(!Field<bool>(window, "_privacyMode") && !((SearchRequest)Call(window, "Request")!).PrivacyMode, "hiding the window immediately returns to normal mode");
        foreach (var historyName in new[] { "_backHistory", "_forwardHistory" })
            check(Field<IList>(window, historyName).Cast<object>().All(location => !((SearchRequest)location.GetType().GetProperty("Request")!.GetValue(location)!).PrivacyMode),
                historyName + " contains no private location after hiding");
        window.Show(); await (Task)Call(window, "SearchAsync", true)!;
        check(!store.GetCommonTags().Contains("私密唯一词") && !TreeText(tree).Contains("私密测试"), "normal view remains isolated after show and delayed refresh");
        check(window.FontSize == 13 && window.UseLayoutRounding && window.SnapsToDevicePixels,
            "main baseline uses13 DIP and pixel-aligned layout");
        var vaultToggle = Field<ToggleButton>(window, "_privacyToggle"); vaultToggle.ApplyTemplate();
        var expectedVaultBackground = vaultToggle.IsChecked == true || vaultToggle.IsPressed ? UiTheme.Selection :
            vaultToggle.IsMouseOver ? UiTheme.Hover : UiTheme.Surface;
        check(vaultToggle.Template.FindName("ButtonSurface", vaultToggle) is Border vaultSurface &&
            vaultSurface.Background is SolidColorBrush fill && fill.Color == expectedVaultBackground.Color &&
            vaultToggle.Foreground is SolidColorBrush ink && ink.Color == UiTheme.Ink.Color &&
            vaultSurface.CornerRadius == new CornerRadius(UiTheme.ControlCornerRadius),
            $"privacy toggle uses theme surface and ink ({UiTheme.CurrentId}, fill {(vaultToggle.Template.FindName("ButtonSurface", vaultToggle) as Border)?.Background}, ink {vaultToggle.Foreground})");
        var rowType = typeof(MainWindow).GetNestedType("FileRow", BindingFlags.NonPublic)!;
        var named = image with { Name = "这是一个二十六到四十二字的中文文件名用于检查尾号与扩展名保留_0042.png", Tags = "一个很长很长很长的标签, 第二个很长的标签" };
        var row = Activator.CreateInstance(rowType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [named, false], null)!;
        var tileName = (string)rowType.GetProperty("TileName")!.GetValue(row)!;
        var meta = (string)rowType.GetProperty("TileMeta")!.GetValue(row)!;
        check(tileName.Contains('…') && tileName.EndsWith("_0042.png"), "wide filename keeps final number and extension through middle ellipsis");
        check(!meta.Contains("标签") && meta.Contains("图片"), "core tile metrics do not prepend long tags");

        await CheckThumbnails(fixture, image, check);

        var queueRoot = Path.Combine(fixture, "queue"); Directory.CreateDirectory(queueRoot);
        for (int i = 0; i < 601; i++) File.WriteAllText(Path.Combine(queueRoot, $"review-{i:D4}.txt"), "synthetic queue sample");
        var queueSource = store.AddSource(node.Id, queueRoot); await store.ScanSourceAsync(queueSource.Id);
        var files = store.GetAllResults(new(SourceId: queueSource.Id));
        var options = new AiServiceOptions(Enabled: true, Model: "virtualization-stub");
        var job = store.CreateAiJob(files, AiSuggestionMode.TagsAndGroup, options, new([new("测试", ["样本"])], ""), []);
        var service = new ReviewService();
        await store.AiJobs.Start(job.Id, false, _ => service, (target, _, token) => Task.FromResult(new AiEvidence(target.File.Name, "", "", "fixture")));
        check(service.Calls == 601 && store.GetAiJob(job.Id) is { Completed: 601 }, "601 review items stage with one-file requests");
        var connection = Field<UiPreferences>(window, "_preferences").AiConnection with { Options = options };
        var dialog = new AiAssistantWindow(window, store, Field<ThumbnailCache>(window, "_thumbs"), connection, [], AiSuggestionMode.TagsAndGroup)
        { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = window.Left + 20, Top = window.Top + 20 };
        try
        {
            dialog.Show(); var tabs = Descendants<TabControl>(dialog).Single(); tabs.SelectedIndex = 0;
            var choices = Field<ComboBox>(dialog, "_jobs"); choices.SelectedIndex = 0;
            dialog.UpdateLayout();
            foreach (var (name, count) in new[] { ("AI 任务操作", 4), ("AI 结果筛选", 6) })
            {
                var rowPanel = Descendants<WrapPanel>(dialog).Single(panel => AutomationProperties.GetName(panel) == name);
                var actions = rowPanel.Children.OfType<Control>().ToArray();
                check(actions.Length == count && actions.All(control => control.IsVisible &&
                    Math.Abs(control.ActualHeight - UiTheme.ControlHeight) < .5 && control.Margin == new Thickness(0, 0, 6, 4)),
                    name + " controls render 28 DIP tall with 6 DIP gaps");
            }
            var list = Field<ListView>(dialog, "_results");
            check(list.Items.Count == 601 && VirtualizingPanel.GetIsVirtualizing(list) && VirtualizingPanel.GetVirtualizationMode(list) == VirtualizationMode.Recycling,
                "601 morning-review rows use recycling virtualization");
            int realized = Enumerable.Range(0, list.Items.Count).Count(index => list.ItemContainerGenerator.ContainerFromIndex(index) is not null);
            check(realized is > 0 and < 100, $"morning-review realizes bounded containers ({realized} / 601)");
            var high = Descendants<Button>(dialog).Single(button => Equals(button.Content, "高置信度（可直接应用）"));
            high.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(list.Items.Count == 301, "review confidence filter shows only unflagged suggestions");
            Descendants<Button>(dialog).Single(button => Equals(button.Content, "全不选")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(!Field<Button>(dialog, "_apply").IsEnabled, "review deselect disables application");
            Descendants<Button>(dialog).Single(button => Equals(button.Content, "全选高置信度项")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(Field<Button>(dialog, "_apply").IsEnabled && Field<ObservableCollection<AiReviewRow>>(dialog, "_reviewRows").Count(item => item.Selected) == 301,
                "review action selects all high-confidence rows independent of realization");
            list.ScrollIntoView(list.Items[^1]); dialog.UpdateLayout();
            await Until(() => list.ItemContainerGenerator.ContainerFromIndex(list.Items.Count - 1) is not null, "last virtual review row can be reached");
            var staged=store.GetAiJobItems(job.Id).First();
            var noTag=new AiReviewRow(staged with {Target=staged.Target with {File=staged.Target.File with {Tags="样本"}}});
            check(!noTag.CanSelect && !noTag.Selected && noTag.StatusText.StartsWith("无需应用"),"review: existing tags are unselected and labeled as no change");
            var noName=new AiReviewRow(staged with {Tags=[],SuggestedName=staged.Target.File.Name});
            check(!noName.CanSelect && !noName.Selected,"review: identical rename is excluded from selectable suggestions");
            var noGroup=new AiReviewRow(staged with {Tags=[],SuggestedGroup="existing",Target=staged.Target with {GroupIds=["g"]}},new Dictionary<string,string>{{"g","existing"}});
            check(!noGroup.CanSelect && !noGroup.Selected,"review: existing group membership is excluded from selectable suggestions");
            var delete = Field<Button>(dialog, "_delete");
            check(delete.IsEnabled, "queue deletion is available for a completed task");
            int visibleSuggestions = list.Items.Count, listedJobs = choices.Items.Count;
            RespondToDeleteDialog(dialog, delete, confirm: false);
            check(store.GetAiJob(job.Id) is not null && list.Items.Count == visibleSuggestions,
                "cancelling the delete confirmation preserves the task and its suggestions");
            RespondToDeleteDialog(dialog, delete, confirm: true);
            await Until(() => Field<string?>(dialog, "_jobId") is null && choices.Items.Count == listedJobs - 1 && list.Items.Count == 0 &&
                !delete.IsEnabled && store.GetAiJob(job.Id) is null, "confirmed deletion clears the persisted task and its WPF selection");
        }
        finally { dialog.Close(); }
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backgroundService = new ReviewService { Hold = hold };
        var backgroundJob = store.CreateAiJob(files.Take(3).ToArray(), AiSuggestionMode.TagsAndGroup, options, new([new("测试", ["样本"])], ""), []);
        var backgroundRun = store.AiJobs.Start(backgroundJob.Id, false, _ => backgroundService,
            (target, _, token) => Task.FromResult(new AiEvidence(target.File.Name, "", "", "fixture")));
        await backgroundService.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var backgroundDialog = new AiAssistantWindow(window, store, Field<ThumbnailCache>(window, "_thumbs"), connection, [], AiSuggestionMode.TagsAndGroup)
        { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = window.Left + 20, Top = window.Top + 20 };
        backgroundDialog.Show(); backgroundDialog.Close();
        check(store.AiJobs.IsRunning, "closing the AI dialog leaves its background queue active");
        var reconnected = new AiAssistantWindow(window,store,Field<ThumbnailCache>(window,"_thumbs"),connection,files.Take(1).ToArray(),AiSuggestionMode.TagsAndGroup)
            {ShowActivated=false,ShowInTaskbar=false};
        reconnected.Show();
        check(Field<string?>(reconnected,"_jobId")==backgroundJob.Id && Field<Button>(reconnected,"_cancel").IsEnabled,
            "review: reopened dialog automatically attaches same-scope running queue and enables pause");
        check(!Field<Button>(reconnected, "_delete").IsEnabled && Equals(Field<Button>(reconnected, "_cancel").Content, "暂停任务"),
            "running task offers pause and disables deletion");
        reconnected.Close();
        Call(window,"SetPrivacyMode",true,false);
        var privateFiles=store.GetAllResults(new(SourceId:source.Id,PrivacyMode:true));
        var otherScope = new AiAssistantWindow(window,store,Field<ThumbnailCache>(window,"_thumbs"),connection,privateFiles,AiSuggestionMode.TagsAndGroup,privacyMode:true)
            {ShowActivated=false,ShowInTaskbar=false};
        otherScope.Show();
        check(Field<string?>(otherScope,"_jobId") is null && !Field<Button>(otherScope,"_generate").IsEnabled,
            "review: other-scope running queue exposes no job content and reserves runner");
        hold.TrySetResult(); await backgroundRun;
        await Until(()=>Field<Button>(otherScope,"_generate").IsEnabled,"review: other-scope completion releases busy state without selecting foreign job");
        check(Field<string?>(otherScope,"_jobId") is null,"review: lifecycle refresh does not select a foreign-scope job");
        otherScope.Close(); Call(window,"SetPrivacyMode",false,false);
        check(store.GetAiJob(backgroundJob.Id) is { Completed: 3 }, "background queue finishes all three files after dialog closes");
        check(AiJobRunner.ActiveSleepGuards == 0, "UI queue run releases its sleep guard");
        store.RemoveSource(source.Id); store.RemoveSource(queueSource.Id); store.RemoveNode(node.Id);
        Call(window, "RebuildTree"); await (Task)Call(window, "SearchAsync", true)!;
    }

    private static void RespondToDeleteDialog(Window owner, Button delete, bool confirm)
    {
        var ownerHandle = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
        var uiThread = GetCurrentThreadId();
        int command = confirm ? 6 : 7; // Win32 message box IDYES and IDNO.
        // A native modal dialog can block DispatcherTimer callbacks on an offscreen owner.
        var response = Task.Run(async () =>
        {
            var deadline = Stopwatch.StartNew();
            do
            {
                bool posted = false;
                EnumThreadWindows(uiThread, (popup, _) =>
                {
                    if (GetWindow(popup, 4) != ownerHandle) return true;
                    var button = GetDlgItem(popup, command);
                    if (button == 0) return true;
                    posted = PostMessageW(popup, 0x0111, (nuint)command, button);
                    return !posted;
                }, 0);
                if (posted) return true;
                await Task.Delay(25).ConfigureAwait(false);
            } while (deadline.Elapsed < TimeSpan.FromSeconds(8));
            return false;
        });
        delete.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!response.GetAwaiter().GetResult()) throw new InvalidOperationException("Delete confirmation was not detected in the smoke window.");
    }

    private delegate bool EnumWindowCallback(nint window, nint state);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint thread, EnumWindowCallback callback, nint state);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetDlgItem(nint dialog, int id);

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);

    private static async Task CheckV071(MainWindow window, LibraryStore store, string fixture, FileItem image, Action<bool, string> check)
    {
        var filters = Field<ToggleButton>(window, "_advancedFilters");
        var hide = Field<CheckBox>(window, "_hideDotfiles");
        var sourceFilter = Field<ComboBox>(window, "_source");
        var secondary = (WrapPanel)sourceFilter.Parent;
        check(secondary.Children.Contains(hide) && secondary.Children.Contains(sourceFilter) &&
            secondary.Children.OfType<Button>().Any(button => Equals(button.Content, "保存智能列表")),
            "v071 source, dotfile filter and smart list action are in More filters");
        var primary = (WrapPanel)Field<ComboBox>(window, "_kind").Parent;
        check(primary.Children.Cast<object>().Take(4).SequenceEqual(new[]
        {
            Field<object>(window, "_kind"), Field<object>(window, "_sort"), Field<object>(window, "_direction"), Field<object>(window, "_favorites")
        }) && primary.Children.Contains(filters), "primary filter row keeps the main filters and More filters together");

        var root = Directory.CreateDirectory(Path.Combine(fixture, "v071")).FullName;
        var visible = Directory.CreateDirectory(Path.Combine(root, "VisibleFolder")).FullName;
        var dotted = Directory.CreateDirectory(Path.Combine(root, ".thumbnails")).FullName;
        File.Copy(image.FullPath, Path.Combine(visible, "v071-preview" + image.Extension), true);
        File.Copy(image.FullPath, Path.Combine(dotted, "v071-hidden" + image.Extension), true);
        File.WriteAllText(Path.Combine(root, ".nomedia"), "");
        var node = store.AddNode("v071共用父分类");
        var source = store.AddSource(node.Id, root, "v071缩略图来源", recursive: true);
        await store.ScanSourceAsync(source.Id);

        var tree = Field<TreeView>(window, "_tree");
        const string privateName = "v071私密空分类";
        Call(window, "SetPrivacyMode", true, false);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        timer.Tick += (_, _) =>
        {
            var dialog = window.OwnedWindows.Cast<Window>().FirstOrDefault(owned => owned.Title == "新建分类");
            if (dialog is null) return;
            timer.Stop();
            Descendants<TextBox>(dialog).Single().Text = privateName;
            Descendants<Button>(dialog).Single(button => button.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        timer.Start();
        try { Call(window, "AddCategory", node.Id); }
        finally { timer.Stop(); }
        check(store.GetNodes().Any(item => item.Name == privateName && item.IsPrivate) &&
            TreeText(tree).Contains(privateName) && TreeText(tree).Contains(node.Name),
            "v071 privacy category dialog creates an empty private node and keeps its ancestor");
        Call(window, "SetPrivacyMode", false, false);
        check(!TreeText(tree).Contains(privateName) && TreeText(tree).Contains(node.Name),
            "v071 normal space hides the empty private child");

        var category = tree.Items.OfType<TreeViewItem>().Single(item =>
            item.Header is StackPanel label && Descendants<TextBlock>(label).Any(text => text.Text == node.Name));
        category.IsExpanded = true;
        var sourceItem = category.Items.OfType<TreeViewItem>().Single();
        check(sourceItem.Header is StackPanel { HorizontalAlignment: HorizontalAlignment.Left }, "v071 source headers stay left-aligned");
        sourceItem.IsSelected = true;
        Call(window, "SetViewMode", "large");
        await (Task)Call(window, "SearchAsync", true)!;
        var folders = Field<WrapPanel>(window, "_subfolderPanel");
        var results = Field<ListView>(window, "_results");
        check(hide.IsChecked == true && results.Items.Count == 1 && folders.Children.Count == 1,
            "v071 defaults hide dotfiles and dotfolders in results and folder cards");
        var watch = Stopwatch.StartNew();
        while (!Descendants<Border>(folders).Any(border => border.Background is ImageBrush) &&
            watch.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(35);
        check(Descendants<Border>(folders).Any(border => border.Background is ImageBrush), "v071 folder card loads its visual cover");

        window.UpdateLayout();
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
        var preview = Descendants<Grid>(results).Single(panel => Equals(panel.Tag, "tile-preview"));
        preview.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
        var popup = Field<Popup>(window, "_tileHoverPopup");
        watch.Restart();
        while (!popup.IsOpen && watch.Elapsed < TimeSpan.FromSeconds(4)) await Task.Delay(35);
        check(popup.IsOpen && popup.Child is Border { Child: StackPanel card } &&
            card.Children.OfType<TextBlock>().Any(text => text.Text.Contains(" × ")), "v071 image hover opens a preview with dimensions");
        preview.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
        check(!popup.IsOpen && popup.Child is null, "v071 leaving the tile clears the hover preview");

        results.SelectedIndex = -1;
        var query = Field<TextBox>(window, "_query");
        var down = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(query), 0, Key.Down)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        query.RaiseEvent(down);
        check(down.Handled && results.SelectedIndex == 0, "v071 Down in the search box enters results");

        hide.IsChecked = false;
        await (Task)Call(window, "SearchAsync", true)!;
        check(results.Items.Count == 3 && folders.Children.Count == 2 &&
            !new UiSettingsStore(store.DataDirectory).Load().HideDotfiles,
            "v071 showing dotfiles updates results, folder cards and persisted preference");
        hide.IsChecked = true;
        Call(window, "SetViewMode", "auto");
        store.RemoveNode(node.Id);
        Call(window, "RebuildTreeForScope", new object[] { null! });
        tree.Items.OfType<TreeViewItem>().First().IsSelected = true;
        await (Task)Call(window, "SearchAsync", true)!;
    }

    private static async Task CheckThumbnails(string fixture, FileItem image, Action<bool, string> check)
    {
        var tool = new BlockingVideoTools(File.ReadAllBytes(image.FullPath));
        var cacheDirectory = Directory.CreateDirectory(Path.Combine(fixture, "thumbnail-cache")).FullName;
        var cache = new ThumbnailCache(cacheDirectory, tool);
        FileItem Video(string name)
        {
            string path = Path.Combine(fixture, name + ".mp4"); File.Copy(image.FullPath, path, true);
            var info = new FileInfo(path);
            return image with { FullPath = path, Name = info.Name, Kind = "video", Extension = ".mp4", Size = info.Length, ModifiedUtc = info.LastWriteTimeUtc,
                Video = new(8, 240, 135, 24, "synthetic", 0, [], []), VideoStatus = "Ready" };
        }
        var cached = Video("cached"); check(await cache.GetAsync(cached) is not null, "video fixture builds an initial disk cover");
        cache.PurgeMemory(); tool.Block = true;
        var first = cache.GetThumbnailForRowAsync(Video("slow-one"), CancellationToken.None);
        var second = cache.GetThumbnailForRowAsync(Video("slow-two"), CancellationToken.None);
        await tool.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var raster = cache.GetThumbnailForRowAsync(image, CancellationToken.None);
        var hit = cache.GetThumbnailForRowAsync(cached, CancellationToken.None);
        check(await raster.WaitAsync(TimeSpan.FromSeconds(3)) is { IsThumbnail: true }, "raster decode completes while both video generators wait");
        check(await hit.WaitAsync(TimeSpan.FromSeconds(3)) is { IsThumbnail: true }, "video disk hit completes while both video generators wait");
        await cache.ClearAllAsync().WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var pending in new[] { first, second })
        {
            bool cancelled = false; try { await pending; } catch (OperationCanceledException) { cancelled = true; }
            check(cancelled, "cache clear cancels active video and rejects late memory insertion");
        }
        check(Field<IDictionary>(cache, "_memory").Count == 0, "cleared thumbnail generation leaves no memory entries");
        var storyDirectory=Directory.CreateDirectory(Path.Combine(cacheDirectory,"thumbnails","video-ai")).FullName;
        var owned=Path.Combine(storyDirectory,new string('a',64)+".jpg");
        var unknown=Path.Combine(storyDirectory,"user-not-a-cache.jpg");
        File.WriteAllBytes(owned,[1,2,3]); File.WriteAllBytes(unknown,[4,5,6]);
        await cache.ClearVideoCacheAsync();
        check(!File.Exists(owned) && File.Exists(unknown),"review: video cache clear includes owned storyboards while preserving unknown files");
    }

    private static void LocalFastSettings(LibraryStore store, string fixture, Action<bool, string> check)
    {
        var preferences = new UiPreferences(Ai: new(new AiServiceOptions(Model: "settings-stub")));
        var cache = new ThumbnailCache(Path.Combine(fixture, "fast-settings-cache"));
        var settings = new SettingsWindow(preferences, cache, () => Task.FromResult("fixture backup"), _ => { },
            privacyPasswordEnabled: false, (_, _) => false, canBackup: true);
        try
        {
            var fast = Field<CheckBox>(settings, "_fastLocal");
            check(fast.IsChecked == true && fast.IsEnabled, "night settings default to the measured reliable fast mode");
            check(Field<ComboBox>(settings, "_outputTokens").SelectedIndex == 1 && Field<ComboBox>(settings, "_requestTimeout").SelectedIndex == 2,
                "night settings default to4096 total tokens and ten minutes");
            Field<RadioButton>(settings, "_external").IsChecked = true;
            check(!fast.IsEnabled && !Field<ComboBox>(settings, "_outputTokens").IsEnabled && !Field<ComboBox>(settings, "_requestTimeout").IsEnabled,
                "external service does not offer the local-only generation controls");
            Field<RadioButton>(settings, "_local").IsChecked = true;
            fast.IsChecked = false;
            Field<ComboBox>(settings, "_outputTokens").SelectedIndex = 2;
            Field<ComboBox>(settings, "_requestTimeout").SelectedIndex = 1;
            var connection = (AiConnectionSettings)Call(settings, "BuildConnection")!;
            check(!connection.Options.LocalFastMode && connection.Options.LocalMaxOutputTokens == 8192 && connection.Options.LocalTimeoutSeconds == 300,
                "settings can select model thinking,8192 output tokens and five minutes");
            var persisted = new UiSettingsStore(Path.Combine(fixture, "fast-settings"));
            persisted.Save(preferences with { Ai = connection });
            check(persisted.Load().AiConnection.Options == connection.Options, "local reasoning/cap/timeout preferences survive settings reload");
        }
        finally { settings.Close(); }
    }

    private sealed class BlockingVideoTools(byte[] bitmap) : IVideoTools
    {
        public bool Block;
        private int blocked;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<VideoProbeResult> ProbeAsync(string path, CancellationToken token = default) => Task.FromResult(new VideoProbeResult("Ready"));
        public async Task<bool> CreateCoverAsync(FileItem file, string destination, double? seconds = null, CancellationToken cancellationToken = default)
        {
            if (Block)
            {
                if (Interlocked.Increment(ref blocked) == 2) Started.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            await File.WriteAllBytesAsync(destination, bitmap, cancellationToken); return true;
        }
    }

    private sealed class ReviewService : IAiSuggestionService
    {
        public int Calls;
        public TaskCompletionSource? Hold;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<string>> GetModelsAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<string>>([]);
        public async Task<IReadOnlyList<AiSuggestion>> SuggestAsync(AiSuggestionMode mode, AiVocabulary vocabulary, IReadOnlyList<string> tags, IReadOnlyList<AiEvidence> evidence, CancellationToken token)
        {
            if (evidence.Count != 1) throw new InvalidOperationException("Expected one evidence per request.");
            int call = Calls++;
            if (call == 0) { Started.TrySetResult(); if (Hold is not null) await Hold.Task.WaitAsync(token); }
            return [new(1, ["样本"], null, null, "合成建议", call % 2 == 1)];
        }
    }
    private static string TreeText(ItemsControl control) => string.Join("|", control.Items.OfType<TreeViewItem>().Select(item => item.Header is StackPanel panel
        ? string.Join("", Descendants<TextBlock>(panel).Select(text => text.Text)) + TreeText(item) : item.Header?.ToString() + TreeText(item)));
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T result) yield return result;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
}
