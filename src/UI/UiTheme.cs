using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileLibrary.UI;

internal static partial class UiTheme
{
    public static readonly SolidColorBrush Canvas = new();
    public static readonly SolidColorBrush Surface = new();
    public static readonly SolidColorBrush Toolbar = new();
    public static readonly SolidColorBrush Ink = new();
    public static readonly SolidColorBrush Muted = new();
    public static readonly SolidColorBrush Accent = new();
    public static readonly SolidColorBrush Border = new();
    public static readonly SolidColorBrush Hover = new();
    public static readonly SolidColorBrush Selection = new();
    public static readonly SolidColorBrush SelectionBorder = new();
    public static readonly SolidColorBrush Highlight = new();
    public static readonly SolidColorBrush HighlightInk = new();
    public static readonly SolidColorBrush OnAccent = new();
    public static readonly SolidColorBrush AccentText = new();
    public static readonly Brush VideoBadgeSurface = FrozenBrush("#B8111622");
    public static readonly Brush ToastSurface = FrozenBrush("#EA111622");
    private static readonly SolidColorBrush AccentHover = new();
    private static readonly SolidColorBrush AccentPressed = new();
    public const string CanvasTextureKey = "Ui.CanvasTexture";
    private const int TextureSize = 256;
    private static readonly Dictionary<string, Brush> Textures = new(StringComparer.Ordinal);
    public static Brush CanvasTexture { get; private set; } = Canvas;

    public static string CurrentId { get; private set; } = "light";
    private static readonly (string Name, SolidColorBrush Brush)[] Palette =
    [
        (nameof(Canvas), Canvas), (nameof(Surface), Surface), (nameof(Toolbar), Toolbar),
        (nameof(Ink), Ink), (nameof(Muted), Muted), (nameof(Accent), Accent),
        (nameof(Border), Border), (nameof(Hover), Hover), (nameof(Selection), Selection),
        (nameof(SelectionBorder), SelectionBorder), (nameof(Highlight), Highlight), (nameof(HighlightInk), HighlightInk),
        (nameof(OnAccent), OnAccent), (nameof(AccentText), AccentText),
        (nameof(AccentHover), AccentHover), (nameof(AccentPressed), AccentPressed)
    ];
    private static readonly PaletteColor[] Colors = Palette.Select(_ => new PaletteColor()).ToArray();

    static UiTheme()
    {
        // Bound brushes stay mutable when WPF seals a Style or DataTemplate.
        for (int i = 0; i < Palette.Length; i++)
            BindingOperations.SetBinding(Palette[i].Brush, SolidColorBrush.ColorProperty,
                new Binding(nameof(PaletteColor.Value)) { Source = Colors[i], Mode = BindingMode.OneWay });
        Apply("light");
    }

    private sealed class PaletteColor : DependencyObject
    {
        public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(Color), typeof(PaletteColor));
        public Color Value { get => (Color)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    }

    public static void Apply(string id)
    {
        CurrentId = NormalizeId(id);
        // Canvas, surface, toolbar, ink, muted, accent, border, hover, selection, selection border.
        string[] values = CurrentId switch
        {
            "dark"   => ["#12151B", "#1B2028", "#161A22", "#E8ECF2", "#94A0B4", "#3B82F6", "#2B3240", "#242B37", "#1E3354", "#3B82F6"],
            "warm"   => ["#F5F1EA", "#F8F2E7", "#EFE8DA", "#29231E", "#786E65", "#B45309", "#D6C8B4", "#EAE0CE", "#F5E3C8", "#D97706"],
            "sakura" => ["#FAF2F5", "#FCF4F7", "#F6E8EE", "#2D1B22", "#7D616C", "#DB2777", "#E3C6D3", "#F4E0E9", "#FBDCEB", "#F472B6"],
            "forest" => ["#EFF5F3", "#F4FAF8", "#E7F1EE", "#162621", "#566F67", "#0D9488", "#C2D9D2", "#DFECE8", "#D5EFE8", "#2DD4BF"],
            "cyber"  => ["#0D0F18", "#161926", "#111420", "#EAEEFA", "#8E96B2", "#6366F1", "#262B40", "#202538", "#23284D", "#818CF8"],
            _        => ["#F3F5F8", "#F8FAFC", "#EDF1F7", "#18202C", "#5E6B7E", "#0F6CBD", "#CFD7E3", "#E6ECF5", "#E1EEFB", "#74B0E8"]
        };
        for (int i = 0; i < values.Length; i++) Colors[i].Value = Parse(values[i]);
        bool dark = CurrentId is "dark" or "cyber";
        Colors[10].Value = Parse(dark ? "#5C5028" : "#FFF0BB");
        Colors[11].Value = Parse(dark ? "#FFF0B0" : "#5E4300");
        var accent = Colors[5].Value;
        var onAccent = Contrast(accent, System.Windows.Media.Colors.White) >= 4.5
            ? System.Windows.Media.Colors.White : Parse("#050912");
        Colors[12].Value = onAccent;

        var surface = Colors[1].Value;
        var selection = Colors[8].Value;
        var ink = Colors[3].Value;
        var accentText = accent;
        for (int step = 1; Math.Min(Contrast(accentText, surface), Contrast(accentText, selection)) < 4.5 && step <= 10; step++)
            accentText = Mix(accent, ink, step / 10d);
        Colors[13].Value = accentText;

        var accentShift = onAccent.R > 128 ? System.Windows.Media.Colors.Black : System.Windows.Media.Colors.White;
        Colors[14].Value = Mix(accent, accentShift, .08);
        Colors[15].Value = Mix(accent, accentShift, .16);
        CanvasTexture = ResolveCanvasTexture(CurrentId == "gray" ? "light" : CurrentId);
        if (Application.Current is { } app)
        {
            app.Resources[CanvasTextureKey] = CanvasTexture;
            foreach (Window window in app.Windows) SetWindowFrame(window, dark);
        }
    }

