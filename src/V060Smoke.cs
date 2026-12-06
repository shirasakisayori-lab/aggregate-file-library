using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FileLibrary.Core;
using FileLibrary.UI;

namespace FileLibrary;

internal static class V060Smoke
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task Run(MainWindow window, LibraryStore store, string outputDirectory,
        Action<bool, string> check, Func<string, Task> renderMain)
    {
        object Field(object owner, string name) => owner.GetType().GetField(name, Private)!.GetValue(owner)!;
        object? Call(object owner, string name, params object[] args) => owner.GetType()
            .GetMethods(Private).Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(owner, args);
        async Task Until(Func<bool> ready, string label)
        {
            var watch = Stopwatch.StartNew();
            while (!ready() && watch.Elapsed < TimeSpan.FromSeconds(4)) await Task.Delay(50);
            check(ready(), label);
        }
        async Task Capture(Window dialog, string name)
        {
            await dialog.Dispatcher.InvokeAsync(dialog.UpdateLayout, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var content = (FrameworkElement)dialog.Content;
            check(content.ActualWidth > 0 && content.ActualHeight > 0, name + " has measured content");
            var size = new Size(content.RenderSize.Width + content.Margin.Left + content.Margin.Right,
                content.RenderSize.Height + content.Margin.Top + content.Margin.Bottom);
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
            {
                drawing.DrawRectangle(dialog.Background ?? UiTheme.Surface, null, new Rect(size));
                drawing.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.Fill }, null,
                    new Rect(new Point(content.Margin.Left, content.Margin.Top), content.RenderSize));
            }
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width),
                (int)Math.Ceiling(size.Height), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(outputDirectory, name));
            encoder.Save(file);
        }
        T Control<T>(object owner, string field) where T : class => (T)Field(owner, field);
        Button FindButton(Window dialog, string label) =>
            VisualDescendants<Button>(dialog).Single(button => Equals(button.Content, label));
        bool HasOutlinedButton(Button button) => button.IsVisible &&
            button.Template.FindName("ButtonSurface", button) is Border border &&
            ReferenceEquals(border.Background, UiTheme.Surface) && ReferenceEquals(border.BorderBrush, UiTheme.Border) &&
            border.BorderThickness == new Thickness(1) && border.CornerRadius == new CornerRadius(UiTheme.ControlCornerRadius) &&
            button.Padding == UiTheme.ControlPadding && Math.Abs(button.ActualHeight - UiTheme.ControlHeight) < .5;
        void Place(Window dialog)
        {
            dialog.ShowActivated = false;
            dialog.ShowInTaskbar = false;
            dialog.WindowStartupLocation = WindowStartupLocation.Manual;
            dialog.Left = window.Left + 35;
            dialog.Top = window.Top + 35;
        }

        var demoImages = store.Search(new SearchRequest(Kind: "image", Limit: 100)).Items
            .Where(file => file.Status == "Online" && File.Exists(file.FullPath)).Take(2).ToArray();
        check(demoImages.Length == 2, "synthetic library has indexed images for v0.6.0 UI checks");
        var cache = Control<ThumbnailCache>(window, "_thumbs");
        var filters = Control<System.Windows.Controls.Primitives.ToggleButton>(window, "_advancedFilters");
        filters.IsChecked = true;
        window.UpdateLayout();
        var query = Control<TextBox>(window, "_query");
        var extension = Control<TextBox>(window, "_extension");
        var tag = Control<TextBox>(window, "_tagFilter");
        var sourceFilter = Control<ComboBox>(window, "_source");
        var kind = Control<ComboBox>(window, "_kind");
        check(new FrameworkElement[] { query, extension, tag, kind }.All(element => Math.Abs(element.ActualHeight - 28) <= 1),
            "search and filter controls measure 28 DIP");
        check(Math.Abs(sourceFilter.TranslatePoint(new Point(), window).X - tag.TranslatePoint(new Point(), window).X) <= 1,
            "first input on each advanced-filter row shares a left edge");
        await renderMain("v060-filters.png");
        filters.IsChecked = false;

        var settings = new SettingsWindow(Control<UiPreferences>(window, "_preferences"), cache,
            () => Task.FromResult("unused"), _ => throw new InvalidOperationException("settings save was not requested"),
            privacyPasswordEnabled: false, (_, _) => false, canBackup: true);
        Place(settings);
        try
        {
            settings.Show();
            await Until(() => settings.IsLoaded, "settings window opens offscreen");
            settings.UpdateLayout();
            var buttons = VisualDescendants<Button>(settings).ToArray();
            var cancel = buttons.Single(button => Equals(button.Content, "取消"));
            var save = buttons.Single(button => Equals(button.Content, "保存"));
            check(cancel.IsVisible && save.IsVisible && cancel.ActualHeight >= 28 && save.ActualHeight >= 28,
                "settings has visible 28 DIP actions");
            check(Math.Abs(cancel.TransformToAncestor(settings).Transform(new Point()).Y -
                save.TransformToAncestor(settings).Transform(new Point()).Y) < 2,
                "settings footer actions share an aligned baseline");
            await Capture(settings, "v060-settings.png");
        }
        finally { settings.Close(); }

        var basket = Control<List<FileItem>>(window, "_dropBasket");
        basket.Clear();
        Call(window, "UpdateDropBasket");
        check(Control<FrameworkElement>(window, "_dropBasketBar").Visibility == Visibility.Collapsed,
            "basket empty state is hidden");
        Call(window, "AddToBasket", new object[] { demoImages });
        check(basket.Count == 2 && Control<FrameworkElement>(window, "_dropBasketBar").Visibility == Visibility.Visible,
            "basket shows indexed files after adding them");
        await renderMain("v060-basket-populated.png");
        basket.Clear();
        Call(window, "UpdateDropBasket");
        check(Control<FrameworkElement>(window, "_dropBasketBar").Visibility == Visibility.Collapsed,
            "basket clears without a file write");

        var rowType = typeof(MainWindow).GetNestedType("FileRow", BindingFlags.NonPublic)!;
        var marked = demoImages[0] with { Favorite = true, WatchState = "ToWatch" };
        var row = Activator.CreateInstance(rowType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [marked, false], null)!;
        var details = (string)rowType.GetProperty("TileDetails")!.GetValue(row)!;
        check(details.Contains("收藏") && details.Contains("待看"),
            "gallery details mark favorite and watch state for a synthetic FileItem");
        store.SetFavorite([demoImages[0].FullPath], true);
        store.EditTags([demoImages[0].FullPath], "插画", false);

        var preferences = Control<UiPreferences>(window, "_preferences");
        var local = preferences.AiConnection with
        {
            Options = preferences.AiConnection.Options with { Enabled = true, LocalMode = true, Model = "smoke-model", Visual = false }
        };
        var vocabularyStore = new AiVocabularyStore(store.DataDirectory);
        var customVocabulary = new AiVocabulary([new("自定义维度", ["自定义标签"])], "仅使用示例文件提供的证据。");
        vocabularyStore.Save(customVocabulary);
        var aiService = new SyntheticAiService();
        var ai = new AiAssistantWindow(window, store, cache, local, demoImages, AiSuggestionMode.TagsAndGroup,
            () => aiService);
        Place(ai);
        try
        {
            ai.Show();
            await Until(() => ai.IsLoaded, "AI review window opens offscreen");
            var emptyArtwork = Control<Image>(ai, "_emptyArtwork");
            check(emptyArtwork.IsVisible && emptyArtwork.Source is System.Windows.Media.DrawingImage { Drawing: { } drawing } && !drawing.Bounds.IsEmpty, "source-only empty AI queue displays a vector illustration");
            await Capture(ai, "ui-ai-empty.png");
            var setup = VisualDescendants<Expander>(ai).Single(expander => Equals(expander.Header, "词表与提示词"));
            setup.IsExpanded = true;
            ai.UpdateLayout();
            var presets = VisualDescendants<ComboBox>(ai).Single(combo => AutomationProperties.GetName(combo) == "词表预设");
            var load = FindButton(ai, "载入预设");
            var save = FindButton(ai, "保存词表");
            var generate = Control<Button>(ai, "_generate");
            var terms = Control<TextBox>(ai, "_terms");
            var prompt = Control<TextBox>(ai, "_prompt");
            check(presets.Items.Count == 4 && Equals(presets.SelectedItem, "综合默认") && terms.Text.Contains("自定义标签"),
                "AI preset picker exposes four built-in options and opens saved vocabulary");
            check(new[] { generate, FindButton(ai, "取消"), load, save }.All(HasOutlinedButton),
                "AI editor actions use the themed one-pixel outlines and padding");
            load.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(terms.Text.Contains("厚涂半写实") && terms.Text.Contains("视频题材：") && terms.Text.Contains("真人实拍"),
                "loading the full preset refreshes the grouped vocabulary editor");
            await Capture(ai, "v064-ai-presets.png");
            presets.SelectedItem = "摄影与实拍";
            load.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(terms.Text.Contains("真人实拍") && !terms.Text.Contains("视频题材：") && prompt.Text == customVocabulary.Prompt &&
                vocabularyStore.Load().Dimensions.Single().Name == "自定义维度", "preset load updates the draft and preserves saved words and prompt");
            generate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Control<ListView>(ai, "_results").Items.OfType<AiReviewRow>().Count(row => row.Item.State == "Completed") == 2,
                "synthetic AI service renders two reviewed rows");
            check(!emptyArtwork.IsVisible, "AI empty illustration is hidden when review results are available");
            await Until(() => Control<ComboBox>(ai, "_jobs").SelectedItem is { } choice &&
                (string)choice.GetType().GetProperty("Label")!.GetValue(choice)! is { } label && label.EndsWith("分析结束"),
                "completed AI job label updates from paused state in Chinese");
            check(aiService.Vocabulary?.Dimensions.Any(dimension => dimension.Terms.Contains("真人实拍")) == true &&
                aiService.Evidence.All(evidence => evidence.MediaKind == "image") && aiService.Evidence.Count == 2,
                "generation consumes the unsaved preset and real indexed media type");
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var saved = vocabularyStore.Load();
            check(saved.Prompt == customVocabulary.Prompt && saved.Dimensions[0].Terms.Contains("真人实拍"),
                "save persists the active preset and supplementary prompt");
            var boxes = Control<ListView>(ai, "_results").Items.OfType<AiReviewRow>().ToArray();
            check(boxes[0].Selected == false && boxes[1].Selected == true,
                "NeedsReview is unchecked while ordinary suggestion is selected");
            var apply = Control<Button>(ai, "_apply");
            check(apply.IsEnabled, "AI apply is enabled only after a row is selected");
            setup.IsExpanded = false;
            await Capture(ai, "v060-ai-review.png");
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Control<StackPanel>(ai, "_history").Children.OfType<Border>().Any(),
                "AI apply adds an undoable batch to the synthetic history");
        }
        finally { ai.Close(); }

        var history = new AiAssistantWindow(window, store, cache, local, [], AiSuggestionMode.TagsAndGroup, () => aiService);
        Place(history);
        try
        {
            history.Show();
            await Until(() => history.IsLoaded, "AI history opens without a file selection");
            history.UpdateLayout();
            var tabs = VisualDescendants<TabControl>(history).Single();
            check(tabs.SelectedIndex == 1 && HasOutlinedButton(FindButton(history, "撤销")),
                "empty selection defaults to history with a visible outlined undo action");
            tabs.SelectedIndex = 0;
            history.UpdateLayout();
            var hint = Control<TextBlock>(history, "_emptyHint");
            check(hint.IsVisible && hint.Text.StartsWith("当前未选择文件。", StringComparison.Ordinal) &&
                !Control<Button>(history, "_generate").IsEnabled, "review tab explains the missing selection and disables generation");
            await Capture(history, "v064-ai-empty.png");
        }
        finally { history.Close(); }

        var fixture = Path.Combine(outputDirectory, "v060-similar-fixture");
        Directory.CreateDirectory(fixture);
        var duplicateA = Path.Combine(fixture, "same-a.bmp");
        var duplicateB = Path.Combine(fixture, "same-b.bmp");
        File.Copy(demoImages[0].FullPath, duplicateA, true);
        File.Copy(demoImages[0].FullPath, duplicateB, true);
        FileItem Synthetic(string path, long id) => demoImages[0] with
        {
            Id = id, Name = Path.GetFileName(path), FullPath = path, RelativePath = Path.GetFileName(path),
            Size = new FileInfo(path).Length, ModifiedUtc = File.GetLastWriteTimeUtc(path)
        };
        var invokedRecycle = 0;
        var similar = new SimilarImageWindow(window, [Synthetic(duplicateA, -601), Synthetic(duplicateB, -602)], cache,
            (_, _, _) => { invokedRecycle++; return Task.FromResult<IReadOnlyList<FileWriteResult>?>(null); });
        Place(similar);
        try
        {
            similar.Show();
            await Until(() => Control<StackPanel>(similar, "_results").Children.Count == 1,
                "identical synthetic images form one similar group");
            check(Control<Button>(similar, "_recycleButton").IsEnabled,
                "similar image selection enables recycle confirmation entry");
            await Capture(similar, "v060-similar-images.png");
            Control<Button>(similar, "_recycleButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => invokedRecycle == 1, "synthetic recycle delegate receives selected images without writing");
        }
        finally { similar.Close(); }

        Exception? dialogFailure = null;
        var dialogSeen = false;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        var ticks = 0;
        timer.Tick += async (_, _) =>
        {
            if (++ticks > 80) { timer.Stop(); dialogFailure = new TimeoutException("recycle confirmation did not appear"); return; }
            var dialog = window.OwnedWindows.Cast<Window>().FirstOrDefault(candidate => candidate.Title == "移到回收站" && candidate.IsVisible);
            if (dialog is null) return;
            timer.Stop();
            dialogSeen = true;
            try
            {
                dialog.UpdateLayout();
                var buttons = VisualDescendants<Button>(dialog).ToArray();
                check(buttons.Any(button => Equals(button.Content, "取消") && button.IsVisible),
                    "recycle confirmation exposes cancel action");
                await Capture(dialog, "v060-recycle-confirmation.png");
            }
            catch (Exception ex) { dialogFailure = ex; }
            finally { dialog.DialogResult = false; }
        };
        timer.Start();
        var recycle = (Task<IReadOnlyList<FileWriteResult>?>)Call(window, "RecycleWithConfirmation", window,
            (IReadOnlyList<FileItem>)new[] { demoImages[0] }, false)!;
        await recycle;
        timer.Stop();
        if (dialogFailure is not null) throw dialogFailure;
        check(dialogSeen, "recycle confirmation appeared for indexed synthetic image");
        check(recycle.Result is null && File.Exists(demoImages[0].FullPath),
            "canceled recycle leaves synthetic indexed image in place");

        var scope = Field(window, "_scope");
        Call(window, "OpenSecondaryWindow", scope);
        var secondary = Control<List<MainWindow>>(window, "_secondaryWindows");
        await Until(() => secondary.Count == 1 && secondary[0].IsLoaded, "secondary window opens offscreen");
        check(ReferenceEquals(Field(secondary[0], "_store"), store) && ReferenceEquals(Field(secondary[0], "_thumbs"), cache),
            "secondary window shares library store and thumbnail cache");
        secondary[0].Close();
        check(secondary.Count == 0, "secondary window unregisters on close");
        await V070Smoke.Run(window, store, outputDirectory, check);
    }

    private static IEnumerable<T> VisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in VisualDescendants<T>(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private sealed class SyntheticAiService : IAiSuggestionService
    {
        public AiVocabulary? Vocabulary { get; private set; }
        private readonly List<AiEvidence> evidenceSeen = [];
        public IReadOnlyList<AiEvidence> Evidence => evidenceSeen;
        private int calls;

        public Task<IReadOnlyList<string>> GetModelsAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>(["smoke-model"]);

        public Task<IReadOnlyList<AiSuggestion>> SuggestAsync(AiSuggestionMode mode, AiVocabulary vocabulary,
            IReadOnlyList<string> commonTags, IReadOnlyList<AiEvidence> evidence, CancellationToken token)
        {
            Vocabulary = vocabulary;
            evidenceSeen.AddRange(evidence);
            bool review = Interlocked.Increment(ref calls) == 1;
            return Task.FromResult<IReadOnlyList<AiSuggestion>>
                ([new(1, [review ? "半身像" : "真人实拍"], null, null, "合成审核样例。", review)]);
        }
    }
}
