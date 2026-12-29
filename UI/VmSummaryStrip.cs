using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.UI;

/// <summary>A VM's hardware in small type: an icon, a value and, where there is a whole to compare with, a
/// meter of eight cells. The label is in the tooltip. The state has a badge of its own.</summary>
internal static class VmSummaryStrip
{
    private const int Cells = 8, Gap = 14, LineGap = 6;

    public static StackPanel Create(IReadOnlyList<SummaryItem> items)
    {
        var rows = new StackPanel { Spacing = LineGap };
        foreach (var row in VmSummaryUi.Rows([.. items.Where(i => i.Icon != SummaryIcon.State)]))
            rows.Children.Add(VmSummaryUi.IsNetwork(row[0]) ? NetworkRow(row) : HardwareRow(row));
        return rows;
    }

    public static Border State(string state)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        panel.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = AppColors.ForState(state), VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(new TextBlock { Text = state, FontSize = 11, FontWeight = SmallText.Weight, VerticalAlignment = VerticalAlignment.Center });
        var badge = new Border
        {
            Child = panel, CornerRadius = new CornerRadius(10), Padding = new Thickness(9, 2, 9, 3),
            Background = state == "Running" ? AppColors.BadgeActiveBrush : AppColors.BadgeInactiveBrush,
        };
        ToolTipService.SetToolTip(badge, "State");
        AutomationProperties.SetName(badge, $"State: {state}");
        return badge;
    }

    private static ControlStrip HardwareRow(IReadOnlyList<SummaryItem> items)
    {
        var strip = new ControlStrip { Spacing = Gap, LineSpacing = LineGap };
        foreach (var item in items) strip.Children.Add(Item(item));
        return strip;
    }

    /// <summary>Long switch names are cut short, so the address keeps its place. The tooltip has them all.</summary>
    private static Grid NetworkRow(IReadOnlyList<SummaryItem> items)
    {
        var row = new Grid { ColumnSpacing = Gap, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var item in items) AddColumn(row, Item(item), gives: item.Icon == SummaryIcon.Network);
        return row;
    }

    /// <param name="gives">Whether the column gives way when there is too little room.</param>
    private static void AddColumn(Grid grid, FrameworkElement element, bool gives)
    {
        Grid.SetColumn(element, grid.ColumnDefinitions.Count);
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = gives ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        grid.Children.Add(element);
    }

    private static Border Item(SummaryItem item)
    {
        var panel = new Grid { ColumnSpacing = 5 };
        AddColumn(panel, Icon(item), gives: false);
        var value = new TextBlock
        {
            Text = item.Value, FontSize = 11, FontWeight = SmallText.Weight, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        AddColumn(panel, value, gives: true);
        if (item.Note.Length > 0)
            AddColumn(panel, new TextBlock
            {
                Text = item.Note, FontSize = 11, FontWeight = SmallText.Weight, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center,
            }, gives: false);
        if (item.Fraction is { } fraction) AddColumn(panel, Meter(fraction), gives: false);

        // A transparent background makes the gaps between the parts show the tooltip too.
        var border = new Border { Child = panel, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        ToolTipService.SetToolTip(border, item.Tooltip);
        AutomationProperties.SetName(border, item.Icon == SummaryIcon.Address ? $"IP address: {item.Value}" : item.Tooltip);
        return border;
    }

    private static FontIcon Icon(SummaryItem item) => new()
    {
        Glyph = item.Icon switch
        {
            SummaryIcon.Processor => "\uEEA1",
            SummaryIcon.Memory    => "\uEEA0",
            SummaryIcon.Disk      => "\uEDA2",
            SummaryIcon.Network   => "\uE839",
            _                     => "\uE774",
        },
        FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
        Foreground = item.Icon == SummaryIcon.Address ? AppColors.IndicatorGreenBrush : AppColors.IconBrush,
    };

    private static StackPanel Meter(double fraction)
    {
        var meter = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        int lit = Math.Clamp((int)Math.Ceiling(fraction * Cells), 1, Cells);
        for (int i = 0; i < Cells; i++)
            meter.Children.Add(new Rectangle
            {
                Width = 3, Height = 9, Fill = i < lit ? AppColors.ForLoad(fraction) : AppColors.IndicatorGreyBrush,
                Opacity = i < lit ? 1 : 0.3,
            });
        return meter;
    }
}
