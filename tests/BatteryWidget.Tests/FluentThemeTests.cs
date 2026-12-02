using System.Windows;
using System.Windows.Media;
using BatteryWidget.UI;
using Xunit;

namespace BatteryWidget.Tests;

public class FluentThemeTests
{
    [Fact]
    public void FluentThemeManager_GetPalette_ReturnsDistinctDarkAndLightPalettes()
    {
        var dark = FluentThemeManager.GetPalette(isLight: false);
        var light = FluentThemeManager.GetPalette(isLight: true);

        Assert.NotEqual(dark.MenuSurface, light.MenuSurface);
        Assert.NotEqual(dark.MenuForeground, light.MenuForeground);
        Assert.NotEqual(dark.ToolTipSurface, light.ToolTipSurface);
        Assert.NotEqual(dark.ToolTipForeground, light.ToolTipForeground);
    }

    [Fact]
    public void FluentThemeManager_ApplyToResources_PopulatesAllFrozenBrushes()
    {
        var resources = new ResourceDictionary();
        string[] keys =
        [
            "MenuSurfaceBrush",
            "MenuBorderBrush",
            "MenuForegroundBrush",
            "MenuMutedIconBrush",
            "MenuHoverBrush",
            "MenuPressedBrush",
            "MenuSeparatorBrush",
            "MenuDangerForegroundBrush",
            "MenuDangerHoverBrush",
            "ToolTipSurfaceBrush",
            "ToolTipBorderBrush",
            "ToolTipForegroundBrush"
        ];

        FluentThemeManager.ApplyToResources(resources, isLight: false);
        foreach (string key in keys)
        {
            var brush = Assert.IsType<SolidColorBrush>(resources[key]);
            Assert.True(brush.IsFrozen);
        }
        var darkSurface = ((SolidColorBrush)resources["MenuSurfaceBrush"]).Color;

        FluentThemeManager.ApplyToResources(resources, isLight: true);
        var lightSurface = ((SolidColorBrush)resources["MenuSurfaceBrush"]).Color;
        Assert.NotEqual(darkSurface, lightSurface);
    }

    [Fact]
    public void FluentThemeManager_FormatHideDeviceHeader_TruncatesLongNamesAndHandlesEmpty()
    {
        Assert.Equal("Bu Cihazı Gizle", FluentThemeManager.FormatHideDeviceHeader(null));
        Assert.Equal("Bu Cihazı Gizle", FluentThemeManager.FormatHideDeviceHeader("   "));
        Assert.Equal("Dongle 8K — Gizle", FluentThemeManager.FormatHideDeviceHeader("Dongle 8K"));

        string longHeader = FluentThemeManager.FormatHideDeviceHeader("HyperX Cloud III S Wireless");
        Assert.StartsWith("HyperX Cloud III S", longHeader);
        Assert.Contains("…", longHeader);
        Assert.EndsWith("— Gizle", longHeader);
    }
}
