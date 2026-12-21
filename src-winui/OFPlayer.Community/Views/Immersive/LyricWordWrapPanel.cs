using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace OFPlayer_WinUI.Views.Immersive;

/// <summary>
/// Lightweight horizontal wrapping panel for word-by-word timed lyrics (TTML).
/// Supports both left alignment (lead vocals) and right alignment (duet vocals)
/// without external layout dependencies.
/// </summary>
internal sealed class LyricWordWrapPanel : Panel
{
    public TextAlignment Alignment
    {
        get => alignment;
        set
        {
            if (alignment == value) return;
            alignment = value;
            InvalidateArrange();
        }
    }

    private TextAlignment alignment = TextAlignment.Left;

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxWidth = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? double.PositiveInfinity
            : availableSize.Width;

        double lineWidth = 0;
        double lineHeight = 0;
        double totalWidth = 0;
        double totalHeight = 0;
        var infinite = new Size(double.PositiveInfinity, double.PositiveInfinity);

        foreach (var child in Children)
        {
            child.Measure(infinite);
            var desired = child.DesiredSize;
            if (lineWidth > 0 && lineWidth + desired.Width > maxWidth)
            {
                totalWidth = Math.Max(totalWidth, lineWidth);
                totalHeight += lineHeight;
                lineWidth = desired.Width;
                lineHeight = desired.Height;
            }
            else
            {
                lineWidth += desired.Width;
                lineHeight = Math.Max(lineHeight, desired.Height);
            }
        }

        totalWidth = Math.Max(totalWidth, lineWidth);
        totalHeight += lineHeight;
        return new Size(double.IsInfinity(maxWidth) ? totalWidth : Math.Min(totalWidth, maxWidth), totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var maxWidth = finalSize.Width > 0 ? finalSize.Width : double.PositiveInfinity;
        var rows = new List<(int Start, int Count, double Width, double Height)>();

        var rowStart = 0;
        double rowWidth = 0;
        double rowHeight = 0;
        for (var i = 0; i < Children.Count; i++)
        {
            var desired = Children[i].DesiredSize;
            if (i > rowStart && rowWidth + desired.Width > maxWidth)
            {
                rows.Add((rowStart, i - rowStart, rowWidth, rowHeight));
                rowStart = i;
                rowWidth = desired.Width;
                rowHeight = desired.Height;
            }
            else
            {
                rowWidth += desired.Width;
                rowHeight = Math.Max(rowHeight, desired.Height);
            }
        }
        if (rowStart < Children.Count)
            rows.Add((rowStart, Children.Count - rowStart, rowWidth, rowHeight));

        double y = 0;
        foreach (var row in rows)
        {
            var x = alignment switch
            {
                TextAlignment.Right => Math.Max(0, finalSize.Width - row.Width),
                TextAlignment.Center => Math.Max(0, (finalSize.Width - row.Width) * 0.5),
                _ => 0,
            };

            for (var i = row.Start; i < row.Start + row.Count; i++)
            {
                var child = Children[i];
                var desired = child.DesiredSize;
                var top = y + (row.Height - desired.Height) * 0.5;
                child.Arrange(new Rect(x, top, desired.Width, desired.Height));
                x += desired.Width;
            }
            y += row.Height;
        }

        return new Size(finalSize.Width, y);
    }
}
