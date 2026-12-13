using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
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

public sealed record SettingsThemePalette(
    string WindowBg,
    string SidebarBg,
    string CardBg,
    string CardBorder,
    string ControlBg,
    string ControlBorder,
    string ControlHover,
    string NavSelected,
    string NavHover,
    string TextPrimary,
    string TextSecondary,
    string Accent,
    string AccentHover,
    string AccentText,
    string DangerBg,
    string DangerBorder,
    string DangerText,
    string Divider,
    string ToggleOffTrack,
    string ToggleThumb);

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

    public static readonly SettingsThemePalette SettingsDarkPalette = new(
        WindowBg: "#11141C",
        SidebarBg: "#0D1017",
        CardBg: "#171B26",
        CardBorder: "#252C3D",
        ControlBg: "#0F131C",
        ControlBorder: "#333C52",
        ControlHover: "#22293A",
        NavSelected: "#1E2638",
        NavHover: "#161C29",
        TextPrimary: "#F3F4F6",
        TextSecondary: "#9CA3AF",
        Accent: "#22C55E",
        AccentHover: "#34D399",
        AccentText: "#09110D",
        DangerBg: "#2B181E",
        DangerBorder: "#7F1D1D",
        DangerText: "#FCA5A5",
        Divider: "#222938",
        ToggleOffTrack: "#374151",
        ToggleThumb: "#F9FAFB");

    public static readonly SettingsThemePalette SettingsLightPalette = new(
        WindowBg: "#F3F4F6",
        SidebarBg: "#EAEDF2",
        CardBg: "#FFFFFF",
        CardBorder: "#E2E6EE",
        ControlBg: "#F9FAFB",
        ControlBorder: "#CBD5E1",
        ControlHover: "#EEF2F7",
        NavSelected: "#E1E7F0",
        NavHover: "#E8ECF3",
        TextPrimary: "#111827",
        TextSecondary: "#4B5563",
        Accent: "#16A34A",
        AccentHover: "#15803D",
        AccentText: "#FFFFFF",
        DangerBg: "#FEF2F2",
        DangerBorder: "#FECACA",
        DangerText: "#B91C1C",
        Divider: "#E5E7EB",
        ToggleOffTrack: "#CBD5E1",
        ToggleThumb: "#FFFFFF");

    public static FluentThemePalette GetPalette(bool isLight) =>
        isLight ? LightPalette : DarkPalette;

    public static SettingsThemePalette GetSettingsPalette(bool isLight) =>
        isLight ? SettingsLightPalette : SettingsDarkPalette;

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

    public static void ApplySettingsTheme(ResourceDictionary resources, bool isLight)
    {
        if (resources is null)
            return;

        var palette = GetSettingsPalette(isLight);
        resources["SettingsWindowBgBrush"] = CreateFrozenBrush(palette.WindowBg);
        resources["SettingsSidebarBgBrush"] = CreateFrozenBrush(palette.SidebarBg);
        resources["SettingsCardBgBrush"] = CreateFrozenBrush(palette.CardBg);
        resources["SettingsCardBorderBrush"] = CreateFrozenBrush(palette.CardBorder);
        resources["SettingsControlBgBrush"] = CreateFrozenBrush(palette.ControlBg);
        resources["SettingsControlBorderBrush"] = CreateFrozenBrush(palette.ControlBorder);
        resources["SettingsControlHoverBrush"] = CreateFrozenBrush(palette.ControlHover);
        resources["SettingsNavSelectedBrush"] = CreateFrozenBrush(palette.NavSelected);
        resources["SettingsNavHoverBrush"] = CreateFrozenBrush(palette.NavHover);
        resources["SettingsTextPrimaryBrush"] = CreateFrozenBrush(palette.TextPrimary);
        resources["SettingsTextSecondaryBrush"] = CreateFrozenBrush(palette.TextSecondary);
        resources["SettingsAccentBrush"] = CreateFrozenBrush(palette.Accent);
        resources["SettingsAccentHoverBrush"] = CreateFrozenBrush(palette.AccentHover);
        resources["SettingsAccentTextBrush"] = CreateFrozenBrush(palette.AccentText);
        resources["SettingsDangerBgBrush"] = CreateFrozenBrush(palette.DangerBg);
        resources["SettingsDangerBorderBrush"] = CreateFrozenBrush(palette.DangerBorder);
        resources["SettingsDangerTextBrush"] = CreateFrozenBrush(palette.DangerText);
        resources["SettingsDividerBrush"] = CreateFrozenBrush(palette.Divider);
        resources["SettingsToggleOffTrackBrush"] = CreateFrozenBrush(palette.ToggleOffTrack);
        resources["SettingsToggleThumbBrush"] = CreateFrozenBrush(palette.ToggleThumb);
    }

    public static bool IsWindowsAppsLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
        }
        catch
        {
            return false;
        }
    }

    public static void ApplyWindowTitleBarTheme(Window window, bool isLight)
    {
        if (window is null)
            return;

        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
                return;

            int useDark = isLight ? 0 : 1;
            const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
            const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

            int hr = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));
            if (hr != 0)
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref useDark, sizeof(int));
        }
        catch
        {
            // Ignore title bar theming errors on unsupported Windows builds
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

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
