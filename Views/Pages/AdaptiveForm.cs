using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SteamCNGameLauncher.Views.Pages;

internal static class AdaptiveForm
{
    // 仅用于单行且每列一个控件的表单。保留原有控件实例、绑定和键盘顺序。
    public static void StackWhenNarrow(Grid grid, double threshold)
    {
        var widths = grid.ColumnDefinitions.Select(column => column.Width).ToArray();
        double spacing = grid.ColumnSpacing;
        bool stacked = false;
        grid.SizeChanged += (_, e) =>
        {
            bool narrow = e.NewSize.Width < threshold;
            if (stacked == narrow) return;
            stacked = narrow;
            grid.RowDefinitions.Clear();
            grid.RowSpacing = narrow ? 8 : 0;
            grid.ColumnSpacing = narrow ? 0 : spacing;
            for (int i = 0; i < widths.Length; ++i)
            {
                grid.ColumnDefinitions[i].Width = !narrow ? widths[i]
                    : i == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
                if (narrow) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var child = (FrameworkElement)grid.Children[i];
                Grid.SetRow(child, narrow ? i : 0);
                Grid.SetColumn(child, narrow ? 0 : i);
            }
        };
    }
}
