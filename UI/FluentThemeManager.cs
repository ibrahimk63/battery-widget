using System.Windows;
using System.Windows.Media;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;

namespace BatteryWidget.UI;

public sealed record FluentThemePalette(
    string MenuSurface,
    string MenuBorder,
    string MenuForeground,
    string MenuMutedIcon,
    string MenuHover,
    string MenuPressed,
    string MenuSeparator,
    string MenuDangerForeground,
    string MenuDangerHover,
    string MenuOuterShadow,
    string ToolTipSurface,
    string ToolTipBorder,
    string ToolTipForeground,
    string ToolTipOuterShadow);

public static class FluentThemeManager
{
    public static readonly FluentThemePalette DarkPalette = new(
        MenuSurface: "#F51B1F2A",
        MenuBorder: "#2AFFFFFF",
        MenuForeground: "#F3F4F6",
        MenuMutedIcon: "#9CA3AF",
        MenuHover: "#1AFFFFFF",
        MenuPressed: "#26FFFFFF",
        MenuSeparator: "#1EFFFFFF",
        MenuDangerForeground: "#F87171",
        MenuDangerHover: "#28EF4444",
        MenuOuterShadow: "#44000000",
        ToolTipSurface: "#F51B1F2A",
        ToolTipBorder: "#2EFFFFFF",
        ToolTipForeground: "#F3F4F6",
        ToolTipOuterShadow: "#38000000");

    public static readonly FluentThemePalette LightPalette = new(
        MenuSurface: "#F8FFFFFF",
        MenuBorder: "#22000000",
        MenuForeground: "#111827",
        MenuMutedIcon: "#6B7280",
        MenuHover: "#0F000000",
        MenuPressed: "#18000000",
        MenuSeparator: "#16000000",
        MenuDangerForeground: "#DC2626",
        MenuDangerHover: "#1CEF4444",
        MenuOuterShadow: "#24000000",
        ToolTipSurface: "#F8FFFFFF",
        ToolTipBorder: "#22000000",
        ToolTipForeground: "#111827",
        ToolTipOuterShadow: "#20000000");

    public static FluentThemePalette GetPalette(bool isLight) =>
        isLight ? LightPalette : DarkPalette;

    public static void ApplyToResources(ResourceDictionary resources, bool isLight)
    {
        if (resources is null)
            return;

        var palette = GetPalette(isLight);
        resources["MenuSurfaceBrush"] = CreateFrozenBrush(palette.MenuSurface);
        resources["MenuBorderBrush"] = CreateFrozenBrush(palette.MenuBorder);
        resources["MenuForegroundBrush"] = CreateFrozenBrush(palette.MenuForeground);
        resources["MenuMutedIconBrush"] = CreateFrozenBrush(palette.MenuMutedIcon);
        resources["MenuHoverBrush"] = CreateFrozenBrush(palette.MenuHover);
        resources["MenuPressedBrush"] = CreateFrozenBrush(palette.MenuPressed);
        resources["MenuSeparatorBrush"] = CreateFrozenBrush(palette.MenuSeparator);
        resources["MenuDangerForegroundBrush"] = CreateFrozenBrush(palette.MenuDangerForeground);
        resources["MenuDangerHoverBrush"] = CreateFrozenBrush(palette.MenuDangerHover);
        resources["MenuOuterShadowBrush"] = CreateFrozenBrush(palette.MenuOuterShadow);
        resources["ToolTipSurfaceBrush"] = CreateFrozenBrush(palette.ToolTipSurface);
        resources["ToolTipBorderBrush"] = CreateFrozenBrush(palette.ToolTipBorder);
        resources["ToolTipForegroundBrush"] = CreateFrozenBrush(palette.ToolTipForeground);
        resources["ToolTipOuterShadowBrush"] = CreateFrozenBrush(palette.ToolTipOuterShadow);
    }

    public static string FormatHideDeviceHeader(string? deviceName)
    {
        string clean = (deviceName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean))
            return "Bu Cihazı Gizle";

        if (clean.Length > 20)
            clean = clean[..19] + "…";

        return $"{clean} — Gizle";
    }

    private static SolidColorBrush CreateFrozenBrush(string hex)
    {
        var brush = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
