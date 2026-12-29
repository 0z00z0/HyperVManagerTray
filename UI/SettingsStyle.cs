using System.Numerics;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.UI;

/// <summary>The look of a Settings tab: section headings, cards, dividers and buttons. Colours come from the theme;
/// the app's blue is only used for headings, icons and the edge of the card under the pointer.</summary>
internal static class SettingsStyle
{
    private const float RestDepth = 4, HoverDepth = 16;
    private static readonly TimeSpan Fade = TimeSpan.FromMilliseconds(150);

    /// <summary>A section: a tinted heading, one line about what it holds, and room for its cards.</summary>
    /// <param name="help">Short lines for the (i) after the title.</param>
    public static StackPanel Section(string title, string glyph, string text, string help)
    {
        var name = new TextBlock
        {
            Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetHeadingLevel(name, AutomationHeadingLevel.Level1);
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        line.Children.Add(Icon(glyph, 18));
        line.Children.Add(name);
        line.Children.Add(InfoButton.Create(help));

        var section = new StackPanel { Spacing = 10 };
        section.Children.Add(new Border
        {
            Background = AppColors.HeadingTintBrush, BorderBrush = AppColors.IconBrush, BorderThickness = new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 6, 12, 6), Child = line,
        });
        section.Children.Add(Small(text));
        // Cards slide when one above them appears or goes.
        section.ChildrenTransitions = [new RepositionThemeTransition { IsStaggeringEnabled = false }];
        return section;
    }

    /// <summary>The heading of a group inside a section.</summary>
    public static Border Group(string title)
    {
        var name = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(name, AutomationHeadingLevel.Level2);
        return new Border
        {
            BorderBrush = AppColors.IconBrush, BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(9, 0, 0, 0),
            Margin = new Thickness(0, 8, 0, 0), Child = name,
        };
    }

    /// <summary>A raised surface that lifts slightly under the pointer.</summary>
    public static Border Card(UIElement child)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 12, 14, 12), BorderThickness = new Thickness(1),
            Child = child, Shadow = new ThemeShadow(),
            BackgroundTransition  = new BrushTransition { Duration = Fade },
            TranslationTransition = new Vector3Transition { Duration = Fade },
        };
        var over = false;
        void Paint()
        {
            card.Background  = Theme(over ? "CardBackgroundFillColorSecondaryBrush" : "CardBackgroundFillColorDefaultBrush");
            card.BorderBrush = over ? AppColors.HoverStrokeBrush : Theme("CardStrokeColorDefaultBrush");
            // Setting a depth ends the process when the app has no window on screen yet.
            if (card.IsLoaded) card.Translation = new Vector3(0, 0, over ? HoverDepth : RestDepth);
        }
        card.Loaded             += (_, _) => Paint();
        card.PointerEntered     += (_, _) => { over = true; Paint(); };
        card.PointerExited      += (_, _) => { over = false; Paint(); };
        card.ActualThemeChanged += (_, _) => Paint();
        Paint();
        return card;
    }

    /// <summary>A thin line between the parts of a card.</summary>
    public static Border Divider()
    {
        var line = new Border { Height = 1, Margin = new Thickness(0, 2, 0, 2) };
        void Paint() => line.Background = Theme("DividerStrokeColorDefaultBrush");
        line.ActualThemeChanged += (_, _) => Paint();
        Paint();
        return line;
    }

    /// <summary>The top line of a card: an icon, a name that gives way, and something at the right edge.</summary>
    public static Grid Title(string glyph, string text, FrameworkElement end)
    {
        var name = new TextBlock
        {
            Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTipService.SetToolTip(name, text);
        var row = new Grid { ColumnSpacing = 10, MinHeight = 24 };
        foreach (var (part, width) in new (FrameworkElement, GridLength)[]
            { (Icon(glyph, 16), GridLength.Auto), (name, new GridLength(1, GridUnitType.Star)), (end, GridLength.Auto) })
        {
            Grid.SetColumn(part, row.ColumnDefinitions.Count);
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            row.Children.Add(part);
        }
        return row;
    }

    /// <summary>A button with an icon before its caption.</summary>
    public static Button Action(string glyph, string caption)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var icon = Icon(glyph, 14);
        content.Children.Add(icon);
        content.Children.Add(new TextBlock { Text = caption });
        var button = new Button { Content = content };
        // The theme fades only the caption of a button that is off.
        button.IsEnabledChanged += (_, _) => icon.Opacity = button.IsEnabled ? 1 : 0.4;
        AutomationProperties.SetName(button, caption);
        return button;
    }

    public static TextBlock Small(string text) => new()
    {
        Text = text, FontSize = 12, FontWeight = SmallText.Weight, Opacity = 0.75, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(2, 0, 0, 2),
    };

    private static FontIcon Icon(string glyph, double size)
    {
        var icon = new FontIcon
        {
            Glyph = glyph, FontSize = size, Foreground = AppColors.IconBrush, VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        return icon;
    }

    private static Brush Theme(string key) => (Brush)Application.Current.Resources[key];
}
