using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HyperVManagerTray.UI;

/// <summary>The (i) control: explains the process beside it when chosen.</summary>
internal static class InfoButton
{
    public static Button Create(string text)
    {
        var button = new Button
        {
            Content         = new FontIcon { Glyph = "\uE946", FontSize = 14 },
            Padding         = new Thickness(6),
            Background      = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Flyout = new Flyout
            {
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 340 },
            },
        };
        AutomationProperties.SetName(button, "Information");
        return button;
    }

    /// <summary>A dialog title with the control after it.</summary>
    public static StackPanel Title(string title, string help)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 440 });
        panel.Children.Add(Create(help));
        return panel;
    }
}
