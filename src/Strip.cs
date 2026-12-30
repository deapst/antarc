using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Antarc;

/// <summary>Lays out tabs in one row: they shrink to fit, then scroll.</summary>
public sealed class TabPanel : Panel
{
    const double Widest = 225, Narrowest = 46;
    double offset;

    static Tab? TabOf(UIElement e) => (e as FrameworkElement)?.DataContext as Tab;

    protected override Size MeasureOverride(Size available)
    {
        var n = InternalChildren.Count;
        if (n == 0) return new Size(0, 0);
        var room = double.IsInfinity(available.Width) ? Widest * n : available.Width;
        var width = Math.Floor(Math.Clamp(room / n, Narrowest, Widest));
        foreach (UIElement c in InternalChildren)
        {
            if (TabOf(c) is { } t) t.IsCompact = width < 90;
            c.Measure(new Size(width, available.Height));
        }
        return new Size(Math.Min(width * n, room), InternalChildren.Cast<UIElement>().Max(c => c.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size size)
    {
        var n = InternalChildren.Count;
        if (n == 0) return size;
        var width = Math.Floor(Math.Clamp(size.Width / n, Narrowest, Widest));
        offset = Math.Clamp(offset, 0, Math.Max(0, width * n - size.Width));
        for (var i = 0; i < n; i++) InternalChildren[i].Arrange(new Rect(i * width - offset, 0, width, size.Height));
        return size;
    }

    public void Reveal(int index)
    {
        if (index < 0 || InternalChildren.Count == 0) return;
        var width = Math.Floor(Math.Clamp(ActualWidth / InternalChildren.Count, Narrowest, Widest));
        if (index * width < offset) offset = index * width;
        else if ((index + 1) * width > offset + ActualWidth) offset = (index + 1) * width - ActualWidth;
        InvalidateArrange();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        offset -= e.Delta / 2.0;
        InvalidateArrange();
        e.Handled = true;
    }
}

/// <summary>Keeps the + button right after the last tab and leaves room to drag the window.</summary>
public sealed class StripHost : Panel
{
    const double DragRoom = 56;

    protected override Size MeasureOverride(Size available)
    {
        var plus = InternalChildren[1];
        plus.Measure(available);
        InternalChildren[0].Measure(new Size(Math.Max(0, available.Width - plus.DesiredSize.Width - DragRoom), available.Height));
        return new Size(available.Width, Math.Max(plus.DesiredSize.Height, InternalChildren[0].DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size size)
    {
        var tabs = InternalChildren[0];
        var plus = InternalChildren[1];
        tabs.Arrange(new Rect(0, 0, tabs.DesiredSize.Width, size.Height));
        plus.Arrange(new Rect(tabs.DesiredSize.Width, 0, plus.DesiredSize.Width, size.Height));
        return size;
    }
}
