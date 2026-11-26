using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace HqLive.App;

internal sealed class ResponsiveCards(Func<double, int> columnCount, double spacing) : Panel
{
    private double[] rowHeights = [];
    private int columns;

    protected override Size MeasureOverride(Size availableSize)
    {
        columns = columnCount(availableSize.Width);
        double cardWidth = Math.Max(0, (availableSize.Width - (columns - 1) * spacing) / columns);
        rowHeights = new double[(Children.Count + columns - 1) / columns];
        for (int index = 0; index < Children.Count; index++)
        {
            var card = Children[index];
            card.Measure(new Size(cardWidth, double.PositiveInfinity));
            int row = index / columns;
            rowHeights[row] = Math.Max(rowHeights[row], card.DesiredSize.Height);
        }
        double width = double.IsFinite(availableSize.Width) ? availableSize.Width
            : Children.Select(card => card.DesiredSize.Width).DefaultIfEmpty().Max() * columns + (columns - 1) * spacing;
        return new Size(width, rowHeights.Sum() + Math.Max(0, rowHeights.Length - 1) * spacing);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double width = Math.Max(0, (finalSize.Width - (columns - 1) * spacing) / columns);
        double y = 0;
        for (int row = 0; row < rowHeights.Length; row++)
        {
            for (int column = 0; column < columns && row * columns + column < Children.Count; column++)
                Children[row * columns + column].Arrange(new Rect(column * (width + spacing), y, width, rowHeights[row]));
            y += rowHeights[row] + spacing;
        }
        return finalSize;
    }
}
