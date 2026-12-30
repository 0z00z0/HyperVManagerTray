using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.UI;

/// <summary>The (i) control: explains the process beside it when chosen.</summary>
internal static class InfoButton
{
    /// <param name="text">Short lines: none is wrapped.</param>
    public static Button Create(string text)
    {
        // The standard flyout is too narrow for a whole line.
        var wide = new Style(typeof(FlyoutPresenter));
        wide.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 720.0));
        var button = new Button
        {
            Content         = new FontIcon { Glyph = "\uE946", FontSize = 14 },
            Padding         = new Thickness(6),
            Background      = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Flyout = new Flyout
            {
                // The weight is stated, because a flyout takes over that of the title it opens from.
                Content = new TextBlock { Text = InfoText.Fit(text), TextWrapping = TextWrapping.NoWrap, FontWeight = FontWeights.Normal },
                FlyoutPresenterStyle      = wide,
                ShouldConstrainToRootBounds = false,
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
