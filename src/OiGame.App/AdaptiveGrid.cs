using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OiGame.App;

internal static class AdaptiveGrid
{
    internal static void Arrange(Grid grid, double width, double itemWidth, int maxColumns)
    {
        var count = grid.Children.Count;
        if (count == 0) return;
        var gap = grid.ColumnSpacing;
        var columns = Math.Clamp((int)((width + gap) / (itemWidth + gap)), 1, Math.Min(count, maxColumns));
        var rows = (count + columns - 1) / columns;
        // Use the fewest columns that still fit the same number of rows.
        columns = (count + rows - 1) / rows;
        if (grid.ColumnDefinitions.Count != columns || grid.RowDefinitions.Count != rows)
        {
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            for (var i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new());
            for (var i = 0; i < rows; i++) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        }
        for (var i = 0; i < count; i++)
        {
            var item = (FrameworkElement)grid.Children[i];
            Grid.SetColumn(item, i % columns);
            Grid.SetRow(item, i / columns);
        }
    }
}
