using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace HyperVManagerTray.Helpers;

/// <summary>
/// Shared colour constants and pre-allocated brushes (avoids allocating brushes on every UI
/// refresh).  Uses the same palette as LenovoTray for visual consistency across both tray apps.
/// </summary>
internal static class AppColors
{
    // ── Semantic state ──────────────────────────────────────────────────────────
    internal static readonly Color Green  = Color.FromArgb(255, 0x10, 0xB9, 0x81);  // running
    internal static readonly Color Orange = Color.FromArgb(255, 0xFF, 0x8C, 0x00);  // paused / saved
    internal static readonly Color Grey   = Color.FromArgb(255, 0x9E, 0x9E, 0x9E);  // off
    internal static readonly Color DangerRed = Color.FromArgb(255, 0xE2, 0x00, 0x1A); // high load / error

    internal static readonly Color Blue = Color.FromArgb(255, 0x3B, 0x7E, 0xC4);      // the app icon and the navigation icons

    // ── Badge backgrounds (semi-transparent fills) ──────────────────────────────
    internal static readonly SolidColorBrush BadgeActiveBrush   = new(Color.FromArgb(20, 0x10, 0xB9, 0x81));
    internal static readonly SolidColorBrush BadgeInactiveBrush = new(Color.FromArgb(12, 0x80, 0x80, 0x80));

    // ── State indicator dots ────────────────────────────────────────────────────
    internal static readonly SolidColorBrush IndicatorGreenBrush  = new(Green);
    internal static readonly SolidColorBrush IndicatorOrangeBrush = new(Orange);
    internal static readonly SolidColorBrush IndicatorGreyBrush   = new(Grey);
    internal static readonly SolidColorBrush IndicatorRedBrush    = new(DangerRed);  // failed VM power action

    // ── Progress-bar / meter fills (by load) ────────────────────────────────────
    internal static readonly SolidColorBrush GaugeLowBrush  = new(Green);      // ≤ 50 %
    internal static readonly SolidColorBrush GaugeMedBrush  = new(Orange);     // ≤ 85 %
    internal static readonly SolidColorBrush GaugeHighBrush = new(DangerRed);  // > 85 %

    // ── Icons beside a value ────────────────────────────────────────────────────
    internal static readonly SolidColorBrush IconBrush = new(Blue);

    // ── Tints of the app's blue, thin enough for both themes ────────────────────
    internal static readonly SolidColorBrush HeadingTintBrush = new(Color.FromArgb(0x26, Blue.R, Blue.G, Blue.B));
    internal static readonly SolidColorBrush HoverStrokeBrush = new(Color.FromArgb(0x80, Blue.R, Blue.G, Blue.B));

    /// <summary>The colour of a meter that is <paramref name="fraction"/> full.</summary>
    internal static SolidColorBrush ForLoad(double fraction) =>
        fraction <= 0.5 ? GaugeLowBrush : fraction <= 0.85 ? GaugeMedBrush : GaugeHighBrush;

    /// <summary>The colour of a VM state, as <see cref="WmiVmMapper.MapState"/> names it.</summary>
    internal static SolidColorBrush ForState(string state) => state.ToUpperInvariant() switch
    {
        "RUNNING"           => IndicatorGreenBrush,
        "PAUSED" or "SAVED" => IndicatorOrangeBrush,
        _                   => IndicatorGreyBrush,
    };
}
