using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace MacDockPrototype;

// 文件夹可能有成千上万个项目。按行生成可见区域和前后各一行，保留 ListBox 的原生多选。
internal sealed class DesktopFileGrid : VirtualizingPanel, IScrollInfo
{
    const double CellWidth = 98, CellHeight = 92;
    int columns = 5;
    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentHeight { get; private set; }
    public double ExtentWidth => ViewportWidth;
    public double ViewportHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double VerticalOffset { get; private set; }
    public double HorizontalOffset => 0;

    protected override Size MeasureOverride(Size available)
    {
        int count = ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;
        var width = double.IsFinite(available.Width) ? available.Width : 5 * CellWidth;
        columns = Math.Max(1,(int)(width / CellWidth));
        double extent = CellHeight * Math.Ceiling((double)count / columns);
        double height = double.IsFinite(available.Height) ? available.Height : extent;
        if (ViewportHeight != height || ViewportWidth != width || ExtentHeight != extent)
        {
            ViewportHeight = height;
            ViewportWidth = width;
            ExtentHeight = extent;
            VerticalOffset = Math.Clamp(VerticalOffset,0,Math.Max(0,extent-height));
            ScrollOwner?.InvalidateScrollInfo();
        }
        int first = Math.Max(0, (int)(VerticalOffset / CellHeight) - 1) * columns;
        int end = Math.Min(count, ((int)Math.Ceiling((VerticalOffset + height) / CellHeight) + 1) * columns);
        var children = InternalChildren;
        var gen = ItemContainerGenerator;
        for (int i = children.Count - 1; i >= 0; i--)
        {
            var pos = new GeneratorPosition(i,0);
            int index = gen.IndexFromGeneratorPosition(pos);
            if (index >= first && index < end) continue;
            gen.Remove(pos,1);
            RemoveInternalChildRange(i,1);
        }
        if (end <= first) return new Size(width,height);
        var start = gen.GeneratorPositionFromIndex(first);
        using (gen.StartAt(start,GeneratorDirection.Forward,true))
        {
            for (int i=first; i<end; i++)
            {
                var child = (UIElement)gen.GenerateNext(out bool added);
                if (added)
                {
                    InsertInternalChild(i-first,child);
                    gen.PrepareItemContainer(child);
                }
                child.Measure(new Size(CellWidth,CellHeight));
            }
        }
        return new Size(width,height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        for (int i=0; i<InternalChildren.Count; i++)
        {
            int index = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i,0));
            var left = index % columns * CellWidth + (size.Width - columns * CellWidth) / 2;
            var top = index / columns * CellHeight - VerticalOffset;
            InternalChildren[i].Arrange(new Rect(left,top,CellWidth,CellHeight));
        }
        return size;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender,args);
        if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            VerticalOffset = 0;
            ScrollOwner?.InvalidateScrollInfo();
        }
        else if (args.ItemUICount > 0)
        {
            int start = args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move
                ? args.OldPosition.Index : args.Position.Index;
            RemoveInternalChildRange(start,args.ItemUICount);
        }
        InvalidateMeasure();
    }

    public void SetVerticalOffset(double offset)
    {
        offset = Math.Clamp(offset,0,Math.Max(0,ExtentHeight-ViewportHeight));
        if (offset == VerticalOffset) return;
        VerticalOffset = offset;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    protected override void BringIndexIntoView(int index)
    {
        double y = index / columns * CellHeight;
        if (y < VerticalOffset) SetVerticalOffset(y);
        else if (y + CellHeight > VerticalOffset + ViewportHeight) SetVerticalOffset(y+CellHeight-ViewportHeight);
    }
    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner != null && ItemsControl.ContainerFromElement(owner,visual) is ListBoxItem item)
        {
            var index = owner.ItemContainerGenerator.IndexFromContainer(item);
            if (index >= 0) BringIndexIntoView(index);
        }
        return rectangle;
    }

    public void LineUp() => SetVerticalOffset(VerticalOffset - CellHeight);
    public void LineDown() => SetVerticalOffset(VerticalOffset + CellHeight);
    public void MouseWheelUp() => LineUp();
    public void MouseWheelDown() => LineDown();
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void SetHorizontalOffset(double offset) { }
    public void LineLeft() { }
    public void LineRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
}
