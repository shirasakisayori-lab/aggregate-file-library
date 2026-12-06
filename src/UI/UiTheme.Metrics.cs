using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace FileLibrary.UI;

internal static partial class UiTheme
{
    public const double ControlHeight = 28;
    public const double ControlCornerRadius = 6;
    public static readonly Thickness ControlPadding = new(10, 2, 10, 2);
    public static readonly Thickness ToolbarItemMargin = new(0, 0, 6, 6);
    public static readonly Thickness InlineItemMargin = new(0, 0, 6, 0);

    public static IReadOnlyList<(string Id, string Label)> Themes { get; } =
    [
        ("light", "云母浅灰"),
        ("dark", "极夜深邃"),
        ("warm", "宣纸暖白"),
        ("sakura", "樱粉物语"),
        ("forest", "松霜森绿"),
        ("cyber", "深海霓虹")
    ];

    public static string NormalizeId(string? id) =>
        id is "light" or "gray" or "dark" or "warm" or "sakura" or "forest" or "cyber" ? id : "light";

    public static void FormatControl(Control control, bool inWrapRow = false)
    {
        if (control is CheckBox or RadioButton)
        {
            control.MinHeight = ControlHeight;
            control.VerticalAlignment = VerticalAlignment.Center;
            control.VerticalContentAlignment = VerticalAlignment.Center;
            control.Margin = new Thickness(2, 0, 8, inWrapRow ? 6 : 0);
            return;
        }

        if (control is not (Button or ToggleButton or ComboBox or TextBox { AcceptsReturn: false, TextWrapping: TextWrapping.NoWrap }))
            return;

        control.Height = control.MinHeight = ControlHeight;
        control.VerticalAlignment = VerticalAlignment.Center;
        control.VerticalContentAlignment = VerticalAlignment.Center;
        control.Margin = inWrapRow ? ToolbarItemMargin : InlineItemMargin;
        if (control is Button or ToggleButton)
        {
            control.HorizontalContentAlignment = HorizontalAlignment.Center;
            control.Padding = ControlPadding;
        }
    }
}
