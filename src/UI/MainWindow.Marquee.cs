using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FileLibrary.Core;

namespace FileLibrary.UI;

public sealed partial class MainWindow
{
    private sealed class ResultList : ListView
    {
        public void SetMarqueeSelection(IEnumerable<FileRow> rows) => SetSelectedItems(rows);
    }

    private sealed record ResultPress(ScrollViewer Viewer, ScrollContentPresenter Viewport, Point Pointer, Point Content,
        bool FromItem, ModifierKeys Modifiers, IReadOnlyList<FileItem>? DragFiles, HashSet<FileRow> Initial);

    private sealed class Marquee(Panel panel, AdornerLayer layer, MarqueeSelectionAdorner adorner, Rect firstListRow)
    {
        public Panel Panel { get; } = panel;
        public AdornerLayer Layer { get; } = layer;
        public MarqueeSelectionAdorner Adorner { get; } = adorner;
        // Bounds of list row 0 in content coordinates. Its uniform height is the pitch.
        public Rect FirstListRow { get; } = firstListRow;
        public Point Pointer { get; set; }
        public ResultHitRange LastRange { get; set; }
        public HashSet<FileRow>? LastSelection { get; set; }
    }

    private ResultPress? _resultPress;
    private Marquee? _marquee;
    private readonly DispatcherTimer _marqueeScroll = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };

    private void AttachResultPointer()
    {
        var drag = (Action<IReadOnlyList<FileItem>>)DragResultFiles;
        _results.PreviewMouseLeftButtonDown += (_, e) =>
        {
            ArmResultPointer(e.OriginalSource as DependencyObject, e.GetPosition(_results), Keyboard.Modifiers);
            // ListView already captures on an item click; whitespace needs its own capture.
            if (_resultPress is { FromItem: false } press && !press.Viewport.CaptureMouse()) FinishResultPointer();
        };
        _results.PreviewMouseMove += (_, e) =>
        {
            if (_resultPress is not { } press) return;
            if (e.LeftButton != MouseButtonState.Pressed) { FinishResultPointer(); return; }
            e.Handled = MoveResultPointer(e.GetPosition(press.Viewport),
                static viewport => viewport.IsMouseCaptured || viewport.CaptureMouse(), drag);
        };
        _results.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (_marquee != null && _resultPress is { } press)
            {
                UpdateMarquee(e.GetPosition(press.Viewport));
                e.Handled = true;
            }
            if (_resultPress is { FromItem: false, Modifiers: ModifierKeys.None } click && _marquee == null &&
                new Rect(click.Viewport.RenderSize).Contains(e.GetPosition(click.Viewport)))
            {
                var selecting = _selectingRows;
                _selectingRows = true;
                try
                {
                    _results.UnselectAll();
                }
                finally { _selectingRows = selecting; }
                FinishResultPointer();
                UpdateSelectionScope();
                ShowDetails();
            }
            else FinishResultPointer();
        };
        _results.LostMouseCapture += (_, e) =>
        {
            if (_resultPress is { } press && (ReferenceEquals(e.OriginalSource, press.Viewport) ||
                ReferenceEquals(e.OriginalSource, _results) && Mouse.Captured != press.Viewport))
                FinishResultPointer();
        };
        _results.Unloaded += (_, _) => FinishResultPointer();
        _marqueeScroll.Tick += (_, _) =>
        {
            if (Mouse.LeftButton != MouseButtonState.Pressed) { FinishResultPointer(); return; }
            AutoScrollMarquee(Mouse.GetPosition(_resultPress!.Viewport));
        };
    }

    private static DependencyObject? InputParent(DependencyObject element) => element switch
    {
        Visual => VisualTreeHelper.GetParent(element),
        FrameworkContentElement content => content.Parent,
        _ => null
    };

    private void ArmResultPointer(DependencyObject? source, Point position, ModifierKeys modifiers)
    {
        FinishResultPointer();
        if (_rows.Count == 0 || FindScrollViewer(_results) is not { } viewer ||
            viewer.Template?.FindName("PART_ScrollContentPresenter", viewer) is not ScrollContentPresenter viewport) return;
        position = _results.TranslatePoint(position, viewport);
        if (!new Rect(viewport.RenderSize).Contains(position)) return;

        var isPreview = false;
        for (var element = source; element != null && element != _results; element = InputParent(element))
        {
            if (element is ScrollBar or Thumb or GridViewColumnHeader or GridViewHeaderRowPresenter) return;
            if (element is FrameworkElement { Tag: TilePreviewTag }) isPreview = true;
        }
        var container = source == null ? null : ResultContainer(source);
        var row = container?.DataContext as FileRow;
        if (!_results.IsKeyboardFocusWithin) _results.Focus();
        var selectionModifiers = modifiers & (ModifierKeys.Control | ModifierKeys.Shift);
        IReadOnlyList<FileItem>? dragFiles = modifiers != ModifierKeys.None || row == null ? null :
            container!.IsSelected ? SelectedFiles() : isPreview ? [row.Item] : null;
        bool keepSelection = selectionModifiers != ModifierKeys.None || dragFiles is { Count: > 1 };
        _resultPress = new(viewer, viewport, position, WithScrollOffset(viewer, position), row != null,
            selectionModifiers, dragFiles,
            keepSelection ? _results.SelectedItems.OfType<FileRow>().ToHashSet() : []);
    }

    private bool MoveResultPointer(Point position, Func<ScrollContentPresenter, bool> capture, Action<IReadOnlyList<FileItem>> drag)
    {
        if (_resultPress is not { } press) return false;
        if (_marquee == null)
        {
            var delta = position - press.Pointer;
            var minimum = press.FromItem && press.DragFiles == null && press.Modifiers == ModifierKeys.None ? 8d : 0d;
            if (Math.Abs(delta.X) < Math.Max(minimum, SystemParameters.MinimumHorizontalDragDistance) &&
                Math.Abs(delta.Y) < Math.Max(minimum, SystemParameters.MinimumVerticalDragDistance)) return false;
            if (press.DragFiles is { } files)
            {
                FinishResultPointer();
                if (_results.IsMouseCaptured) _results.ReleaseMouseCapture();
                // A plain ListBox press selects one row. Restore the drag snapshot before exporting it.
                if (files.Count > 1 && !press.Initial.SetEquals(_results.SelectedItems.OfType<FileRow>()))
                {
                    _selectingRows = true;
                    try { _results.SetMarqueeSelection(press.Initial); }
                    finally { _selectingRows = false; }
                    UpdateSelectionScope();
                    ShowDetails();
                }
                drag(files);
                return true;
            }
            if (FindResultItemsPanel(press.Viewport) is not { } panel ||
                AdornerLayer.GetAdornerLayer(press.Viewport) is not { } layer)
            {
                FinishResultPointer();
                return false;
            }
            var firstListRow = Rect.Empty;
            if (panel is VirtualizingStackPanel stack)
            {
                if (stack.Children.OfType<ListViewItem>().FirstOrDefault(item => item.ActualHeight > 0) is not { } reference)
                {
                    FinishResultPointer();
                    return false;
                }
                var origin = WithScrollOffset(press.Viewer, reference.TranslatePoint(new Point(), press.Viewport));
                origin.Y -= _results.ItemContainerGenerator.IndexFromContainer(reference) * reference.ActualHeight;
                firstListRow = new Rect(origin, reference.RenderSize);
            }
            // Capture the viewport so ListBox's built-in selection autoscroll does not compete.
            if (!capture(press.Viewport)) { FinishResultPointer(); return false; }
            var adorner = new MarqueeSelectionAdorner(press.Viewport) { IsHitTestVisible = false };
            layer.Add(adorner);
            _marquee = new(panel, layer, adorner, firstListRow);
            _marqueeScroll.Start();
        }
        UpdateMarquee(position);
        return true;
    }

    private static Panel? FindResultItemsPanel(DependencyObject root)
    {
        if (root is VirtualizingTilePanel or VirtualizingStackPanel) return (Panel)root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindResultItemsPanel(VisualTreeHelper.GetChild(root, i)) is { } panel) return panel;
        return null;
    }

    private static Point WithScrollOffset(ScrollViewer viewer, Point position) =>
        new(position.X + viewer.HorizontalOffset, position.Y + viewer.VerticalOffset);

    private void UpdateMarquee(Point position)
    {
        var press = _resultPress!;
        var marquee = _marquee!;
        marquee.Pointer = position;
        position.X = Math.Clamp(position.X, 0, press.Viewport.ActualWidth);
        position.Y = Math.Clamp(position.Y, 0, press.Viewport.ActualHeight);
        var content = new Rect(press.Content, WithScrollOffset(press.Viewer, position));
        var onScreen = content;
        onScreen.Offset(-press.Viewer.HorizontalOffset, -press.Viewer.VerticalOffset);
        marquee.Adorner.SetBounds(onScreen);

        var range = marquee.Panel is VirtualizingTilePanel tiles ? tiles.MarqueeRange(content, _rows.Count) :
            ListMarqueeRange(content, marquee.FirstListRow, _rows.Count);
        if (range == marquee.LastRange && marquee.LastSelection != null) return;
        marquee.LastRange = range;

        var wanted = range.Indices(_rows.Count).Select(index => _rows[index]).ToHashSet();
        if (press.Modifiers.HasFlag(ModifierKeys.Control)) wanted.SymmetricExceptWith(press.Initial);
        else if (press.Modifiers.HasFlag(ModifierKeys.Shift)) wanted.UnionWith(press.Initial);
        var previous = marquee.LastSelection ?? _results.SelectedItems.OfType<FileRow>().ToHashSet();
        var added = wanted.Where(row => !previous.Contains(row)).ToArray();
        var removed = previous.Where(row => !wanted.Contains(row)).ToArray();
        if (added.Length + removed.Length > 0)
        {
            var wasSelecting = _selectingRows;
            _selectingRows = true;
            try
            {
                // WPF validates each row again when replacing the set. Ordinary edge motion only changes a few rows.
                if (wanted.Count == 0) _results.UnselectAll();
                else if (wanted.Count == _rows.Count) _results.SelectAll();
                else if (added.Length + removed.Length > 32) _results.SetMarqueeSelection(wanted);
                else
                {
                    foreach (var row in removed) _results.SelectedItems.Remove(row);
                    foreach (var row in added) _results.SelectedItems.Add(row);
                }
            }
            finally { _selectingRows = wasSelecting; }
        }
        marquee.LastSelection = wanted;
        UpdateSelectionScope();
    }

    private static ResultHitRange ListMarqueeRange(Rect content, Rect first, int count)
    {
        if (content.Right < first.Left || content.Left > first.Right) return default;
        int top = Math.Max(0, (int)Math.Floor((content.Top - first.Top) / first.Height));
        int bottom = Math.Min(count - 1, (int)Math.Floor((content.Bottom - first.Top) / first.Height));
        return new(1, top, bottom, 0, 0);
    }

    private void AutoScrollMarquee(Point position)
    {
        if (_resultPress is not { } press || _marquee == null) return;
        UpdateMarquee(position);
        var edge = Math.Min(36, press.Viewport.ActualHeight / 2);
        if (edge <= 0) return;
        var fromBottom = press.Viewport.ActualHeight - position.Y;
        var fraction = position.Y < edge ? -1 + position.Y / edge : fromBottom < edge ? 1 - fromBottom / edge : 0;
        if (fraction == 0) return;
        var viewer = press.Viewer;
        var offset = Math.Clamp(viewer.VerticalOffset + 24 * Math.Clamp(fraction, -1, 1), 0, viewer.ScrollableHeight);
        if (offset != viewer.VerticalOffset) viewer.ScrollToVerticalOffset(offset);
    }

    private void FinishResultPointer()
    {
        if (_resultPress is not { } press) return;
        var marquee = _marquee;
        _resultPress = null;
        _marquee = null;
        _marqueeScroll.Stop();
        if (marquee != null) marquee.Layer.Remove(marquee.Adorner);
        if (press.Viewport.IsMouseCaptured) press.Viewport.ReleaseMouseCapture();
        if (marquee == null) return;
        if (_results.IsLoaded && !_results.IsKeyboardFocusWithin) _results.Focus();
        UpdateSelectionScope();
        ShowDetails();
    }

    private sealed class MarqueeSelectionAdorner(UIElement adorned) : Adorner(adorned)
    {
        private readonly Pen _outline = new(UiTheme.SelectionBorder, 1);
        private Rect _bounds;
        protected override void OnRender(DrawingContext drawingContext)
        {
            drawingContext.PushClip(new RectangleGeometry(new Rect(AdornedElement.RenderSize)));
            drawingContext.PushOpacity(.38);
            drawingContext.DrawRectangle(UiTheme.Selection, null, _bounds);
            drawingContext.Pop();
            drawingContext.DrawRectangle(null, _outline, _bounds);
            drawingContext.Pop();
        }

        public void SetBounds(Rect bounds)
        {
            if (_bounds == bounds) return;
            _bounds = bounds;
            InvalidateVisual();
        }
    }
}
