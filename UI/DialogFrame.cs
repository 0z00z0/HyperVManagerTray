using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.UI;

/// <summary>The frame of a resizable window that holds its owner back until it is closed. A ContentDialog cannot be
/// resized.</summary>
internal static class DialogFrame
{
    private const int OwnerIndex = -8;   // GWLP_HWNDPARENT

    /// <summary>A heading, the content, and two buttons at the bottom right.</summary>
    public static Grid Layout(ElementTheme theme, string title, string help, StackPanel content, Button accept, Button close)
    {
        content.Children.Insert(0, new ContentControl
        {
            Content = InfoButton.Title(title, help), FontSize = 20, FontWeight = FontWeights.SemiBold,
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(accept);
        buttons.Children.Add(close);

        var root = new Grid { Padding = new Thickness(24, 16, 24, 20), RowSpacing = 8, RequestedTheme = theme };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(buttons, 1);
        root.Children.Add(content);
        root.Children.Add(buttons);
        return root;
    }

    /// <summary>Centres the app's smaller type in a text box.</summary>
    public static readonly Thickness BoxPadding = new(10, 7, 10, 5);

    /// <summary>A box for a path, with Browse after it.</summary>
    /// <param name="name">What a screen reader calls the box.</param>
    public static (Grid Row, TextBox Box, Button Browse) FolderRow(string text, string placeholder, string name)
    {
        var box = new TextBox { Text = text, PlaceholderText = placeholder, Padding = BoxPadding };
        AutomationProperties.SetName(box, name);
        var pick = new Button { Content = "Browse…", VerticalAlignment = VerticalAlignment.Stretch };
        var row  = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(pick, 1);
        row.Children.Add(box);
        row.Children.Add(pick);
        return (row, box, pick);
    }

    /// <summary>Where a refusal is shown. Two lines are reserved, so it never moves the buttons.</summary>
    public static TextBlock RefusalLine() => new()
    {
        TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
        Foreground = AppColors.IndicatorRedBrush, MinHeight = 38,
    };

    /// <summary>Shows the window, as wide as its content needs between the last two widths given.</summary>
    /// <param name="minWidth">DIP; null for the width it opens with.</param>
    /// <param name="prepare">Runs when text can be measured, before the size is worked out.</param>
    /// <param name="closed">Runs once, however the window is closed.</param>
    public static void Show(Window window, Window owner, Grid root, string title, Button close,
        int? minWidth, int openAtLeast, int openAtMost, Action? prepare, Action closed)
    {
        window.Title          = $"{AppInfo.Name} — {title}";
        window.SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        window.Content        = root;
        close.Click  += (_, _) => window.Close();
        root.KeyDown += (_, e) => { if (e.Key == VirtualKey.Escape) { e.Handled = true; window.Close(); } };

        // The app's typeface reaches the text only once it is laid out in the window.
        root.UpdateLayout();
        prepare?.Invoke();
        var presenter = Place(window, owner, root, minWidth, openAtLeast, openAtMost);

        var ownerClosing = false;
        void CloseWithOwner(object sender, WindowEventArgs e) { ownerClosing = true; window.Close(); }
        owner.Closed += CloseWithOwner;
        window.Closed += (_, _) =>
        {
            owner.Closed -= CloseWithOwner;
            // Without this Windows may bring another app forward instead of the owner.
            presenter.IsModal = false;
            if (!ownerClosing) owner.Activate();
            closed();
        };

        window.Activate();
        presenter.IsModal = true;   // holds the owner back only when set on a window that is shown
        close.Focus(FocusState.Programmatic);
    }

    /// <summary>Puts the cursor in the box with its text selected, so typing replaces it. Call after <see cref="Show"/>.</summary>
    public static void StartIn(TextBox box)
    {
        box.Focus(FocusState.Programmatic);
        box.SelectAll();
    }

    public static nint Handle(Window window) => Microsoft.UI.Win32Interop.GetWindowFromWindowId(window.AppWindow.Id);

    /// <summary>Sizes the window to its content and centres it on its owner.</summary>
    private static OverlappedPresenter Place(Window window, Window owner, Grid root, int? minWidth, int openAtLeast, int openAtMost)
    {
        root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width  = Math.Clamp(Math.Ceiling(root.DesiredSize.Width), openAtLeast, openAtMost);
        var height = Math.Ceiling(root.DesiredSize.Height);

        SetWindowLongPtr(Handle(window), OwnerIndex, Handle(owner));
        var presenter = OverlappedPresenter.CreateForDialog();
        window.AppWindow.SetPresenter(presenter);
        presenter.IsResizable = true;

        // First onto the owner's monitor, whose scale then applies.
        var (at, size) = (owner.AppWindow.Position, owner.AppWindow.Size);
        window.AppWindow.Move(at);
        var scale = NativeMethods.ClampRectToNearestMonitor(at.X, at.Y, size.Width, size.Height).Scale;
        window.AppWindow.ResizeClient(new SizeInt32((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale)));
        var outer = window.AppWindow.Size;
        // The minimum is in pixels, so it follows the scale of the monitor.
        var least = (Width: minWidth ?? outer.Width / scale, Height: outer.Height / scale);
        void Limit(double by)
        {
            presenter.PreferredMinimumWidth  = (int)Math.Ceiling(least.Width * by);
            presenter.PreferredMinimumHeight = (int)Math.Ceiling(least.Height * by);
        }
        Limit(scale);
        root.XamlRoot.Changed += (changed, _) => { if (changed.RasterizationScale != scale) Limit(scale = changed.RasterizationScale); };

        var fit = NativeMethods.ClampRectToNearestMonitor(at.X + (size.Width - outer.Width) / 2,
            at.Y + (size.Height - outer.Height) / 2, outer.Width, outer.Height);
        window.AppWindow.MoveAndResize(new RectInt32(fit.X, fit.Y, fit.W, fit.H));
        // Microsoft.UI.Windowing has a type of the same name.
        Helpers.TitleBarTheme.Apply(window.AppWindow, root.ActualTheme);
        return presenter;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);
}
