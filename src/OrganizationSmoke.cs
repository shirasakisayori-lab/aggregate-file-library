using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using FileLibrary.Core;
using FileLibrary.UI;

namespace FileLibrary;

internal static class OrganizationSmoke
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(MainWindow w, string name) => (T)typeof(MainWindow).GetField(name, Members)!.GetValue(w)!;
    private static object? Call(MainWindow w, string name, params object[] args) => typeof(MainWindow).GetMethods(Members)
        .Single(method => method.Name == name && method.GetParameters().Length == args.Length).Invoke(w, args);
    private static IEnumerable<TreeViewItem> TreeItems(ItemCollection items)
    {
        foreach (TreeViewItem item in items)
        {
            yield return item;
            foreach (var child in TreeItems(item.Items)) yield return child;
        }
    }
    private static object? Model(TreeViewItem item) => item.Tag?.GetType().GetProperty("Model")!.GetValue(item.Tag);
    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T item) yield return item;
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Visuals<T>(System.Windows.Media.VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    public static async Task Run(MainWindow w, LibraryStore store, string output, Action<bool, string> check, Func<string, Task> render)
    {
        string folder = Path.Combine(output, "organization-fixture");
        Directory.CreateDirectory(folder);
        string[] paths = Enumerable.Range(1, 205).Select(i => Path.Combine(folder, $"Organize-{i}.txt")).ToArray();
        foreach (string path in paths) File.WriteAllText(path, "Synthetic organization fixture " + Path.GetFileName(path));
        var node = store.AddNode("分组验收来源");
        var source = store.AddSource(node.Id, folder, "合成分组文件");
        await store.ScanSourceAsync(source.Id);
        foreach (string path in paths.Take(200)) store.SetTags(path, "Alpha, Blue Sky");
        store.SetTags(paths[200], "Beta");
        var tree = Field<TreeView>(w, "_tree");
        string Mode() => Field<UiPreferences>(w, "_preferences").NavigationMode;
        var tags = Field<TextBox>(w, "_tagFilter");
        var untagged = Field<CheckBox>(w, "_untaggedOnly");
        var query = Field<TextBox>(w, "_query");
        var list = Field<ListView>(w, "_results");
        int Total() => Field<int>(w, "_total");
        SearchRequest Request() => (SearchRequest)Call(w, "Request")!;
        async Task Search()
        {
            Field<DispatcherTimer>(w, "_searchDelay").Stop();
            await (Task)Call(w, "SearchAsync", true)!;
            await w.Dispatcher.InvokeAsync(w.UpdateLayout, DispatcherPriority.ApplicationIdle);
        }
        async Task Wait(Func<bool> condition, string label)
        {
            var clock = Stopwatch.StartNew();
            while (!condition() && clock.Elapsed.TotalSeconds < 8) await Task.Delay(30);
            check(condition(), label);
        }
        void SelectModel(Func<object?, bool> predicate) => TreeItems(tree.Items).Single(item => predicate(Model(item))).IsSelected = true;
        void Dialog(Action launch, Action<Window> inspect)
        {
            Exception? error = null;
            bool used = false;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            timer.Tick += (_, _) =>
            {
                var dialog = w.OwnedWindows.Cast<Window>().FirstOrDefault(window => window.IsVisible);
                if (dialog == null) return;
                timer.Stop(); used = true;
                try { dialog.UpdateLayout(); inspect(dialog); }
                catch (Exception e) { error = e; }
                finally { if (dialog.IsVisible) dialog.DialogResult = false; }
            };
            timer.Start();
            try { launch(); }
            finally { timer.Stop(); }
            if (error != null) throw new InvalidOperationException("Organization form failed", error);
            check(used, "organization action opened its real modal form");
        }
        void Confirm(Window dialog) => Visuals<Button>(dialog).Single(button => button.IsDefault)
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        Call(w, "SetTheme", "light"); Call(w, "SetViewMode", "list");
        Call(w, "SetNavigationVisible", true); Call(w, "SetInspectorVisible", true);
        Call(w, "SwitchOrganizationMode", "sources");
        Call(w, "ClearFilters"); query.Clear(); Call(w, "RebuildTree");
        SelectModel(model => model is SourceRoot item && item.Id == source.Id);
        await Search();
        check(Total() == 205 && Request().SourceId == source.Id, "source mode queries the synthetic source");

        Dialog(() => Call(w, "CreateGroup"), dialog =>
        {
            Visuals<TextBox>(dialog).Single().Text = "旅行候选 · 手动分组";
            Confirm(dialog);
        });
        await Wait(() => !Field<bool>(w, "_organizationBusy") && Request().GroupId != null && Total() == 0,
            "group creation finishes and presents the empty group query");
        var group = store.GetFileGroups().Single(item => item.Name == "旅行候选 · 手动分组");
        check(Mode() == "groups" && Request().GroupId == group.Id && Total() == 0, "new manual group starts empty without copying files");
        check(Visuals<TextBlock>(Field<StackPanel>(w, "_welcome")).Any(text => text.Text.Contains("加入分组", StringComparison.Ordinal)),
            "empty manual group explains how to add existing files");
        Call(w, "SwitchOrganizationMode", "sources"); await Search();
        check(Request().SourceId == source.Id && Total() == 205, "switching back restores the previous source");
        Call(w, "SelectAllResults");
        check(list.SelectedItems.Count == 205, "select all covers the entire source in the visible result collection");
        var selected = (IReadOnlyList<FileItem>)Call(w, "SelectedFiles")!;
        var menu = new ContextMenu(); Call(w, "PopulateFileMenu", menu, selected);
        Dialog(() => menu.Items.OfType<MenuItem>().Single(item => item.Header?.ToString() == "加入分组…")
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)), dialog =>
        {
            var choice = Visuals<ComboBox>(dialog).Single();
            choice.SelectedItem = group.Name; Confirm(dialog);
        });
        await Wait(() => !Field<bool>(w, "_organizationBusy") && store.GetFileGroups().Single(item => item.Id == group.Id).FileCount == 205,
            "file action adds all 205 selected results to a manual group");
        Call(w, "SwitchOrganizationMode", "groups"); await Search();
        check(Request().GroupId == group.Id && Total() == 205, "group mode restores manual group and complete count");
        check(list.Items.Count == 205, "manual group displays every member");

        query.Text = "Organize"; tags.Text = "ALPHA;Blue Sky"; await Search();
        check(Request().GroupId == group.Id && Total() == 200, "typing and exact tag AND stay inside the group");
        Field<ToggleButton>(w, "_advancedFilters").IsChecked = true;
        w.Width = 1000; w.Height = 640; w.UpdateLayout();
        check(Field<TextBox>(w, "_query").ActualWidth > 100 && Math.Abs(Field<TextBox>(w, "_query").ActualHeight - 28) < 1,
            "group/tag minimum layout retains compact usable search");
        await render("organization-minimum.png");
        w.Width = 1380; w.Height = 850; w.UpdateLayout();
        await render("organization-wide.png");

        Dialog(() => Call(w, "SaveSmartSearch"), dialog =>
        {
            Visuals<TextBox>(dialog).Single().Text = "旅行候选 · 智能列表"; Confirm(dialog);
        });
        await Wait(() => !Field<bool>(w, "_organizationBusy") && store.GetSavedSearches().Any(item => item.Name == "旅行候选 · 智能列表"),
            "smart list save completes through the shared query implementation");
        var smart = store.GetSavedSearches().Single(item => item.Name == "旅行候选 · 智能列表");
        check(smart.Request.GroupId == group.Id && smart.Request.TagFilter == "ALPHA;Blue Sky", "smart list stores group and exact tag conditions");
        Call(w, "ClearFilters"); await Search();
        check(Request().GroupId == group.Id && Total() == 205 && tags.Text == "" && untagged.IsChecked == false,
            "clear filters removes tag conditions while keeping current group");
        untagged.IsChecked = true; await Search();
        check(Total() == 4, "untagged filter finds four unorganized group files");
        SelectModel(model => model is SavedSearch item && item.Id == smart.Id); await Search();
        check(Total() == 200 && tags.Text == "ALPHA;Blue Sky" && untagged.IsChecked == false, "smart list reapplies complete saved filter state");
        Call(w, "SwitchOrganizationMode", "sources"); tags.Clear(); await Search();
        check(Request().SourceId == source.Id && Total() == 205, "source switch and edited filters produce current source results");
        await (Task)Call(w, "NavigateHistory", true)!; await Search();
        check(Mode() == "groups" && Request().GroupId == group.Id && tags.Text == "ALPHA;Blue Sky" && Total() == 200,
            "back navigation restores group mode and saved exact tags");
        await (Task)Call(w, "NavigateHistory", false)!; await Search();
        check(Mode() == "sources" && Request().SourceId == source.Id && tags.Text == "" && Total() == 205,
            "forward navigation restores edited source query");
        Call(w, "SwitchOrganizationMode", "groups"); SelectModel(model => model is SavedSearch item && item.Id == smart.Id); await Search();
        var reopened = new MainWindow(store, true) { ShowActivated = false, ShowInTaskbar = false };
        check(Field<UiPreferences>(reopened, "_preferences").NavigationMode == "groups", "navigation mode persists for the same data directory");
        reopened.Close();

        Call(w, "ClearFilters"); query.Clear(); await Search();
        SelectModel(model => model is FileGroup item && item.Id == group.Id); await Search();
        list.SelectedIndex = 0;
        var first = ((IReadOnlyList<FileItem>)Call(w, "SelectedFiles")!).Single();
        menu = new ContextMenu(); Call(w, "PopulateFileMenu", menu, new[] { first });
        menu.Items.OfType<MenuItem>().Single(item => item.Header?.ToString() == "从当前分组移除")
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Wait(() => !Field<bool>(w, "_organizationBusy") && Total() == 204, "group file action removes only one association");
        check(File.Exists(first.FullPath), "group removal leaves the original file available");
        store.AddToFileGroup(group.Id, [first.FullPath]); Call(w, "RebuildTree"); await Search();
        Call(w, "SwitchOrganizationMode", "sources"); await Search();
        store.RemoveFileGroup(group.Id); Call(w, "RebuildTree"); await Search();
        await (Task)Call(w, "NavigateHistory", true)!; await Search();
        check(Request().GroupId == group.Id && Total() == 0, "back navigation to a deleted manual group keeps the missing group identity");
        var report = await store.ScanSourceAsync(source.Id); w.NotifyBackgroundScan(report); await Search();
        check(Request().GroupId == group.Id && Total() == 0, "background refresh preserves a deleted manual history scope");
        SelectModel(model => model is SavedSearch item && item.Id == smart.Id); await Search();
        check(Request().GroupId == group.Id && Total() == 0, "smart list referencing removed group stays empty");
        w.NotifyBackgroundScan(report); await Search();
        check(Request().GroupId == group.Id && Total() == 0, "background reconciliation never broadens a removed-group smart query");
        check(Field<TextBlock>(w, "_scopeHint").Text.Contains("已移除", StringComparison.Ordinal), "missing group is explained in the scope hint");
        check(paths.All(path => File.ReadAllText(path).StartsWith("Synthetic organization fixture ", StringComparison.Ordinal)),
            "all group and tag workflows keep original synthetic bytes");
        await render("organization-deleted-group.png");
        Call(w, "SwitchOrganizationMode", "sources"); Call(w, "ClearFilters"); query.Clear(); await Search();
        await CheckSavedSortRoundTrip(output, check);
    }

    private static async Task CheckSavedSortRoundTrip(string output, Action<bool, string> check)
    {
        string area = Path.Combine(output, "organization-sort-history");
        string files = Path.Combine(area, "files"); Directory.CreateDirectory(files);
        foreach (string name in new[] { "Sort-1.txt", "Sort-2.txt", "Sort-3.txt" }) File.WriteAllText(Path.Combine(files, name), "Synthetic saved sort regression");
        using var store = new LibraryStore(Path.Combine(area, "data"));
        var source = store.AddSource(store.AddNode("Sort source").Id, files);
        await store.ScanSourceAsync(source.Id);
        var group = store.CreateFileGroup("Sort group");
        store.AddToFileGroup(group.Id, Directory.GetFiles(files));
        var saved = store.SaveSearch("Saved name order", new SearchRequest(Query: "Sort", GroupId: group.Id, Sort: "name"));
        var window = new MainWindow(store, true)
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000
        };
        try
        {
            window.Show();
            async Task Search()
            {
                Field<DispatcherTimer>(window, "_searchDelay").Stop();
                await (Task)Call(window, "SearchAsync", true)!;
                await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            }
            await Search();
            string Mode() => Field<UiPreferences>(window, "_preferences").NavigationMode;
            Call(window, "SwitchOrganizationMode", "groups"); await Search();
            var tree = Field<TreeView>(window, "_tree");
            TreeItems(tree.Items).Single(item => Model(item) is SavedSearch value && value.Id == saved.Id).IsSelected = true;
            await Search();
            Call(window, "SwitchOrganizationMode", "sources"); await Search();
            for (int step = 0; step < 3; step++) { await (Task)Call(window, "NavigateHistory", true)!; await Search(); }
            check(Mode() == "sources" && Field<bool>(window, "_sortFollowsQuery"), "history returns to the original automatic source sorting state");
            Call(window, "SwitchOrganizationMode", "groups"); await Search();
            var request = (SearchRequest)Call(window, "Request")!;
            check(request.GroupId == group.Id && request.Sort == "name", "switching modes restores the saved smart list name order");
            Field<TextBox>(window, "_query").Text = "Sort-1"; await Search();
            request = (SearchRequest)Call(window, "Request")!;
            check(request.Sort == "name" && Field<int>(window, "_total") == 1,
                "editing a restored smart list query keeps its explicit saved sorting");
        }
        finally { window.Close(); }
    }
}
