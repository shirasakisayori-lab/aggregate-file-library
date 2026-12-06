using System;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace FileLibrary.UI;

internal sealed class VirtualizingTilePanel : VirtualizingPanel, IScrollInfo
{
    internal const double TileInset = 3;
    public static readonly DependencyProperty TileWidthProperty = DependencyProperty.Register(
        nameof(TileWidth), typeof(double), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(182d, FrameworkPropertyMetadataOptions.AffectsMeasure), IsTileDimension);
    public static readonly DependencyProperty TileHeightProperty = DependencyProperty.Register(
        nameof(TileHeight), typeof(double), typeof(VirtualizingTilePanel),
        new FrameworkPropertyMetadata(208d, FrameworkPropertyMetadataOptions.AffectsMeasure), IsTileDimension);

    private const double LineHeight = 16;

    private int _columns = 1;
    private double _actualTileWidth = 182;
    private double _actualTileHeight = 208;
    private double _requestedVerticalOffset;
    private double _arrangedVerticalOffset;

    public double TileWidth { get => (double)GetValue(TileWidthProperty); set => SetValue(TileWidthProperty, value); }
    public double TileHeight { get => (double)GetValue(TileHeightProperty); set => SetValue(TileHeightProperty, value); }

    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth => ViewportWidth;
    public double ExtentHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double ViewportHeight { get; private set; }
    public double HorizontalOffset => 0;
    public double VerticalOffset { get; private set; }

    internal bool IsInViewport(int index)
    {
        if (index < 0 || ViewportHeight <= 0) return false;
        var top = index / _columns * _actualTileHeight;
        return top < VerticalOffset + ViewportHeight && top + _actualTileHeight > VerticalOffset;
    }

    internal ResultHitRange MarqueeRange(Rect content, int count) =>
        new(_columns,
            Math.Max(0, (int)Math.Floor((content.Top + TileInset) / _actualTileHeight)),
            Math.Min((count - 1) / _columns, (int)Math.Floor((content.Bottom - TileInset) / _actualTileHeight)),
            Math.Max(0, (int)Math.Floor((content.Left + TileInset) / _actualTileWidth)),
            Math.Min(_columns - 1, (int)Math.Floor((content.Right - TileInset) / _actualTileWidth)));

    protected override Size MeasureOverride(Size availableSize)
    {
        var children = InternalChildren; // Connects the panel to the item container generator.
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner is null)
            return new Size();

        var count = owner.Items.Count;
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : count * TileWidth;
        _columns = Math.Max(1, (int)Math.Floor(width / TileWidth));
        _actualTileWidth = Math.Max(1, Math.Floor(width / _columns));
        _actualTileHeight = Math.Max(1, TileHeight + Math.Round((_actualTileWidth - TileWidth) * 0.65));
        var rows = (int)Math.Ceiling((double)count / _columns);
        var extentHeight = rows * _actualTileHeight;
        var height = double.IsFinite(availableSize.Height) ? availableSize.Height : extentHeight;
        var offset = Math.Clamp(_requestedVerticalOffset, 0, Math.Max(0, extentHeight - height));
        _requestedVerticalOffset = offset;
        if (width != ViewportWidth || height != ViewportHeight || extentHeight != ExtentHeight || offset != VerticalOffset)
        {
            ViewportWidth = width;
            ViewportHeight = height;
            ExtentHeight = extentHeight;
            VerticalOffset = offset;
            ScrollOwner?.InvalidateScrollInfo();
        }

        const int OverscanRows = 2;
        var visibleFirstRow = (int)Math.Floor(offset / _actualTileHeight);
        var visibleLastRowExclusive = Math.Min(rows, (int)Math.Ceiling((offset + height) / _actualTileHeight));
        var firstRow = Math.Max(0, visibleFirstRow - OverscanRows);
        var lastRowExclusive = Math.Min(rows, visibleLastRowExclusive + OverscanRows);
        var firstIndex = firstRow * _columns;
        var endIndex = Math.Min(count, lastRowExclusive * _columns);
        var generator = ItemContainerGenerator;
        var recyclingGenerator = GetVirtualizationMode(owner) == VirtualizationMode.Recycling
            ? generator as IRecyclingItemContainerGenerator
            : null;

        for (var childIndex = children.Count - 1; childIndex >= 0; childIndex--)
        {
            var position = new GeneratorPosition(childIndex, 0);
            var itemIndex = generator.IndexFromGeneratorPosition(position);
            if (itemIndex < 0 || itemIndex >= count)
            {
                RemoveInternalChildRange(childIndex, 1);
                continue;
            }
            if ((itemIndex >= firstIndex && itemIndex < endIndex) || children[childIndex].IsKeyboardFocusWithin)
                continue;

            if (recyclingGenerator is null)
                generator.Remove(position, 1);
            else
                recyclingGenerator.Recycle(position, 1);

            RemoveInternalChildRange(childIndex, 1);
        }

        if (firstIndex < endIndex)
        {
            var position = generator.GeneratorPositionFromIndex(firstIndex);
            var childIndex = position.Offset == 0 ? position.Index : position.Index + 1;
            var tileSize = new Size(_actualTileWidth, _actualTileHeight);
            using (generator.StartAt(position, GeneratorDirection.Forward, true))
            {
                for (var itemIndex = firstIndex; itemIndex < endIndex; itemIndex++, childIndex++)
                {
                    // The parameterless overload stops when it reaches an already-realized tile.
                    var child = (UIElement)generator.GenerateNext(out _);
                    if (childIndex == children.Count || children[childIndex] != child)
                    {
                        InsertInternalChild(childIndex, child);
                        generator.PrepareItemContainer(child);
                    }

                    child.Measure(tileSize);
                }
            }
        }

