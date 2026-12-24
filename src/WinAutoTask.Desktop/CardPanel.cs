using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace WinAutoTask.Desktop;

/// <summary>
/// Schedule cards in one to four equal columns. Only the rows near the visible part of the page scroll viewer are built.
/// Short lists are built completely. All cards have the same fixed height, so the first one gives the height of every row.
/// The card with keyboard focus stays built while it is out of view.
/// </summary>
public sealed class CardPanel : VirtualizingPanel
{
    // A short list costs little and keeps every card available to assistive technology.
    internal const int BuildAll = 24;
    const double CardWidth = 348, TypicalHeight = 198;
    // Rows above and below the visible part. The Tab key needs the next row to exist.
    const int Spare = 2;
    ScrollViewer? scroll;
    double rowHeight = TypicalHeight;
    int columns = 1, first, last = -1, wanted = -1;
    // Measure always runs with an invalid arrangement, so the panel remembers itself whether it has a position yet.
    bool placed;

    public CardPanel()
    {
        Loaded += (_, _) => { scroll = FindScroll(); LayoutUpdated -= Follow; LayoutUpdated += Follow; InvalidateMeasure(); };
        Unloaded += (_, _) => { LayoutUpdated -= Follow; scroll = null; placed = false; };
    }

    int Count => ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;
    internal int Built => InternalChildren.Count;

    ScrollViewer? FindScroll()
    {
        for (DependencyObject? at = VisualTreeHelper.GetParent(this); at != null; at = VisualTreeHelper.GetParent(at))
            if (at is ScrollViewer found) return found;
        return null;
    }

    (int First, int Last) Range(int count)
    {
        if (count <= BuildAll) return (0, count - 1);
        scroll ??= FindScroll();
        double top = 0, height = scroll is { ViewportHeight: > 0 } view ? view.ViewportHeight : SystemParameters.PrimaryScreenHeight;
        if (scroll != null && placed && scroll.IsAncestorOf(this)) top = -TransformToAncestor(scroll).Transform(new Point()).Y;
        int rows = (count + columns - 1) / columns;
        int from = Math.Clamp((int)Math.Floor(top / rowHeight) - Spare, 0, rows - 1);
        int to = Math.Clamp((int)Math.Floor((top + height) / rowHeight) + Spare, from, rows - 1);
        return (from * columns, Math.Min(count, (to + 1) * columns) - 1);
    }

    // Scrolling, resizing and content above the cards all end in a layout pass. Nothing happens unless the range changed.
    void Follow(object? sender, EventArgs e)
    {
        if (!IsVisible || !IsArrangeValid || Count <= BuildAll) return;
        if (Range(Count) != (first, last)) InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size available)
    {
        // Reading the children first also connects the generator.
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        int count = Count;
        double width = double.IsInfinity(available.Width) ? CardWidth : available.Width;
        columns = Math.Clamp((int)(width / CardWidth), 1, 4);
        if (count == 0 || generator == null) { (first, last) = (0, -1); placed = false; return new(width, 0); }
        (first, last) = Range(count);
        if (wanted >= count) wanted = -1;
        for (int i = children.Count - 1; i >= 0; i--)
        {
            var at = new GeneratorPosition(i, 0);
            int item = generator.IndexFromGeneratorPosition(at);
            if (item >= first && item <= last || item == wanted || children[i].IsKeyboardFocusWithin) continue;
            generator.Remove(at, 1);
            RemoveInternalChildRange(i, 1);
        }
        Build(generator, children, first, last);
        if (wanted >= 0 && (wanted < first || wanted > last)) Build(generator, children, wanted, wanted);
        var cell = new Size(width / columns, double.PositiveInfinity);
        foreach (UIElement child in children) child.Measure(cell);
        if (children.Count > 0 && children[0].DesiredSize.Height > 0) rowHeight = children[0].DesiredSize.Height;
        return new(width, (count + columns - 1) / columns * rowHeight);
    }

    void Build(IItemContainerGenerator generator, UIElementCollection children, int from, int to)
    {
        var start = generator.GeneratorPositionFromIndex(from);
        int at = start.Offset == 0 ? start.Index : start.Index + 1;
        using (generator.StartAt(start, GeneratorDirection.Forward, true))
            for (int i = from; i <= to; i++, at++)
            {
                if (generator.GenerateNext(out bool created) is not UIElement child) return;
                if (!created) continue;
                if (at >= children.Count) AddInternalChild(child);
                else InsertInternalChild(at, child);
                generator.PrepareItemContainer(child);
            }
    }

    protected override Size ArrangeOverride(Size size)
    {
        double width = size.Width / columns;
        var generator = ItemContainerGenerator;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int item = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            InternalChildren[i].Arrange(new Rect(item % columns * width, item / columns * rowHeight, width, rowHeight));
        }
        placed = true;
        return size;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        switch (args.Action)
        {
            case System.Collections.Specialized.NotifyCollectionChangedAction.Remove:
            case System.Collections.Specialized.NotifyCollectionChangedAction.Replace:
                RemoveBuilt(args.Position, args.ItemUICount);
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Move:
                RemoveBuilt(args.OldPosition, args.ItemUICount);
                break;
        }
        wanted = -1;
        InvalidateMeasure();
    }
    void RemoveBuilt(GeneratorPosition position, int count)
    {
        int index = position.Offset > 0 ? position.Index + 1 : position.Index;
        if (count > 0 && index >= 0 && index < InternalChildren.Count) RemoveInternalChildRange(index, count);
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0 || index >= Count) return;
        wanted = index;
        InvalidateMeasure();
        UpdateLayout();
        (ItemsControl.GetItemsOwner(this)?.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement)?.BringIntoView();
        UpdateLayout();
        wanted = -1;
    }
}
