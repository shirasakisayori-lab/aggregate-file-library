using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using FileLibrary.Core;

internal static class PrivacyEntryAcceptance
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Secret = "temporary-synthetic-password-957!";
    private const string Vault = "synthetic-vault-sentinel";
    private const string Verifier = "privacy-entry-lock.json";

    internal static int Run(string appRoot, string output, string mode, string area, string media)
    {
        Directory.CreateDirectory(output);
        var checks = new List<string>();
        void Check(bool result, string label)
        {
            if (!result) throw new InvalidOperationException(label);
            checks.Add(label);
        }
        int Finish(Exception? error)
        {
            File.WriteAllText(Path.Combine(output, "PRIVACY.json"), JsonSerializer.Serialize(
                new { status = error == null ? "pass" : "fail", mode, assertions = checks.Count, checks, error = error?.ToString() },
                new JsonSerializerOptions { WriteIndented = true }));
            return error == null ? 0 : 1;
        }

        var options = VideoTools.Discover(Path.Combine(appRoot, "tools")) ?? throw new IOException("Bundled FFmpeg missing");
        var data = Path.Combine(area, "data");
        using var tools = new VideoTools(options);
        if (mode == "privacy-fixture")
        {
            try { Seed(area, media, tools, Check).GetAwaiter().GetResult(); return Finish(null); }
            catch (Exception error) { return Finish(error); }
        }

        using var store = new LibraryStore(data, tools);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var assembly = Assembly.LoadFrom(Path.Combine(appRoot, "AggregateFileLibrary.dll"));
        var mainType = assembly.GetType("FileLibrary.UI.MainWindow", true)!;
        app.Dispatcher.BeginInvoke(async () =>
        {
            Exception? failure = null;
            try
            {
                var window = (Window)Activator.CreateInstance(mainType, store, true)!;
                window.ShowActivated = false;
                window.ShowInTaskbar = false;
                window.Width = 1380;
                window.Height = 850;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = -20000;
                window.Top = -20000;
                Call(window, "SetViewMode", "large");
                window.Show();
                await Until(() => Rows(window).Length == 3, "opening the old profile yields three ordinary files");
                Check(Rows(window).All(file => !file.FullPath.Contains(Vault, StringComparison.Ordinal)), "ordinary startup hides the private root and public alias");
                Check(store.GetNodes().Count == 3 && store.GetSources().Count == 3, "all existing categories and sources are retained");
                Check(store.GetSavedSearches().Count == 3 && store.GetGroupMemberships().Count == 8, "existing saved lists and memberships are retained");
                var verifierPath = Path.Combine(data, Verifier);
                var toggle = Field<ToggleButton>(window, "_privacyToggle");
                if (mode == "privacy-rollback")
                {
                    Check(File.Exists(verifierPath), "candidate verifier is still present on rollback");
                    var verifierBytes = File.ReadAllBytes(verifierPath);
                    Toggle(toggle, true);
                    await Until(() => Rows(window).Length == 3 && Rows(window).All(file => file.IsPrivate), "old version can reopen the existing private list");
                    Check(verifierBytes.SequenceEqual(File.ReadAllBytes(verifierPath)), "rollback leaves the candidate verifier intact");
                }
                else
                {
                    Check(!File.Exists(verifierPath), "opening an old profile defaults to no entry password");
                    Check(!File.Exists(Path.Combine(data, "thumbnails", new string('A', 64) + ".png")) &&
                        File.Exists(Path.Combine(data, "thumbnails", "unrelated-note.txt")), "upgrade evicts legacy cache artifacts and keeps unrelated files");
                    await VerifyOrdinary(window, store, output, Check);
                    Toggle(toggle, true);
                    await Until(() => Rows(window).Length == 3 && Rows(window).All(file => file.IsPrivate),
                        "default entry works without a password and opens the existing private list");
                    Check(Field<bool>(window, "_privacyMode"), "default entry switches the active scope");
                    Toggle(toggle, false);
                    await Until(() => Rows(window).Length == 3 && Rows(window).All(file => !file.IsPrivate), "explicit relock returns to the ordinary list");

                    await Settings(window, async settings =>
                    {
                        var option = Descendants<CheckBox>(settings).Single(box => Equals(box.Content, "进入隐私空间时要求密码"));
                        Check(option.IsChecked == false, "settings displays the default-off option");
                        await Modal(settings, "设置隐私空间密码", () => Toggle(option, true), dialog =>
                        {
                            ButtonNamed(dialog, "取消").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                            return Task.CompletedTask;
                        });
                        Check(option.IsChecked == false && !File.Exists(verifierPath), "cancelling setup leaves the option off");
                        await Modal(settings, "设置隐私空间密码", () => Toggle(option, true), async dialog =>
                        {
                            var fields = Descendants<PasswordBox>(dialog).ToArray();
                            fields[0].Password = Secret;
                            fields[1].Password = Secret + "-different";
                            Click(dialog, "确认");
                            await Until(() => HasText(dialog, "不一致"), "mismatched setup confirmation");
                            Check(dialog.IsVisible, "mismatched passwords cannot enable the lock");
                            fields[1].Password = Secret;
                            Click(dialog, "确认");
                            await Until(() => !dialog.IsVisible, "matching password setup completes");
                        });
                        Check(option.IsChecked == true, "confirmed setup enables the entry lock");
                    });

                    string payload = File.ReadAllText(verifierPath);
                    using (var json = JsonDocument.Parse(payload))
                    {
                        var root = json.RootElement;
                        Check(!payload.Contains(Secret, StringComparison.Ordinal) &&
                            root.GetProperty("Iterations").GetInt32() == 600_000 &&
                            root.GetProperty("Algorithm").GetString() == "PBKDF2-HMAC-SHA256" &&
                            root.GetProperty("Salt").GetBytesFromBase64().Length == 16 &&
                            root.GetProperty("Hash").GetBytesFromBase64().Length == 32,
                            "the profile stores a salted, slow verifier without the test password");
                    }

                    await Modal(window, "解锁隐私空间", () => Toggle(toggle, true), async dialog =>
                    {
                        Descendants<PasswordBox>(dialog).Single().Password = Secret + "-wrong";
                        Click(dialog, "解锁");
                        await Until(() => HasText(dialog, "不正确"), "wrong password displays a retry");
                        Check(dialog.IsVisible && !Field<bool>(window, "_privacyMode"), "wrong password keeps the workspace locked");
                        Click(dialog, "取消");
                    });
                    Check(toggle.IsChecked == false && !Field<bool>(window, "_privacyMode"), "cancelling entry restores the locked toggle");

                    await Until(() => ThumbnailRows(window) == 3, "ordinary thumbnails are ready");
                    await Task.Delay(400);
                    var cached = CacheSnapshot(data);
                    await Unlock(window, toggle);
                    await Until(() => Rows(window).Length == 3 && Rows(window).All(file => file.IsPrivate), "correct password reveals the private files");
                    await Until(() => ThumbnailRows(window) == 3, "private image, video and embedded audio cover all render");
                    Check(CacheSnapshot(data).SequenceEqual(cached), "private previews add no ordinary thumbnail files");
                    await AiQueue(window, store.GetAiJobs(true).Single().Id, Check);
                    Check((bool)Call(window, "CanBackupProfile")!, "full backup is available only after private entry");

                    var query = Field<TextBox>(window, "_query");
                    query.Text = "image";
                    await (Task)Call(window, "SearchAsync", true)!;
                    query.Text = "video";
                    await (Task)Call(window, "SearchAsync", true)!;
                    Call(window, "SwitchOrganizationMode", "groups");
                    Check(History(window).Any(location => IsPrivateLocation(location)), "a private in-app navigation history was exercised");
                    window.Hide();
                    await Until(() => !Field<bool>(window, "_privacyMode"), "hiding the owner relocks the private scope");
                    Check(History(window).All(location => !IsPrivateLocation(location)), "relock removes private back/forward history");
                    window.Show();
                    await Until(() => Rows(window).Length == 3 && Rows(window).All(file => !file.IsPrivate), "reopened window returns to ordinary results");
                    await VerifyOrdinary(window, store, output, Check);
                    await Modal(window, "解锁隐私空间", () => Toggle(toggle, true), dialog =>
                    {
                        Click(dialog, "取消");
                        return Task.CompletedTask;
                    });
                    Check(!Field<bool>(window, "_privacyMode") && toggle.IsChecked == false, "reentry after relock prompts again");
                    window.Close();
                    window = (Window)Activator.CreateInstance(mainType, store, true)!;
                    window.ShowActivated = false;
                    window.ShowInTaskbar = false;
                    window.Left = -20000;
                    window.Top = -20000;
                    window.Show();
                    await Settings(window, settings =>
                    {
                        var option = Descendants<CheckBox>(settings).Single(box => Equals(box.Content, "进入隐私空间时要求密码"));
                        Check(option.IsChecked == true && !Field<bool>(window, "_privacyMode"), "a new window reloads the lock as enabled and locked");
                        return Task.CompletedTask;
                    });
                }
                window.Close();
            }
            catch (Exception error) { failure = error; }
            finally { app.Shutdown(Finish(failure)); }
        });
        return app.Run();
    }

    private static async Task Seed(string area, string media, IVideoTools tools, Action<bool, string> check)
    {
        string data = Path.Combine(area, "data");
        if (Directory.Exists(data)) throw new IOException("Use a fresh legacy profile location");
        var ordinary = Path.Combine(area, "ordinary");
        var secret = Path.Combine(ordinary, Vault);
        Directory.CreateDirectory(secret);
        foreach (var (extension, kind) in new[] { (".jpg", "image"), (".mp4", "video"), (".mp3", "audio") })
        {
            var sample = Path.Combine(media, "sample" + extension);
            File.Copy(sample, Path.Combine(ordinary, $"ordinary-{kind}{extension}"));
            File.Copy(sample, Path.Combine(secret, $"{Vault}-{kind}{extension}"));
        }

        using var store = new LibraryStore(data, tools);
        var publicNode = store.AddNode("ordinary-category");
        var aliasNode = store.AddNode("ordinary-alias-category");
        var privateNode = store.AddNode(Vault + "-category", isPrivate: true);
        var source = store.AddSource(publicNode.Id, ordinary, "ordinary-source", recursive: true);
        var alias = store.AddSource(aliasNode.Id, secret, Vault + "-public-alias");
        await store.ScanSourceAsync(source.Id);
        await store.ScanSourceAsync(alias.Id);
        var all = store.GetAllResults(new());
        check(all.Count == 6, "old version indexed six distinct synthetic media files before classification");
        var publicGroup = store.CreateFileGroup("ordinary-mixed-group");
        store.AddToFileGroup(publicGroup.Id, all.Select(file => file.FullPath));
        store.SaveSearch("ordinary-list", new SearchRequest(SourceId: source.Id));
        store.SaveSearch(Vault + "-old-folder-list", new SearchRequest(SourceId: source.Id, FolderRelativePath: Vault));
        var privateSource = store.AddSource(privateNode.Id, secret, Vault + "-source");
        store.SetSourcePrivate(privateSource.Id, true);
        await store.ScanSourceAsync(privateSource.Id);
        var privateFiles = store.GetAllResults(new SearchRequest(PrivacyMode: true));
        check(privateFiles.Count == 3 && store.GetAllResults(new()).Count == 3, "old profile contains both privacy scopes");
        store.SaveSearch(Vault + "-list", new SearchRequest(SourceId: privateSource.Id, PrivacyMode: true));
        var privateGroup = store.CreateFileGroup(Vault + "-group", privacyMode: true);
        store.AddToFileGroup(privateGroup.Id, privateFiles.Take(2).Select(file => file.FullPath));

        var options = new AiServiceOptions(Enabled: true, Model: "isolated-synthetic-queue");
        var vocabulary = new AiVocabulary([new("subject", ["fixture-tag"])], "fixture-prompt");
        store.CreateAiJob(store.GetAllResults(new()).Take(1).ToArray(), AiSuggestionMode.TagsAndGroup, options, vocabulary, []);
        store.CreateAiJob(privateFiles.Take(1).ToArray(), AiSuggestionMode.TagsAndGroup, options, vocabulary, [], privacyMode: true);
        File.WriteAllText(Path.Combine(data, "ui-settings.json"), "{\"ThemeId\":\"warm\",\"ViewMode\":\"large\"}");
        var thumbnails = Path.Combine(data, "thumbnails");
        Directory.CreateDirectory(thumbnails);
        File.Copy(Path.Combine(media, "sample.jpg"), Path.Combine(thumbnails, new string('A', 64) + ".png"));
        File.WriteAllText(Path.Combine(thumbnails, "unrelated-note.txt"), "Synthetic unrelated file");
        check(!File.Exists(Path.Combine(data, Verifier)), "legacy fixture has no verifier");
    }

    private static async Task VerifyOrdinary(Window owner, LibraryStore store, string output, Action<bool, string> check)
    {
        var target = Path.Combine(output, "public-export.json");
        store.GetType().GetMethod("ExportConfig", [typeof(string), typeof(bool)])!.Invoke(store, [target, false]);
        string json = File.ReadAllText(target);
        check(!json.Contains(Vault, StringComparison.Ordinal) &&
            json.Contains("ordinary-mixed-group", StringComparison.Ordinal) &&
            json.Contains("ordinary-list", StringComparison.Ordinal),
            "configuration export includes public records and excludes private paths, alias, groups and lists");
        check(!(bool)Call(owner, "CanBackupProfile")!, "full database export is unavailable while locked");
        var tree = Field<TreeView>(owner, "_tree");
        check(!Descendants<TextBlock>(tree).Any(block => block.Text.Contains(Vault, StringComparison.Ordinal)),
            "private alias and stale saved folder names stay out of the ordinary navigation");
        await Settings(owner, settings =>
        {
            check(Field<Button>(settings, "_backup").Visibility == Visibility.Collapsed,
                "settings hides complete database backup while locked");
            return Task.CompletedTask;
        });
        await AiQueue(owner, store.GetAiJobs().Single().Id, check);
    }

    private static Task Unlock(Window owner, ToggleButton toggle) =>
        Modal(owner, "解锁隐私空间", () => Toggle(toggle, true), async dialog =>
        {
            Descendants<PasswordBox>(dialog).Single().Password = Secret;
            Click(dialog, "解锁");
            await Until(() => !dialog.IsVisible, "correct password closes the unlock dialog");
        });

    private static Task AiQueue(Window owner, string id, Action<bool, string> check) =>
        Modal(owner, "AI 整理建议", () => Call(owner, "OpenAiWindow", Array.Empty<FileItem>(), AiSuggestionMode.TagsAndGroup), dialog =>
        {
            var jobs = Field<ComboBox>(dialog, "_jobs").Items.Cast<object>().ToArray();
            check(jobs.Length == 1 && (string?)jobs[0].GetType().GetProperty("Id")!.GetValue(jobs[0]) == id,
                "AI queue chooser shows only the active scope");
            dialog.Close();
            return Task.CompletedTask;
        });

    private static Task Settings(Window owner, Func<Window, Task> onShow) =>
        Modal(owner, "设置", () => Call(owner, "ShowSettings"), async dialog =>
        {
            await onShow(dialog);
            Click(dialog, "取消");
        });

    private static async Task Modal(Window owner, string title, Action show, Func<Window, Task> onShow)
    {
        var clock = Stopwatch.StartNew();
        Task? interaction = null;
        bool found = false;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) =>
        {
            var dialog = owner.OwnedWindows.Cast<Window>().FirstOrDefault(window => window.Title == title && window.IsLoaded);
            if (dialog is not null)
            {
                found = true;
                timer.Stop();
                interaction = Drive(dialog);
            }
            else if (clock.Elapsed > TimeSpan.FromSeconds(8))
            {
                timer.Stop();
                foreach (Window owned in owner.OwnedWindows.Cast<Window>().ToArray()) owned.Close();
            }
        };
        async Task Drive(Window dialog)
        {
            try { dialog.UpdateLayout(); await onShow(dialog); }
            catch { if (dialog.IsVisible) dialog.Close(); throw; }
        }
        timer.Start();
        try { show(); }
        finally { timer.Stop(); }
        if (!found) throw new InvalidOperationException("Expected modal: " + title);
        if (interaction is not null) await interaction;
    }

    private static async Task Until(Func<bool> condition, string label)
    {
        var started = Stopwatch.StartNew();
        while (!condition())
        {
            if (started.Elapsed > TimeSpan.FromSeconds(7)) throw new TimeoutException(label);
            await Task.Delay(20);
        }
    }

    private static FileItem[] Rows(Window window) => Field<IEnumerable>(window, "_rows").Cast<object>()
        .Select(row => (FileItem)row.GetType().GetProperty("Item")!.GetValue(row)!).ToArray();

    private static int ThumbnailRows(Window window) => Field<IEnumerable>(window, "_rows").Cast<object>()
        .Count(row => row.GetType().GetProperty("HasRealThumbnail")!.GetValue(row) is true);

    private static string[] CacheSnapshot(string data) => Directory.EnumerateFiles(Path.Combine(data, "thumbnails"), "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(data, path)).Order(StringComparer.Ordinal).ToArray();

    private static IEnumerable<object> History(Window window) => Field<IEnumerable>(window, "_backHistory").Cast<object>()
        .Concat(Field<IEnumerable>(window, "_forwardHistory").Cast<object>());

    private static bool IsPrivateLocation(object location) =>
        ((SearchRequest)location.GetType().GetProperty("Request")!.GetValue(location)!).PrivacyMode;

    private static object? Call(Window window, string name, params object[] args) =>
        window.GetType().GetMethod(name, Private)!.Invoke(window, args);

    private static T Field<T>(Window window, string name) => (T)window.GetType().GetField(name, Private)!.GetValue(window)!;

    private static void Toggle(ToggleButton button, bool value)
    {
        button.IsChecked = value;
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static Button ButtonNamed(Window window, string text) => Descendants<Button>(window).First(button =>
        Equals(button.Content, text) || Descendants<TextBlock>(button).Any(block => block.Text == text));

    private static void Click(Window window, string name) => ButtonNamed(window, name).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static bool HasText(Window window, string text) =>
        Descendants<TextBlock>(window).Any(block => block.Text.Contains(text, StringComparison.Ordinal));

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var item = VisualTreeHelper.GetChild(parent, index);
            if (item is T match) yield return match;
            foreach (var nested in Descendants<T>(item)) yield return nested;
        }
    }
}