        return new Size(width, Math.Min(height, extentHeight));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _arrangedVerticalOffset = VerticalOffset;
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        for (var childIndex = 0; childIndex < children.Count; childIndex++)
        {
            var itemIndex = generator.IndexFromGeneratorPosition(new GeneratorPosition(childIndex, 0));
            if (itemIndex < 0)
            {
                children[childIndex].Arrange(new Rect(0, 0, 0, 0));
                continue;
            }
            var x = itemIndex % _columns * _actualTileWidth;
            var y = itemIndex / _columns * _actualTileHeight - _arrangedVerticalOffset;
            children[childIndex].Arrange(new Rect(x, y, _actualTileWidth, _actualTileHeight));
        }

        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        if (args.Action == NotifyCollectionChangedAction.Reset)
        {
            if (InternalChildren.Count > 0) RemoveInternalChildRange(0, InternalChildren.Count);
            InvalidateMeasure();
            return;
        }
        if (args.ItemUICount == 0)
            return;

        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Move:
                var position = args.Action == NotifyCollectionChangedAction.Move ? args.OldPosition : args.Position;
                RemoveInternalChildRange(position.Index + (position.Offset > 0 ? 1 : 0), args.ItemUICount);
                break;
            case NotifyCollectionChangedAction.Replace:
                var generator = ItemContainerGenerator;
                using (generator.StartAt(args.Position, GeneratorDirection.Forward, true))
                {
                    for (var index = args.Position.Index; index < args.Position.Index + args.ItemUICount; index++)
                    {
                        var child = (UIElement)generator.GenerateNext(out _);
                        if (InternalChildren[index] != child)
                        {
                            RemoveInternalChildRange(index, 1);
                            InsertInternalChild(index, child);
                        }

                        generator.PrepareItemContainer(child);
                    }
                }

                break;
        }
    }

    protected override void BringIndexIntoView(int index)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner is null || index < 0 || index >= owner.Items.Count)
            return;

        UpdateLayout();
        var top = index / _columns * _actualTileHeight;
        SetVerticalOffset(GetVisibleOffset(top, top + _actualTileHeight));
        UpdateLayout();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (rectangle.IsEmpty || !IsAncestorOf(visual))
            return Rect.Empty;

        var target = visual.TransformToAncestor(this).TransformBounds(rectangle);
        target.Offset(0, _arrangedVerticalOffset);
        var offset = GetVisibleOffset(target.Top, target.Bottom);
        SetVerticalOffset(offset);
        target.Offset(0, -offset);
        target.Intersect(new Rect(0, 0, ViewportWidth, ViewportHeight));
        return target;
    }

    private double GetVisibleOffset(double top, double bottom)
    {
        var offset = VerticalOffset;
        var viewportBottom = offset + ViewportHeight;
        if (top < offset && bottom < viewportBottom)
            offset = Math.Max(top, bottom - ViewportHeight);
        else if (bottom > viewportBottom && top > offset)
            offset = Math.Min(top, bottom - ViewportHeight);

        return Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
    }

    public void SetVerticalOffset(double offset)
    {
        if (double.IsNaN(offset))
            throw new ArgumentOutOfRangeException(nameof(offset));

        offset = Math.Max(0, offset);
        if (offset == _requestedVerticalOffset)
            return;

        _requestedVerticalOffset = offset;
        if (IsMeasureValid && ViewportHeight > 0)
        {
            var clamped = Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
            var height = _actualTileHeight;
            if (Math.Floor(clamped / height) == Math.Floor(VerticalOffset / height) &&
                Math.Ceiling((clamped + ViewportHeight) / height) == Math.Ceiling((VerticalOffset + ViewportHeight) / height))
            {
                _requestedVerticalOffset = clamped;
                VerticalOffset = clamped;
                ScrollOwner?.InvalidateScrollInfo();
                InvalidateArrange();
                return;
            }
        }
        InvalidateMeasure();
    }

    private double WheelDistance => SystemParameters.WheelScrollLines < 0
        ? ViewportHeight
        : SystemParameters.WheelScrollLines * LineHeight;

    public void LineUp() => SetVerticalOffset(VerticalOffset - LineHeight);
    public void LineDown() => SetVerticalOffset(VerticalOffset + LineHeight);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - WheelDistance);
    public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + WheelDistance);

    // Tiles wrap within the viewport, so this panel has no horizontal scrolling.
    public void SetHorizontalOffset(double offset) { }
    public void LineLeft() { }
    public void LineRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }

    private static bool IsTileDimension(object value) => value is double size && double.IsFinite(size) && size > 0;
}

internal readonly record struct ResultHitRange(int Columns, int FirstRow, int LastRow, int FirstColumn, int LastColumn)
{
    public IEnumerable<int> Indices(int count)
    {
        if (Columns == 0) yield break;
        for (int row = FirstRow; row <= LastRow; row++)
            for (int index = row * Columns + FirstColumn, end = Math.Min(count, row * Columns + LastColumn + 1);
                 index < end; index++) yield return index;
    }
}