    private static Brush FrozenBrush(string value)
    {
        var brush = new SolidColorBrush(Parse(value));
        brush.Freeze();
        return brush;
    }

    private static Brush ResolveCanvasTexture(string id)
    {
        if (Textures.TryGetValue(id, out var texture)) return texture;
        var path = Path.Combine(Path.GetDirectoryName(typeof(UiTheme).Assembly.Location)!, "assets", "themes", id + ".png");
        if (!File.Exists(path)) return Canvas;
        try
        {
            using var stream = File.OpenRead(path);
            var image = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            if (image.PixelWidth != TextureSize || image.PixelHeight != TextureSize) return Canvas;
            image.Freeze();
            var brush = new ImageBrush(image)
            {
                Stretch = Stretch.None, TileMode = TileMode.FlipXY,
                ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, TextureSize, TextureSize)
            };
            brush.Freeze();
            return Textures[id] = brush;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileFormatException or NotSupportedException or COMException)
        {
            System.Diagnostics.Trace.TraceWarning("Theme texture {0}: {1}", id, ex.GetType().Name);
            return Canvas;
        }
    }

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static Color Mix(Color first, Color second, double weight)
    {
        byte Blend(byte a, byte b) => (byte)Math.Round(a * (1 - weight) + b * weight);
        return Color.FromRgb(Blend(first.R, second.R), Blend(first.G, second.G), Blend(first.B, second.B));
    }

    private static double Contrast(Color first, Color second)
    {
        static double Channel(byte channel)
        {
            var value = channel / 255d;
            return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
        }
        static double Luminance(Color color) => .2126 * Channel(color.R) + .7152 * Channel(color.G) + .0722 * Channel(color.B);
        var a = Luminance(first);
        var b = Luminance(second);
        return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
    }

    public static void Install(Window window)
    {
        window.UseLayoutRounding = true;
        window.SnapsToDevicePixels = true;
        TextOptions.SetTextRenderingMode(window, TextRenderingMode.ClearType);
        void SetTextFormatting(double scale) =>
            TextOptions.SetTextFormattingMode(window, scale <= 1.5 ? TextFormattingMode.Display : TextFormattingMode.Ideal);
        SetTextFormatting(VisualTreeHelper.GetDpi(window).DpiScaleX);
        window.SourceInitialized += (_, _) =>
        {
            SetTextFormatting(VisualTreeHelper.GetDpi(window).DpiScaleX);
            SetWindowFrame(window, CurrentId is "dark" or "cyber");
        };
        window.DpiChanged += (_, e) => SetTextFormatting(e.NewDpi.DpiScaleX);
        window.Background = Canvas;
        window.Foreground = Ink;

        var resources = Application.Current.Resources;
        resources[CanvasTextureKey] = CanvasTexture;
        if (resources.Contains("Ui.Accent")) return;
        foreach (var (name, brush) in Palette) resources["Ui." + name] = brush;
        resources["Ui.ControlHeight"] = ControlHeight;
        resources["Ui.ControlRadius"] = new CornerRadius(ControlCornerRadius);
        resources["Ui.ControlPadding"] = ControlPadding;
        resources[SystemColors.WindowBrushKey] = Surface;
        resources[SystemColors.WindowTextBrushKey] = Ink;
        resources[SystemColors.ControlBrushKey] = Toolbar;
        resources[SystemColors.ControlTextBrushKey] = Ink;
        resources[SystemColors.GrayTextBrushKey] = Muted;
        resources[SystemColors.HighlightBrushKey] = Selection;
        resources[SystemColors.HighlightTextBrushKey] = Ink;
        resources[SystemColors.InactiveSelectionHighlightBrushKey] = Selection;
        resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = Ink;
        resources[SystemColors.MenuBrushKey] = Surface;
        resources[SystemColors.MenuTextBrushKey] = Ink;
        resources[typeof(Button)] = ButtonStyle(typeof(Button));
        resources[typeof(ToggleButton)] = ButtonStyle(typeof(ToggleButton));
        resources[typeof(TreeViewItem)] = TreeItemStyle();
        resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/AggregateFileLibrary;component/UI/UiControlStyles.xaml", UriKind.Relative)
        });
    }

    private static void SetWindowFrame(Window window, bool dark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;
        int enabled = dark ? 1 : 0;
        const int immersiveDarkMode = 20, legacyImmersiveDarkMode = 19;
        if (DwmSetWindowAttribute(hwnd, immersiveDarkMode, in enabled, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, legacyImmersiveDarkMode, in enabled, sizeof(int));

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        static int ColorRef(Color color) => color.R | color.G << 8 | color.B << 16;
        int border = ColorRef(Border.Color);
        int caption = ColorRef(Toolbar.Color);
        int text = ColorRef(Ink.Color);
        DwmSetWindowAttribute(hwnd, 34, in border, sizeof(int));
        DwmSetWindowAttribute(hwnd, 35, in caption, sizeof(int));
        DwmSetWindowAttribute(hwnd, 36, in text, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, in int value, int size);


    private static Style ButtonStyle(Type type)
    {
        var style = new Style(type);
        style.Setters.Add(new Setter(FrameworkElement.HeightProperty, ControlHeight));
        style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, ControlHeight));
        style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Center));
        style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(Control.PaddingProperty, ControlPadding));
        style.Setters.Add(new Setter(Control.ForegroundProperty, Ink));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Surface));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, Border));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));

        const string name = "ButtonSurface";
        var frame = new FrameworkElementFactory(typeof(System.Windows.Controls.Border), name);
        frame.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(ControlCornerRadius));
        frame.SetValue(UIElement.SnapsToDevicePixelsProperty, true);
        foreach (var property in new[] { System.Windows.Controls.Border.BackgroundProperty, System.Windows.Controls.Border.BorderBrushProperty,
            System.Windows.Controls.Border.BorderThicknessProperty, System.Windows.Controls.Border.PaddingProperty })
            frame.SetBinding(property, new Binding(property.Name) { RelativeSource = RelativeSource.TemplatedParent });
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);
        presenter.SetBinding(FrameworkElement.HorizontalAlignmentProperty, new Binding(nameof(Control.HorizontalContentAlignment)) { RelativeSource = RelativeSource.TemplatedParent });
        presenter.SetBinding(FrameworkElement.VerticalAlignmentProperty, new Binding(nameof(Control.VerticalContentAlignment)) { RelativeSource = RelativeSource.TemplatedParent });
        frame.AppendChild(presenter);

        var template = new ControlTemplate(type) { VisualTree = frame };
        void State(DependencyProperty property, Brush fill, Brush stroke)
        {
            var trigger = new Trigger { Property = property, Value = true };
            trigger.Setters.Add(new Setter(System.Windows.Controls.Border.BackgroundProperty, fill, name));
            trigger.Setters.Add(new Setter(System.Windows.Controls.Border.BorderBrushProperty, stroke, name));
            template.Triggers.Add(trigger);
        }
        void PrimaryState(DependencyProperty property, Brush fill)
        {
            var trigger = new MultiTrigger();
            trigger.Conditions.Add(new Condition(property, true));
            trigger.Conditions.Add(new Condition(Control.ForegroundProperty, OnAccent));
            trigger.Setters.Add(new Setter(System.Windows.Controls.Border.BackgroundProperty, fill, name));
            trigger.Setters.Add(new Setter(System.Windows.Controls.Border.BorderBrushProperty, fill, name));
            template.Triggers.Add(trigger);
        }
        if (type == typeof(Button))
        {
            var defaultButton = new MultiTrigger();
            defaultButton.Conditions.Add(new Condition(Button.IsDefaultedProperty, true));
            defaultButton.Conditions.Add(new Condition(Control.ForegroundProperty, Ink));
            defaultButton.Setters.Add(new Setter(System.Windows.Controls.Border.BorderBrushProperty, SelectionBorder, name));
            template.Triggers.Add(defaultButton);
        }
        State(UIElement.IsMouseOverProperty, Hover, SelectionBorder);
        if (type == typeof(ToggleButton))
            State(ToggleButton.IsCheckedProperty, Selection, SelectionBorder);
        var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focus.Setters.Add(new Setter(System.Windows.Controls.Border.BorderBrushProperty, Ink, name));
        template.Triggers.Add(focus);
        PrimaryState(UIElement.IsMouseOverProperty, AccentHover);
        State(ButtonBase.IsPressedProperty, Selection, SelectionBorder);
        PrimaryState(ButtonBase.IsPressedProperty, AccentPressed);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, .48, name));
        template.Triggers.Add(disabled);
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }

    private static Style TreeItemStyle()
    {
        var style = new Style(typeof(TreeViewItem));
        style.Setters.Add(new Setter(Control.ForegroundProperty, Ink));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, Border));
        var selected = new MultiDataTrigger();
        selected.Conditions.Add(new Condition(new Binding("IsSelected") { RelativeSource = RelativeSource.Self }, true));
        selected.Conditions.Add(new Condition(new Binding("Tag") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(TreeView), 1) }, true));
        selected.Setters.Add(new Setter(Control.BackgroundProperty, Selection));
        style.Triggers.Add(selected);
        var stack = new FrameworkElementFactory(typeof(StackPanel));
        var header = new FrameworkElementFactory(typeof(DockPanel));
        var expand = new FrameworkElementFactory(typeof(ToggleButton), "Expand");
        expand.SetValue(Control.FocusableProperty, false);
        expand.SetValue(FrameworkElement.WidthProperty, 16d);
        expand.SetValue(DockPanel.DockProperty, Dock.Left);
        expand.SetBinding(ToggleButton.IsCheckedProperty, new Binding("IsExpanded") { RelativeSource = RelativeSource.TemplatedParent, Mode = BindingMode.TwoWay });
        var chevron = new FrameworkElementFactory(typeof(Image), "Chevron");
        chevron.SetValue(Image.SourceProperty, UiIcons.Source("chevron-right", Muted));
        chevron.SetValue(FrameworkElement.WidthProperty, 11d);
        chevron.SetValue(FrameworkElement.HeightProperty, 11d);
        chevron.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        chevron.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        var chevronTemplate = new ControlTemplate(typeof(ToggleButton)) { VisualTree = chevron };
        var expandedChevron = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        expandedChevron.Setters.Add(new Setter(Image.SourceProperty, UiIcons.Source("chevron-down", Muted), "Chevron"));
        chevronTemplate.Triggers.Add(expandedChevron); expand.SetValue(Control.TemplateProperty, chevronTemplate);
        header.AppendChild(expand);
        var labelBorder = new FrameworkElementFactory(typeof(System.Windows.Controls.Border), "LabelBorder");
        labelBorder.SetValue(System.Windows.Controls.Border.PaddingProperty, new Thickness(3, 4, 3, 4));
        labelBorder.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(4));
        labelBorder.SetBinding(System.Windows.Controls.Border.BackgroundProperty, new Binding("Background") { RelativeSource = RelativeSource.TemplatedParent });
        var label = new FrameworkElementFactory(typeof(ContentPresenter), "PART_Header");
        label.SetValue(ContentPresenter.ContentSourceProperty, "Header");
        label.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        labelBorder.AppendChild(label);header.AppendChild(labelBorder);stack.AppendChild(header);
        var children = new FrameworkElementFactory(typeof(ItemsPresenter), "ItemsHost");
        children.SetValue(FrameworkElement.MarginProperty, new Thickness(16, 0, 0, 0));
        stack.AppendChild(children);
        var template = new ControlTemplate(typeof(TreeViewItem)) { VisualTree = stack };
        var labelHover = new MultiTrigger();
        labelHover.Conditions.Add(new Condition { Property = UIElement.IsMouseOverProperty, SourceName = "LabelBorder", Value = true });
        labelHover.Conditions.Add(new Condition { Property = TreeViewItem.IsSelectedProperty, Value = false });
        labelHover.Setters.Add(new Setter(System.Windows.Controls.Border.BackgroundProperty, Hover, "LabelBorder"));
        template.Triggers.Add(labelHover);
        var collapsed = new Trigger { Property = TreeViewItem.IsExpandedProperty, Value = false };
        collapsed.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Collapsed, "ItemsHost")); template.Triggers.Add(collapsed);
        var leaf = new Trigger { Property = ItemsControl.HasItemsProperty, Value = false };
        leaf.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Hidden, "Expand")); template.Triggers.Add(leaf);
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }
}

