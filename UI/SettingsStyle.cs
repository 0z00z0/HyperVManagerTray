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

    /// <summary>A section that always shows: a tinted heading, its text, and room for its cards.</summary>
    /// <param name="help">Short lines for the (i) after the title; null for none.</param>
    public static StackPanel Section(string title, string glyph, string text, string? help, int step = 0)
    {
        var heading = HeaderContent(title, glyph, text, help, step);
        var band = new Border
        {
            BorderThickness = new Thickness(3, 0, 0, 0), CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 8, 12, 8), Child = heading,
        };
        void Paint()
        {
            var dark = band.ActualTheme == ElementTheme.Dark;
            band.Background  = AppColors.HeadingTint(step, dark);
            band.BorderBrush = AppColors.HeadingBlue(step, dark);
        }
        band.Loaded             += (_, _) => Paint();
        band.ActualThemeChanged += (_, _) => Paint();
        Paint();

        var section = new StackPanel { Spacing = 10 };
        section.Children.Add(band);
        // Cards slide when one above them appears or goes.
        section.ChildrenTransitions = [new RepositionThemeTransition { IsStaggeringEnabled = false }];
        return section;
    }

    /// <summary>The same heading as <see cref="Section"/> as a card that opens and closes over <paramref name="body"/>.</summary>
    /// <param name="changed">Told when the person opens or closes it.</param>
    public static Expander Collapsible(string title, string glyph, string text, string? help, int step,
        bool expanded, Action<bool> changed, StackPanel body)
    {
        body.ChildrenTransitions = [new RepositionThemeTransition { IsStaggeringEnabled = false }];
        var group = new Expander
        {
            Header = HeaderContent(title, glyph, text, help, step), Content = body, IsExpanded = expanded,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Resources = Chrome(step),
        };
        AutomationProperties.SetName(group, title);
        group.RegisterPropertyChangedCallback(Expander.IsExpandedProperty, (_, _) => changed(group.IsExpanded));
        return group;
    }

    /// <summary>The icon, title, (i) and one line of text of a heading, in the blue of <paramref name="step"/>.</summary>
    private static StackPanel HeaderContent(string title, string glyph, string text, string? help, int step)
    {
        var name = new TextBlock
        {
            Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetHeadingLevel(name, AutomationHeadingLevel.Level1);
        var icon = Icon(glyph, 18);
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        line.Children.Add(icon);
        line.Children.Add(name);
        if (help is not null) line.Children.Add(InfoButton.Create(help));

        var content = new StackPanel { Spacing = 2 };
        content.Children.Add(line);
        if (text.Length > 0)
        {
            var small = Small(text);
            small.Margin = new Thickness(28, 0, 0, 0);
            content.Children.Add(small);
        }
        void Paint()
        {
            var blue = AppColors.HeadingBlue(step, content.ActualTheme == ElementTheme.Dark);
            name.Foreground = blue;
            icon.Foreground = blue;
        }
        content.Loaded             += (_, _) => Paint();
        content.ActualThemeChanged += (_, _) => Paint();
        Paint();
        return content;
    }

    /// <summary>The group's own look for the in-box expander, in both themes: a tinted header with a bar at its edge, and a bare body.</summary>
    private static ResourceDictionary Chrome(int step)
    {
        static ResourceDictionary Look(int step, bool dark)
        {
            var tint  = AppColors.HeadingTint(step, dark);
            var hover = AppColors.HeadingTint(step, dark, 0x40);
            var blue  = AppColors.HeadingBlue(step, dark);
            var none  = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            return new ResourceDictionary
            {
                ["ExpanderHeaderBackground"]              = tint,
                ["ExpanderHeaderBackgroundPointerOver"]   = hover,
                ["ExpanderHeaderBackgroundPressed"]       = hover,
                ["ExpanderHeaderBorderBrush"]             = blue,
                ["ExpanderHeaderBorderBrushPointerOver"]  = blue,
                ["ExpanderHeaderBorderBrushPressed"]      = blue,
                ["ExpanderHeaderBorderThickness"]         = new Thickness(3, 0, 0, 0),
                ["ExpanderChevronForeground"]             = blue,
                ["ExpanderChevronPointerOverForeground"]  = blue,
                ["ExpanderChevronPressedForeground"]      = blue,
                ["ExpanderContentBackground"]             = none,
                ["ExpanderContentBorderBrush"]            = none,
                ["ExpanderContentBorderThickness"]        = new Thickness(0),
                ["ExpanderContentPadding"]                = new Thickness(0, 10, 0, 0),
            };
        }
        var chrome = new ResourceDictionary();
        chrome.ThemeDictionaries["Default"] = Look(step, dark: true);
        chrome.ThemeDictionaries["Light"]   = Look(step, dark: false);
        return chrome;
    }

    /// <summary>Neutral card look for an expander inside a group, undoing the group's inherited blue chrome.</summary>
    public static ResourceDictionary PlainChrome()
    {
        static ResourceDictionary Look(bool dark)
        {
            static SolidColorBrush Argb(byte a, byte r, byte g, byte b) => new(Windows.UI.Color.FromArgb(a, r, g, b));
            var fill   = dark ? Argb(0x0D, 255, 255, 255) : Argb(0xB3, 255, 255, 255);
            var hover  = dark ? Argb(0x14, 255, 255, 255) : Argb(0x80, 255, 255, 255);
            var stroke = dark ? Argb(0x19, 0, 0, 0) : Argb(0x0F, 0, 0, 0);
            var text   = dark ? Argb(0xFF, 255, 255, 255) : Argb(0xE4, 0, 0, 0);
            var none   = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            return new ResourceDictionary
            {
                ["ExpanderHeaderBackground"]              = fill,
                ["ExpanderHeaderBackgroundPointerOver"]   = hover,
                ["ExpanderHeaderBackgroundPressed"]       = hover,
                ["ExpanderHeaderBorderBrush"]             = stroke,
                ["ExpanderHeaderBorderBrushPointerOver"]  = stroke,
                ["ExpanderHeaderBorderBrushPressed"]      = stroke,
                ["ExpanderHeaderBorderThickness"]         = new Thickness(1),
                ["ExpanderChevronForeground"]             = text,
                ["ExpanderChevronPointerOverForeground"]  = text,
                ["ExpanderChevronPressedForeground"]      = text,
                ["ExpanderContentBackground"]             = none,
                ["ExpanderContentBorderBrush"]            = stroke,
                ["ExpanderContentBorderThickness"]        = new Thickness(1, 0, 1, 1),
                ["ExpanderContentPadding"]                = new Thickness(16),
            };
        }
        var chrome = new ResourceDictionary();
        chrome.ThemeDictionaries["Default"] = Look(dark: true);
        chrome.ThemeDictionaries["Light"]   = Look(dark: false);
        return chrome;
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
