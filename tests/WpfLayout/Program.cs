using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ShapePath = System.Windows.Shapes.Path;
using System.Windows.Threading;
using FileLibrary.Core;

internal static class Program
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly List<string> Checks = new();
    private static readonly List<object> Cases = new();
    private static Window Owner = null!;
    private static Type MainType = null!;
    private static string Output = "";
    private static bool Baseline;
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [STAThread]
    private static int Main(string[] args)
    {
        string appRoot = Path.GetFullPath(args[0]);
        Output = Path.GetFullPath(args[1]);
        Baseline = args.Length > 2 && args[2] == "baseline";
        Directory.CreateDirectory(Output);
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            string path = Path.Combine(appRoot, new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };
        if (args.Length > 3 && args[2] == "visual-feedback")
            return VisualFeedbackAcceptance.Run(appRoot, Output, Path.GetFullPath(args[3]));
        if (args.Length > 3 && args[2] == "delete")
            return ResultDeleteAcceptance.Run(appRoot, Output, Path.GetFullPath(args[3]));
        if (args.Length > 2 && args[2] == "thumbnails")
            return ThumbnailBenchmark.Run(appRoot, Output);
        if (args.Length > 3 && args[2] == "exclusions")
            return ExclusionLayoutAcceptance.Run(appRoot, Output, Path.GetFullPath(args[3]));
        if (args.Length > 4 && args[2].StartsWith("privacy", StringComparison.Ordinal))
            return PrivacyEntryAcceptance.Run(appRoot, Output, args[2], Path.GetFullPath(args[3]), Path.GetFullPath(args[4]));
        var foreground = GetForegroundWindow();
        using var store = new LibraryStore(Path.Combine(Output, "data"));
        DemoLibrary.Ensure(store);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        MainType = Assembly.LoadFrom(Path.Combine(appRoot, "AggregateFileLibrary.dll")).GetType("FileLibrary.UI.MainWindow", true)!;
        Owner = (Window)Activator.CreateInstance(MainType, store, true)!;
        Owner.ShowActivated = false;
        Owner.ShowInTaskbar = false;
        Owner.WindowStartupLocation = WindowStartupLocation.Manual;
        Owner.Left = -20000;
        Owner.Top = -20000;
        string? error = null;
        Owner.Loaded += async (_, _) =>
        {
            try
            {
                await Task.Delay(300);
                var query = Field<TextBox>("_query");
                var nativeDpi = VisualTreeHelper.GetDpi(Owner);
                foreach (var size in new[] { (1000d, 640d), (1366d, 768d), (1380d, 850d) })
                {
                    Owner.Width = size.Item1; Owner.Height = size.Item2;
                    Owner.UpdateLayout();
                    query.Text = "搜索示例 Ag 中文日本語 gjpq";
                    Field<DispatcherTimer>("_searchDelay").Stop();
                    await (Task)Call("SearchAsync", true)!;
                    Owner.UpdateLayout();
                    double height = query.ActualHeight;
                    if (!Baseline)
                    {
                        Check(height >= 27 && height <= 31, "compact search is 28 DIPs without fixed text clipping: " + size);
                        Check(query.ActualWidth > 100, "search stays usable at " + size);
                        var host = (ScrollViewer)query.Template.FindName("PART_ContentHost", query);
                        Check(host.ViewportHeight + .5 >= query.GetRectFromCharacterIndex(0).Height, "search glyphs fit inside text viewport: " + size);
                    }
                    try
                    {
                        foreach (double scale in new[] { 1d, 1.25, 1.5, 2 })
                        {
                            if (!Baseline)
                            {
                                SetLayoutDpi(new DpiScale(scale, scale));
                                Check(VisualTreeHelper.GetDpi(query).DpiScaleX == scale,
                                    $"search controls use simulated visual DPI {scale:P0} at {size}");
                                VerifyFilterToolbar();
                                var cancelRefresh = Field<Button>("_cancelRefresh");
                                cancelRefresh.Visibility = Visibility.Visible;
                                Owner.UpdateLayout();
                                try { VerifyFilterToolbar(); }
                                finally { cancelRefresh.Visibility = Visibility.Collapsed; Owner.UpdateLayout(); }
                            }
                            Render(Owner, $"main-{size.Item1}x{size.Item2}-{scale * 100:0}.png", scale);
                        }
                    }
                    finally { if (!Baseline) SetLayoutDpi(nativeDpi); }
                    Cases.Add(new { kind = "search", width = size.Item1, height = size.Item2, searchHeight = height, searchWidth = query.ActualWidth });
                }
                Owner.Width = 1000; Owner.Height = 640;
                if (Baseline)
                {
                    Dialog("AskText", new object[] { "新建分类", "分类名称", "合成分类" }, d => { Render(d, "category-before.png", 1); return false; });
                }
                else
                {
                    VerifyNavigationRows();
                    foreach (string theme in new[] { "light", "dark", "warm", "sakura", "forest", "cyber" })
                        Check(File.Exists(Path.Combine(appRoot, "assets", "themes", theme + ".png")), theme + " texture asset is deployed");
                    foreach (double scale in new[] { 1d, 1.25, 1.5, 2 })
                    {
                        foreach (string title in new[] { "新建分类", "重命名分类", "保存智能分类", "指定封面时间" })
                        {
                            string initial = title == "指定封面时间" ? "90.5" : "长名称 中文日本語 " + new string('名', 200);
                            object? result = Dialog("AskText", new object[] { title, "分类名称", initial }, d =>
                            {
                                Bound(d, scale);
                                VerifyForm(d, title, scale);
                                var input = Descendants<TextBox>(d).Single();
                                Check(input.Text == initial, title + " keeps long initial text");
                                input.Text = "   ";
                                Check(!Confirm(d).IsEnabled, title + " rejects whitespace");
                                input.Text = "  " + initial + "  ";
                                Check(Confirm(d).IsEnabled, title + " enables valid input");
                                if (title == "新建分类") Render(d, $"category-{scale * 100:0}.png", scale);
                                Confirm(d).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                                return true;
                            });
                            Check((string?)result == initial, title + " confirms trimmed value");
                            result = Dialog("AskText", new object[] { title, "分类名称", initial }, d =>
                            {
                                Bound(d, scale);
                                Cancel(d).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); return true;
                            });
                            Check(result == null, title + " repeated opening cancels without returning a value");
                        }
                        string path = Path.Combine(Output, string.Concat(Enumerable.Repeat("合成的长目录 Japanese Name ", 180)));
                        object? options = Dialog("AskSourceOptions", new object[] { path }, d =>
                        {
                            Bound(d, scale); VerifyForm(d, "source-long-path", scale);
                            var sourceFlags = Descendants<CheckBox>(d).ToArray();
                            var recursive = sourceFlags.Single(box => box.Content is TextBlock { Text: "包含子文件夹（递归索引）" });
                            Check(sourceFlags.Length == 3 && recursive.IsChecked == true &&
                                sourceFlags.Where(box => box != recursive).All(box => box.IsChecked == false),
                                "standard source defaults to recursive, read-only and outside the vault");
                            var scroll = Descendants<ScrollViewer>(d).First();
                            Check(scroll.ScrollableHeight > 0, "long source path uses vertical fallback");
                            var input = Descendants<TextBox>(d).Single();
                            input.BringIntoView(); d.UpdateLayout();
                            Check(scroll.VerticalOffset > 0, "source name can be scrolled into view");
                            Render(d, $"source-{scale * 100:0}.png", scale);
                            input.Text = "   "; Check(!Confirm(d).IsEnabled, "source rejects whitespace");
                            input.Text = "  自选显示名  "; recursive.IsChecked = false;
                            Confirm(d).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); return true;
                        });
                        Check(options is ValueTuple<string, bool, bool, bool> tuple && tuple == ("自选显示名", false, false, false),
                            "source returns trimmed name and the chosen recursion, write and privacy flags");
                        Check(Dialog("AskSourceOptions", new object[] { path }, d =>
                            { Cancel(d).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); return true; }) == null, "source repeated cancel has no options");
                        string choice = "很长的目标分类名称 " + new string('类', 300);
                        object? selected = Dialog("AskChoice", new object[] { "选择目标分类", new[] { "普通分类", choice } }, d =>
                        {
                            Bound(d, scale);
                            var combo = Descendants<ComboBox>(d).Single(); combo.SelectedIndex = 1;
                            d.UpdateLayout(); VerifyForm(d, "choice-long-name", scale);
                            Render(d, $"choice-{scale * 100:0}.png", scale);
                            Confirm(d).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); return true;
                        });
                        Check((string?)selected == choice, "choice preserves full selected text");
                        Check(Dialog("AskChoice", new object[] { "选择目标分类", Array.Empty<string>() }, d =>
                        {
                            Check(!Confirm(d).IsEnabled, "empty choices cannot confirm");
                            Cancel(d).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); return true;
                        }) == null, "empty choice cancels");
                    }
                    Call("SetTheme", "missing-theme-for-layout-test");
                    Check(((SolidColorBrush)Owner.Background).Color == Color.FromRgb(243, 245, 248), "unknown theme uses the light canvas");
                    Call("SetTheme", "gray");
                    Dialog("ShowSettings", Array.Empty<object>(), d =>
                    {
                        var choice = (ComboBox)d.GetType().GetField("_theme", Members)!.GetValue(d)!;
                        Check((string?)choice.SelectedValue == "light", "legacy gray opens with light selected");
                        choice.SelectedValue = "dark";
                        d.UpdateLayout(); Owner.UpdateLayout();
                        Check(ThemeId() == "dark" && ((SolidColorBrush)Owner.Background).Color == Color.FromRgb(18, 21, 27),
                            "selecting dark immediately applies to the owner");
                        VerifyNativeFrame(Owner, "dark live owner");
                        VerifyNativeFrame(d, "dark live settings");
                        Check(ReferenceEquals(((DockPanel)d.Content).Background, ThemeTexture()),
                            "selecting dark immediately applies to settings");
                        Cancel(d).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        return true;
                    });
                    Check(ThemeId() == "gray" && ((SolidColorBrush)Owner.Background).Color == Color.FromRgb(243, 245, 248),
                        "cancel restores the original legacy gray theme");
                    Dialog("ShowSettings", Array.Empty<object>(), d =>
                    {
                        var choice = (ComboBox)d.GetType().GetField("_theme", Members)!.GetValue(d)!;
                        Check((string?)choice.SelectedValue == "light", "legacy gray reopens with light selected");
                        Check(d.GetType().GetMethod("BuildConnection", Members)!.Invoke(d, null) != null,
                            "legacy settings produce a valid offline save draft");
                        Confirm(d).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        return true;
                    });
                    Check(ThemeId() == "light" && ((SolidColorBrush)Owner.Background).Color == Color.FromRgb(243, 245, 248),
                        "saving light replaces legacy gray");
                    foreach (var (theme, canvas, surface) in new (string, string?, string?)[]
                    {
                        ("gray", null, null), ("light", "#F3F5F8", "#F8FAFC"), ("warm", "#F5F1EA", "#F8F2E7"),
                        ("sakura", "#FAF2F5", "#FCF4F7"), ("forest", "#EFF5F3", "#F4FAF8"),
                        ("cyber", "#0D0F18", null), ("dark", "#12151B", null)
                    })
                    {
                        Call("SetTheme", theme);
                        if (theme != "gray") VerifyNativeFrame(Owner, theme + " owner");
                        if (canvas != null)
                        {
                            var background = ((SolidColorBrush)Owner.Background).Color;
                            var foregroundColor = ((SolidColorBrush)Owner.Foreground).Color;
                            Check(background == (Color)ColorConverter.ConvertFromString(canvas), theme + " updates the existing main window canvas");
                            Check(Contrast(background, foregroundColor) >= 4.5, theme + " main window text meets 4.5:1 contrast");
                            var ink = ((SolidColorBrush)ThemeType.GetField("Ink")!.GetValue(null)!).Color;
                            foreach (string layer in new[] { "Canvas", "Surface", "Toolbar", "Selection" })
                            {
                                var layerColor = ((SolidColorBrush)ThemeType.GetField(layer)!.GetValue(null)!).Color;
                                Check(Contrast(layerColor, ink) >= 4.5,
                                    $"{theme} {layer} and Ink meet 4.5:1 contrast");
                                if (layer == "Surface" && surface != null)
                                    Check(layerColor == (Color)ColorConverter.ConvertFromString(surface),
                                        theme + " uses the specified light surface");
                            }
                            Check(Owner.Background is SolidColorBrush, theme + " owner retains a solid background");
                            VerifyTexture(theme, background, foregroundColor);
                            VerifyTreeHeaders(theme);
                            Dialog("ShowSettings", Array.Empty<object>(), d =>
                            {
                                VerifyNativeFrame(d, theme + " settings initial");
                                var choice = (ComboBox)d.GetType().GetField("_theme", Members)!.GetValue(d)!;
                                Check(choice.Items.Count == 6 && (string?)choice.SelectedValue == theme,
                                    theme + " is selected among the six appearance options in settings");
                                Check(ReferenceEquals(((DockPanel)d.Content).Background, ThemeTexture()),
                                    theme + " settings canvas shares the active texture");
                                var save = Confirm(d);
                                var surface = save.Template.FindName("ButtonSurface", save) as Border;
                                Check(surface != null && Math.Abs(surface.ActualHeight - 28) < .5 &&
                                    ReferenceEquals(surface.Background, save.FindResource("Ui.Accent")) &&
                                    ReferenceEquals(surface.BorderBrush, save.FindResource("Ui.Accent")),
                                    theme + " save button has a 28-DIP accent surface");
                                if (theme is "light" or "dark") Render(d, $"settings-{theme}.png", 1);
                                if (theme == "dark")
                                {
                                    var model = Descendants<ComboBox>(d).Single(c => c.IsEditable);
                                    var editor = model.Template.FindName("PART_EditableTextBox", model) as TextBox;
                                    Check(editor is { IsVisible: true, IsReadOnly: false },
                                        "the model combo exposes its visible native edit field");
                                    editor!.SelectedText = "layout-check/中文-model";
                                    Check(model.Text == editor.Text && model.Text.Contains("layout-check/中文-model", StringComparison.Ordinal),
                                        "editing the native model field updates the combo value");
                                }
                                var nextTheme = theme == "light" ? "dark" : "light";
                                choice.SelectedValue = nextTheme;
                                d.UpdateLayout(); Owner.UpdateLayout();
                                VerifyNativeFrame(Owner, nextTheme + " live owner");
                                VerifyNativeFrame(d, nextTheme + " live settings");
                                Cancel(d).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                                return true;
                            });
                        }
                        Dialog("AskText", new object[] { "新建分类", "分类名称", "主题核对" }, d =>
                        {
                            if (theme != "gray") VerifyNativeFrame(d, theme + " text dialog");
                            VerifyForm(d, "theme-" + theme, 1); Render(d, "category-" + theme + ".png", 1);
                            Cancel(d).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); return true;
                        });
                    }
                    // Deliberately constrain height beyond normal content size, then resize once.
                    Dialog("AskText", new object[] { "滚动回退", new string('长', 500), "名称" }, d =>
                    {
                        d.MaxHeight = 190; d.UpdateLayout(); VerifyForm(d, "short-work-area", 1);
                        var scroll = Descendants<ScrollViewer>(d).First();
                        Check(scroll.ScrollableHeight > 0, "long prompt scrolls with footer visible");
                        Render(d, "short-work-area.png", 1);
                        d.SizeToContent = SizeToContent.Manual; d.Height = 160; d.UpdateLayout();
                        VerifyForm(d, "user-resized-short", 1);
                        Cancel(d).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); return true;
                    });
                    Check(Dialog("AskText", new object[] { "关闭表单", "名称", "保留" }, d => { d.Close(); return true; }) == null,
                        "window close cancels text without returning edits");
                    Check(Dialog("AskSourceOptions", new object[] { Output }, d => { d.Close(); return true; }) == null,
                        "window close cancels source options");
                    Check(Dialog("AskChoice", new object[] { "取消选择", new[] { "示例一", "示例二" } }, d =>
                        { Cancel(d).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); return true; }) == null,
                        "nonempty repeated choice cancels");
                    Check(store.GetSources().Count == 5, "canceled option forms never register a source");
                    Check(Owner.OwnedWindows.Count == 0, "repeated dialogs leave no owned windows");
                    Check(GetForegroundWindow() != new System.Windows.Interop.WindowInteropHelper(Owner).Handle,
                        "isolated WPF checks never activate their owner window");
                }
            }
            catch (Exception e) { error = e.ToString(); }
            finally { app.Shutdown(); }
        };
        app.Run(Owner);
        File.WriteAllText(Path.Combine(Output, "LAYOUT.json"), JsonSerializer.Serialize(new
        {
            status = error == null ? "pass" : "fail", baseline = Baseline, assertions = Checks.Count,
            nativeDpi = VisualTreeHelper.GetDpi(Owner).PixelsPerInchX,
            foregroundUnchanged = GetForegroundWindow() == foreground,
            coverage = "Inactive offscreen WPF windows, simulated WPF visual DPI, Win11 native caption/text pixels and constrained work-area simulations.",
            untested = new[] { "native DWM border color pixels", "physical Windows 100/125/150/200% display settings", "native Tab/Enter/Esc dispatch on an active desktop", "mixed-DPI monitor moves" },
            checks = Checks, cases = Cases, error
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"{(error == null ? "PASS" : "FAIL")} layout assertions={Checks.Count} output={Output}");
        if (error != null) Console.Error.WriteLine(error);
        return error == null ? 0 : 1;
    }

    private static T Field<T>(string name) => (T)MainType.GetField(name, Members)!.GetValue(Owner)!;
    private static object? Call(string name, params object[] args) => MainType.GetMethods(Members).Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(Owner, args);
    private static void Check(bool condition, string name) { if (!condition) throw new InvalidOperationException(name); Checks.Add(name); }
    private static Type ThemeType => MainType.Assembly.GetType("FileLibrary.UI.UiTheme", true)!;
    private static string ThemeId() => (string)ThemeType.GetProperty("CurrentId")!.GetValue(null)!;
    private static Brush ThemeTexture() => (Brush)ThemeType.GetProperty("CanvasTexture")!.GetValue(null)!;
    private static void SetLayoutDpi(DpiScale dpi)
    {
        VisualTreeHelper.SetRootDpi(Owner, dpi);
        foreach (var element in Descendants<UIElement>(Owner)) element.InvalidateMeasure();
        Owner.InvalidateMeasure();
        Owner.UpdateLayout();
    }
    private static void VerifyNativeFrame(Window window, string label)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        Check(window.WindowStyle == WindowStyle.SingleBorderWindow && !window.AllowsTransparency,
            label + " retains native window chrome");
        var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        Check(hwnd != IntPtr.Zero, label + " has a native HWND");
        Check(GetWindowRect(hwnd, out var rect) && rect.Right > rect.Left && rect.Bottom > rect.Top,
            label + " has a measurable native frame");
        using var bitmap = new System.Drawing.Bitmap(rect.Right - rect.Left, rect.Bottom - rect.Top);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            var hdc = graphics.GetHdc();
            try { Check(PrintWindow(hwnd, hdc, 2), label + " native frame can be captured offscreen"); }
            finally { graphics.ReleaseHdc(hdc); }
        }
        var caption = ((SolidColorBrush)ThemeType.GetField("Toolbar")!.GetValue(null)!).Color;
        var ink = ((SolidColorBrush)ThemeType.GetField("Ink")!.GetValue(null)!).Color;
        int captionRgb = caption.R << 16 | caption.G << 8 | caption.B;
        int inkRgb = ink.R << 16 | ink.G << 8 | ink.B;
        int captionPixels = 0, textPixels = 0;
        int titleHeight = Math.Min(bitmap.Height, (int)Math.Ceiling(36 * VisualTreeHelper.GetDpi(window).DpiScaleY));
        for (int y = 0; y < titleHeight; y++)
            for (int x = 1; x < bitmap.Width - 1; x++)
            {
                int rgb = bitmap.GetPixel(x, y).ToArgb() & 0xFFFFFF;
                if (rgb == captionRgb) captionPixels++;
                if (rgb == inkRgb) textPixels++;
            }
        Check(captionPixels >= bitmap.Width * 5 && textPixels >= 5,
            $"{label} native caption/text pixels match UiTheme.Toolbar/Ink (caption {captionPixels}, text {textPixels})");
        Cases.Add(new { kind = "native-frame", label, theme = ThemeId(), captionPixels, textPixels,
            width = bitmap.Width, height = bitmap.Height });
    }
    private static void VerifyTexture(string theme, Color canvas, Color ink)
    {
        var texture = ThemeTexture();
        Check(texture is ImageBrush, theme + " resolves to an image texture");
        var brush = (ImageBrush)texture;
        Check(brush.TileMode == TileMode.FlipXY && brush.ViewportUnits == BrushMappingMode.Absolute &&
            brush.Viewport == new Rect(0, 0, 256, 256), theme + " uses a 256-DIP mirrored tile");
        Check(brush.ImageSource is BitmapSource { PixelWidth: 256, PixelHeight: 256 }, theme + " source is 256 pixels square");
        var bitmap = new FormatConvertedBitmap((BitmapSource)brush.ImageSource, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        double minimum = double.PositiveInfinity;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            double alpha = pixels[i + 3] / 255d;
            var background = Color.FromRgb(
                (byte)Math.Round(pixels[i + 2] * alpha + canvas.R * (1 - alpha)),
                (byte)Math.Round(pixels[i + 1] * alpha + canvas.G * (1 - alpha)),
                (byte)Math.Round(pixels[i] * alpha + canvas.B * (1 - alpha)));
            minimum = Math.Min(minimum, Contrast(background, ink));
        }
        Check(minimum >= 4.5, $"{theme} texture pixels preserve body contrast (minimum {minimum:F2}:1)");
        Check(ReferenceEquals(Field<ListView>("_results").Background, texture), theme + " results share the active texture");
        Check(ReferenceEquals(((Panel)Owner.Content).Background, texture), theme + " owner content shares the active texture");
        Check(ReferenceEquals(((Border)Field<UIElement>("_navPanel")).Background, texture), theme + " navigation shares the active texture");
    }
    private static void VerifyFilterToolbar()
    {
        var row = Descendants<WrapPanel>(Owner).Single(p => AutomationProperties.GetName(p) == "文件筛选");
        var items = row.Children.OfType<FrameworkElement>().ToArray();
        Check(items.Length > 1 && items.All(item => item.Margin == items[0].Margin) && items[0].Margin.Right >= 5,
            $"file filter row uses the same spacing at width {Owner.Width}");
        var controls = items.OfType<Control>().Where(control => control.IsVisible);
        foreach (var line in controls.GroupBy(control => LayoutInformation.GetLayoutSlot(control).Top))
        {
            double top = line.First().TranslatePoint(new Point(), row).Y;
            Check(line.All(control => Math.Abs(control.ActualHeight - 28) < .5 &&
                Math.Abs(control.TranslatePoint(new Point(), row).Y - top) < .5),
                $"visible file filter controls share 28-DIP height and align at width {Owner.Width}, line {line.Key}");
        }
        foreach (var button in items.OfType<Button>().Where(button => button.IsVisible))
        {
            var surface = button.Template.FindName("ButtonSurface", button) as Border;
            Check(surface != null && Math.Abs(surface.ActualHeight - 28) < .5 &&
                Math.Abs(surface.ActualHeight - button.ActualHeight) < .5,
                $"{AutomationProperties.GetName(button)} has a full-height button surface at width {Owner.Width}");
            var content = Descendants<ContentPresenter>(surface!).Single();
            Check(Math.Abs(content.TranslatePoint(new Point(content.ActualWidth / 2, 0), button).X - button.ActualWidth / 2) < .5,
                $"{AutomationProperties.GetName(button)} content is horizontally centered at width {Owner.Width}");
        }
        var query = Field<TextBox>("_query");
        var kind = Field<ComboBox>("_kind");
        var direction = Field<ComboBox>("_direction");
        var scope = Field<ComboBox>("_scopeMode");
        var view = Field<ComboBox>("_viewChoice");
        var includeSubfolders = Field<CheckBox>("_includeSubfolders");
        var menu = Descendants<Button>(Owner).Single(button => AutomationProperties.GetName(button) == "操作");
        var cancelRefresh = Field<Button>("_cancelRefresh");
        var visible = items.Where(item => item.IsVisible).ToArray();
        Check(visible.Length > 0 && visible.All(item => item.ActualWidth > 0 && item.ActualHeight > 0),
            $"visible filters have measured bounds at width {Owner.Width}");
        Check(items.OfType<Button>().Count(button => button.IsVisible &&
            (button.Content is "全部刷新" || ReferenceEquals(button, cancelRefresh))) == 1,
            $"only one trailing refresh action is visible at width {Owner.Width}");
        foreach (var combo in new[] { kind, direction, scope, view })
        {
            var selected = (ContentPresenter)combo.Template.FindName("Selected", combo);
            var text = new FormattedText((string)combo.SelectedItem, CultureInfo.CurrentUICulture,
                combo.FlowDirection, new Typeface(combo.FontFamily, combo.FontStyle, combo.FontWeight, combo.FontStretch),
                combo.FontSize, combo.Foreground, VisualTreeHelper.GetDpi(combo).PixelsPerDip);
            Check(text.WidthIncludingTrailingWhitespace <= selected.ActualWidth + 2,
                $"{combo.SelectedItem} fits the selected text area without clipping at width {Owner.Width}");
        }
        var searchBox = (Grid)query.Parent;
        var toolbar = (Grid)searchBox.Parent;
        var searchPanel = (StackPanel)toolbar.Parent;
        var center = (Grid)searchPanel.Parent;
        Rect In(FrameworkElement element, Visual ancestor) => element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));
        var search = In(query, searchPanel);
        var filter = In(kind, searchPanel);
        var filterBounds = In(row, searchPanel);
        var scopeBounds = In(scope, searchPanel);
        var includeBounds = In(includeSubfolders, searchPanel);
        var menuBounds = In(menu, searchPanel);
        var viewBounds = In(view, searchPanel);
        Check(Math.Abs(scope.ActualWidth - 100) < .5 && Math.Abs(view.ActualWidth - 100) < .5,
            $"scope and view keep 100-DIP widths at width {Owner.Width}");
        Check(Math.Abs(menu.ActualWidth - 76) < .5 && Math.Abs(includeSubfolders.ActualWidth - 76) < .5,
            $"include-subfolders and actions keep 76-DIP widths at width {Owner.Width}");
        Check(Math.Abs(scopeBounds.Left - includeBounds.Right - 6) <= 1 &&
            Math.Abs(viewBounds.Left - menuBounds.Right - 6) <= 1,
            $"adjacent scope and result actions keep six-DIP gaps at width {Owner.Width}");
        Check(search.Left >= -.5 && search.Right <= searchPanel.ActualWidth + .5 &&
            scopeBounds.Left >= search.Right - .5 && includeBounds.Right <= searchPanel.ActualWidth + .5 &&
            filterBounds.Left >= -.5 && filterBounds.Right <= searchPanel.ActualWidth + .5,
            $"query and filter row fit the search panel at width {Owner.Width}");
        foreach (var item in visible)
        {
            var bounds = In(item, searchPanel);
            Check(bounds.Left >= filterBounds.Left - .5 && bounds.Right <= menuBounds.Left + .5 &&
                bounds.Top >= filterBounds.Top - .5 && bounds.Bottom <= filterBounds.Bottom + .5,
                $"{AutomationProperties.GetName(item)} remains visible without clipping at width {Owner.Width}");
        }
        foreach (var line in visible.GroupBy(item => Math.Round(In(item, searchPanel).Top, 1)))
        {
            var adjacent = line.OrderBy(item => In(item, searchPanel).Left).ToArray();
            for (int i = 1; i < adjacent.Length; i++)
            {
                double gap = In(adjacent[i], searchPanel).Left - In(adjacent[i - 1], searchPanel).Right;
                Check(Math.Abs(gap - 6) <= 1,
                    $"filter controls have a six-DIP adjacent gap ({gap:F2}) at width {Owner.Width}, line {line.Key}");
            }
        }
        if (Owner.Width <= 1000)
            Check(visible.Select(item => Math.Round(In(item, searchPanel).Top, 1)).Distinct().Count() > 1,
                "narrow file filters wrap into visible rows");
        foreach (var button in visible.OfType<Button>().Concat(new[] { menu }))
        {
            var presenter = Descendants<ContentPresenter>(button).Single();
            if (button.Content is string label)
            {
                var text = new FormattedText(label, CultureInfo.CurrentUICulture, button.FlowDirection,
                    new Typeface(button.FontFamily, button.FontStyle, button.FontWeight, button.FontStretch),
                    button.FontSize, button.Foreground, VisualTreeHelper.GetDpi(button).PixelsPerDip);
                Check(text.WidthIncludingTrailingWhitespace <= presenter.ActualWidth + 1,
                    $"{label} remains single line without clipping at width {Owner.Width}");
            }
            else
                Check(Descendants<TextBlock>(presenter).All(text => text.TextWrapping == TextWrapping.NoWrap &&
                    text.ActualWidth >= text.DesiredSize.Width - 1),
                    $"{AutomationProperties.GetName(button)} remains single line without clipping at width {Owner.Width}");
        }
        Check(Math.Abs(search.Left - filter.Left) < .5, $"search and kind share a left edge at width {Owner.Width}");
        Check(Math.Abs(scopeBounds.Left - viewBounds.Left) < .5 &&
            Math.Abs(scopeBounds.Right - viewBounds.Right) < .5,
            $"scope {scopeBounds.Left:F2}–{scopeBounds.Right:F2} and view {viewBounds.Left:F2}–{viewBounds.Right:F2} share both edges at width {Owner.Width}");
        Check(Math.Abs(includeBounds.Left - menuBounds.Left) <= 1 &&
            Math.Abs(includeBounds.Right - menuBounds.Right) <= 1,
            $"include-subfolders and actions share both edges at width {Owner.Width}");
        if (Owner.Width >= 1366)
        {
            var visibleFilters = items.OfType<Control>().Where(control => control.IsVisible).ToArray();
            bool oneLine = visibleFilters.All(control => Math.Abs(In(control, searchPanel).Top - filter.Top) < .5);
            Check(oneLine, oneLine ? $"visible filters stay on one line at width {Owner.Width}" :
                $"visible filters wrapped in {row.ActualWidth:F2} DIP at width {Owner.Width}: " +
                string.Join(", ", visibleFilters.Select(control => $"{control.GetType().Name} {control.DesiredSize.Width:F2}/{control.ActualWidth:F2} at {In(control, searchPanel).Top:F2}")));
            var lastFilter = visible.Last();
            double lastRight = In(lastFilter, searchPanel).Right;
            Check(Math.Abs(search.Right - lastRight) <= 1 &&
                Math.Abs(menuBounds.Left - lastRight - 6) <= 1,
                $"query right {search.Right:F2} and trailing filter right {lastRight:F2} align before the six-DIP actions gap ({menuBounds.Left - lastRight:F2}) at width {Owner.Width}");
            Check(Math.Abs(In(view, searchPanel).Left - In(menu, searchPanel).Right - 6) <= 1,
                $"actions and view have a six-DIP gap at width {Owner.Width}");
        }
        var count = Field<TextBlock>("_count");
        var results = Field<ListView>("_results");
        Check(VisualTreeHelper.GetParent(count) is FrameworkElement footer &&
            Grid.GetRow(footer) > Grid.GetRow((FrameworkElement)VisualTreeHelper.GetParent(results)) &&
            In(count, center).Top >= In(results, center).Bottom - .5,
            $"result count stays in the result footer at width {Owner.Width}");
        Check(Math.Abs(In(searchPanel, center).Top - 10) < .5 && Math.Abs(filter.Top - search.Bottom - 6) < .5,
            $"search keeps 10-DIP top inset and six-DIP row gap at width {Owner.Width}");
        Check(((Border)Field<UIElement>("_navPanel")).Padding.Top == 10 &&
            ((Border)Field<UIElement>("_inspectorPanel")).Padding.Top == 10,
            $"navigation and inspector share the search panel's top inset at width {Owner.Width}");
        foreach (string field in new[] { "_back", "_forward" })
        {
            var button = Field<Button>(field);
            var glyph = (Image)button.Content;
            var glyphBounds = In(glyph, button);
            Check(button.Padding == new Thickness(0) && Math.Abs(button.ActualWidth - 30) < .5 &&
                Math.Abs(button.ActualHeight - 28) < .5 &&
                Math.Abs((glyphBounds.Left + glyphBounds.Right - button.ActualWidth) / 2) < .5,
                $"{AutomationProperties.GetName(button)} centers the glyph in its 30 by 28 DIP button at width {Owner.Width}");
        }
        foreach (var combo in new[] { kind, scope, view })
        {
            var arrow = Descendants<ShapePath>(combo).Single(path => path.Data != null);
            var arrowGrid = (Grid)arrow.Parent;
            double columnWidth = arrowGrid.ColumnDefinitions[Grid.GetColumn(arrow)].ActualWidth;
            double expectedCenter = In(arrowGrid, combo).Right - columnWidth / 2;
            double onePixel = 1 / VisualTreeHelper.GetDpi(combo).DpiScaleX;
            Check(Math.Abs(columnWidth - 26) < .5 &&
                Math.Abs(In(arrow, combo).Left + arrow.ActualWidth / 2 - expectedCenter) <= onePixel,
                $"{combo.Name} dropdown arrow is centered in its 26-DIP column at width {Owner.Width}");
            Check(Math.Abs(In(arrow, combo).Top + arrow.ActualHeight / 2 - combo.ActualHeight / 2) <= onePixel,
                $"{combo.Name} dropdown arrow is vertically centered at width {Owner.Width}");
        }
    }
    private static void VerifyTreeHeaders(string theme)
    {
        var tree = Field<TreeView>("_tree");
        var previousTag = tree.Tag;
        tree.Tag = true;
        tree.UpdateLayout();
        try
        {
            var items = Descendants<TreeViewItem>(tree).Where(item => item.IsVisible).ToArray();
            Check(items.Length > 1 && items.Any(item => item.IsSelected),
                theme + " exposes selected and unselected navigation headers");
            var selection = ((SolidColorBrush)ThemeType.GetField("Selection")!.GetValue(null)!).Color;
            foreach (var item in items)
            {
                var header = (Border)item.Template.FindName("LabelBorder", item);
                var background = header.Background;
                if (item.IsSelected)
                    Check(background is SolidColorBrush brush && brush.Color == selection,
                        $"{theme} selected tree header uses {selection}; rendered {background}");
                else
                    Check(background is SolidColorBrush { Color.A: 0 },
                        theme + " unselected tree header stays transparent");
            }
        }
        finally { tree.Tag = previousTag; }
    }
    private static void VerifyNavigationRows()
    {
        var toggleRow = Descendants<UniformGrid>(Owner).Single(grid => AutomationProperties.GetName(grid) == "导航方式");
        var actionRow = Field<UniformGrid>("_navigationActions");
        var navigation = (FrameworkElement)VisualTreeHelper.GetParent(toggleRow);
        var toggles = toggleRow.Children.OfType<RadioButton>().ToArray();
        foreach (string mode in new[] { "groups", "sources" })
        {
            Call("SwitchOrganizationMode", mode);
            Owner.UpdateLayout();
            var actions = actionRow.Children.OfType<Button>().Where(button => button.IsVisible).ToArray();
            Check(toggles.Length == 2 && actions.Length == 2, mode + " displays two navigation toggles and actions");
            for (int column = 0; column < toggles.Length; column++)
            {
                var toggle = Bounds(toggles[column]);
                var action = Bounds(actions[column]);
                Check(Math.Abs(toggle.Left - action.Left) < .5 && Math.Abs(toggle.Right - action.Right) < .5 &&
                    action.Width > 0 && Math.Abs(action.Height - 28) < .5 && Math.Abs(toggle.Height - 28) < .5,
                    $"{mode} navigation column {column + 1} aligns both rows at 28 DIPs");
            }
            Check(Math.Abs(Bounds(actions[1]).Left - Bounds(actions[0]).Right - 6) < .5, mode + " navigation has a six-DIP column gap");
        }
        Rect Bounds(FrameworkElement item) => item.TransformToAncestor(navigation).TransformBounds(new Rect(item.RenderSize));
    }
    private static double Contrast(Color background, Color foreground)
    {
        double a = Luminance(background);
        double b = Luminance(foreground);
        return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);

        static double Linear(byte value)
        {
            double channel = value / 255d;
            return channel <= .04045 ? channel / 12.92 : Math.Pow((channel + .055) / 1.055, 2.4);
        }
        static double Luminance(Color color) => .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T item) yield return item;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (T child in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    private static Button Confirm(Window dialog) => Descendants<Button>(dialog).Single(b => b.IsDefault);
    private static Button Cancel(Window dialog) => Descendants<Button>(dialog).Single(b => b.IsCancel);
    private static object? Dialog(string method, object[] arguments, Func<Window, bool> inspect)
    {
        Exception? error = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            var dialog = Owner.OwnedWindows.Cast<Window>().FirstOrDefault(w => w.IsVisible);
            if (dialog == null) return;
            timer.Stop();
            try { dialog.UpdateLayout(); inspect(dialog); }
            catch (Exception e) { error = e; }
            finally { if (dialog.IsVisible) dialog.DialogResult = false; }
        };
        timer.Start();
        object? result;
        try { result = Call(method, arguments); }
        finally { timer.Stop(); }
        if (error != null) throw new InvalidOperationException("Dialog check failed: " + method, error);
        return result;
    }
    private static void Bound(Window dialog, double scale)
    {
        dialog.MaxHeight = Math.Min(dialog.MaxHeight, 720 / scale - 32);
        dialog.MaxWidth = Math.Min(dialog.MaxWidth, 1280 / scale - 32);
        dialog.UpdateLayout();
    }
    private static void VerifyForm(Window dialog, string label, double scale)
    {
        var root = (FrameworkElement)dialog.Content;
        dialog.UpdateLayout();
        Check(dialog.SizeToContent != SizeToContent.Manual || label == "user-resized-short", label + " uses content sizing");
        foreach (var button in new[] { Cancel(dialog), Confirm(dialog) })
        {
            var rect = button.TransformToAncestor(root).TransformBounds(new Rect(button.RenderSize));
            Check(rect.Left >= -.5 && rect.Top >= -.5 && rect.Right <= root.ActualWidth + .5 && rect.Bottom <= root.ActualHeight + .5,
                label + " footer fits: " + button.Content);
            Check(button.ActualHeight >= 24 && button.ActualWidth >= 76, label + " footer remains usable");
        }
        Check(KeyboardNavigation.GetTabNavigation(root) == KeyboardNavigationMode.Cycle, label + " cycles focus inside the dialog");
        Check(Cancel(dialog).IsCancel && Confirm(dialog).IsDefault, label + " declares Escape cancel and Enter confirm");
        Check(dialog.ActualHeight <= dialog.MaxHeight + 1, label + " stays inside constrained work-area height");
        Check(!dialog.ShowActivated && GetForegroundWindow() != new System.Windows.Interop.WindowInteropHelper(dialog).Handle,
            label + " never activates the modal test window");
        Cases.Add(new { kind = label, scale, width = dialog.ActualWidth, height = dialog.ActualHeight,
            scrollableHeight = Descendants<ScrollViewer>(dialog).First().ScrollableHeight,
            bottomButtons = Descendants<Button>(dialog).Count(b => b.IsDefault || b.IsCancel) });
    }
    private static void Render(Window dialog, string file, double scale)
    {
        dialog.UpdateLayout();
        var content = (FrameworkElement)dialog.Content;
        var size = new Size(content.ActualWidth + content.Margin.Left + content.Margin.Right,
            content.ActualHeight + content.Margin.Top + content.Margin.Bottom);
        var image = new RenderTargetBitmap((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var context = background.RenderOpen()) context.DrawRectangle(dialog.Background, null, new Rect(size));
        image.Render(background);
        image.Render(content);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(Path.Combine(Output, file)); encoder.Save(stream);
    }
}
