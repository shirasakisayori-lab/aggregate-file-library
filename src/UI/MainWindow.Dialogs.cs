using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace FileLibrary.UI;

public sealed partial class MainWindow
{
    private Window FormDialog(string title, double preferredWidth)
    {
        var window = new Window
        {
            Title = title, Width = preferredWidth, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.CanResize, Background = Surface, Foreground = Ink,
            FontFamily = FontFamily, FontSize = FontSize, UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        UiTheme.Install(window);
        ConfigureDialog(window);
        // Work-area dimensions are device pixels; WPF window constraints use owner DIPs.
        Rect WorkArea()
        {
            var handle = new WindowInteropHelper(window).Handle;
            var screen = System.Windows.Forms.Screen.FromHandle(handle != IntPtr.Zero ? handle : new WindowInteropHelper(this).Handle).WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(handle != IntPtr.Zero ? window : this);
            return new Rect(screen.X / dpi.DpiScaleX, screen.Y / dpi.DpiScaleY,
                screen.Width / dpi.DpiScaleX, screen.Height / dpi.DpiScaleY);
        }
        void Constrain()
        {
            var area = WorkArea();
            window.MaxWidth = Math.Max(1, area.Width - 32);
            window.MaxHeight = Math.Max(1, area.Height - 32);
            window.MinWidth = Math.Min(300, window.MaxWidth);
            window.MinHeight = Math.Min(150, window.MaxHeight);
            window.Width = Math.Min(window.Width, window.MaxWidth);
        }
        Constrain();
        window.DpiChanged += (_, _) => Constrain();
        window.ContentRendered += (_, _) =>
        {
            if (!ShowActivated) return;
            var area = WorkArea();
            window.Left = Math.Clamp(window.Left, area.Left, Math.Max(area.Left, area.Right - window.ActualWidth));
            window.Top = Math.Clamp(window.Top, area.Top, Math.Max(area.Top, area.Bottom - window.ActualHeight));
        };
        return window;
    }

    private static TextBlock FormLabel(string value, double size = 13, bool muted = false) => new()
    {
        Text = value, FontSize = size, Foreground = muted ? Muted : Ink,
        TextWrapping = TextWrapping.Wrap
    };

    private static Button FormContent(Window window, UIElement body, string confirm, Action? submit = null, bool showCancel = true)
    {
        var root = new Grid { Margin = new Thickness(20) };
        root.SetResourceReference(Panel.BackgroundProperty, UiTheme.CanvasTextureKey);
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        KeyboardNavigation.SetTabNavigation(root, KeyboardNavigationMode.Cycle);
        var scroll = new ScrollViewer
        {
            Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
        };
        root.Children.Add(scroll);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        if (showCancel)
        {
            var cancel = Button("取消", () => window.DialogResult = false);
            cancel.IsCancel = true;
            cancel.MinWidth = 76;
            actions.Children.Add(cancel);
        }
        var ok = Button(confirm, submit ?? (() => window.DialogResult = true), true);
        ok.IsDefault = showCancel;
        ok.IsCancel = !showCancel;
        ok.MinWidth = 76;
        ok.Margin = new Thickness(0);
        actions.Children.Add(ok);
        Grid.SetRow(actions, 1);
        root.Children.Add(actions);
        window.Content = root;
        return ok;
    }

    private string? AskText(string title, string label, string initial)
    {
        var window = FormDialog(title, 390);
        var panel = new StackPanel();
        panel.Children.Add(FormLabel(label));
        var input = new TextBox { Text = initial, Margin = new Thickness(0, 8, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(input, label);
        panel.Children.Add(input);
        var ok = FormContent(window, panel, "确定");
        void Validate() => ok.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        input.TextChanged += (_, _) => Validate();
        Validate();
        window.Loaded += (_, _) => { if (ShowActivated) { input.Focus(); input.SelectAll(); } };
        return window.ShowDialog() == true ? input.Text.Trim() : null;
    }

    private (string Name, bool Recursive, bool AllowRecycle, bool IsPrivate)? AskSourceOptions(string path)
    {
        var window = FormDialog("添加来源文件夹", 470);
        var panel = new StackPanel();
        var selectedPath = FormLabel("已选文件夹：" + path, 12, muted: true);
        selectedPath.ToolTip = path;
        selectedPath.Margin = new Thickness(0, 0, 0, 12);
        panel.Children.Add(selectedPath);
        panel.Children.Add(FormLabel("显示名称"));
        var name = new TextBox { Text = new DirectoryInfo(path).Name, Margin = new Thickness(0, 7, 0, 12) };
        System.Windows.Automation.AutomationProperties.SetName(name, "显示名称");
        panel.Children.Add(name);
        var recursive = new CheckBox
        {
            Content = FormLabel("包含子文件夹（递归索引）"), IsChecked = new DirectoryInfo(path).Parent != null,
            Margin = new Thickness(0, 0, 0, 9)
        };
        panel.Children.Add(recursive);
        var writable = new CheckBox
        {
            Content = FormLabel("允许移到回收站与文件写入"), Margin = new Thickness(0, 0, 0, 9)
        };
        panel.Children.Add(writable);
        var privateSource = new CheckBox { Content = FormLabel("设为隐私来源（默认不在常规列表与全库搜索中显示）"), IsChecked = _privacyMode, Margin = new Thickness(0,0,0,9) };
        panel.Children.Add(privateSource);
        panel.Children.Add(FormLabel("启用后，可从聚合文件库移动、重命名和回收此来源的文件。", 12, muted: true));
        var ok = FormContent(window, panel, "添加并刷新");
        void Validate() => ok.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
        name.TextChanged += (_, _) => Validate();
        Validate();
        window.Loaded += (_, _) => { if (ShowActivated) { name.Focus(); name.SelectAll(); } };
        return window.ShowDialog() == true ? (name.Text.Trim(), recursive.IsChecked == true, writable.IsChecked == true, privateSource.IsChecked == true) : null;
    }

    private string? AskChoice(string title, IReadOnlyList<string> choices)
    {
        var window = FormDialog(title, 390);
        var combo = new ComboBox { ItemsSource = choices, SelectedIndex = choices.Count > 0 ? 0 : -1 };
        System.Windows.Automation.AutomationProperties.SetName(combo, title);
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding());
        text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        text.SetValue(FrameworkElement.MaxHeightProperty, 58d);
        text.SetBinding(FrameworkElement.ToolTipProperty, new Binding());
        text.SetBinding(FrameworkElement.MaxWidthProperty, new Binding(nameof(ActualWidth))
            { Source = combo, Converter = new ChoiceTextWidth() });
        combo.ItemTemplate = new DataTemplate { VisualTree = text };
        var panel = new StackPanel();
        panel.Children.Add(combo);
        var fullName = FormLabel("", 12, muted: true);
        fullName.Margin = new Thickness(0, 10, 0, 0);
        panel.Children.Add(fullName);
        var ok = FormContent(window, panel, "确定");
        void SelectionChanged()
        {
            ok.IsEnabled = combo.SelectedItem != null;
            fullName.Text = combo.SelectedItem as string ?? "";
            fullName.Visibility = fullName.Text.Length > 80 ? Visibility.Visible : Visibility.Collapsed;
        }
        combo.SelectionChanged += (_, _) => SelectionChanged();
        SelectionChanged();
        window.Loaded += (_, _) => { if (ShowActivated) combo.Focus(); };
        return window.ShowDialog() == true ? combo.SelectedItem as string : null;
    }

    private sealed class ChoiceTextWidth : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => Math.Max(1, (double)value - 44);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
