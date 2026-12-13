using System.IO;
using System.Windows;
using System.Windows.Media;
using BatteryWidget.Providers;
using BatteryWidget.Services;
using BatteryWidget.UI;
using Xunit;

namespace BatteryWidget.Tests;

public class MemoryOptimizationTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "BatteryWidget.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Repository root containing BatteryWidget.csproj was not found.");
    }

    [Fact]
    public void MemoryTrimService_ShouldTrimAfterPoll_FollowsCadenceAndRejectsInvalidInputs()
    {
        Assert.False(MemoryTrimService.ShouldTrimAfterPoll(0));
        Assert.False(MemoryTrimService.ShouldTrimAfterPoll(-5));
        Assert.False(MemoryTrimService.ShouldTrimAfterPoll(19));
        Assert.True(MemoryTrimService.ShouldTrimAfterPoll(20));
        Assert.False(MemoryTrimService.ShouldTrimAfterPoll(21));
        Assert.True(MemoryTrimService.ShouldTrimAfterPoll(40));
        Assert.False(MemoryTrimService.ShouldTrimAfterPoll(20, everyNPolls: 0));
        Assert.False(MemoryTrimService.ShouldTrimAfterPoll(20, everyNPolls: -1));
    }

    [Fact]
    public void XamlViews_ContainZeroShaderDropShadowEffectsAndZeroBitmapCaches()
    {
        string root = FindRepoRoot();
        string appXaml = File.ReadAllText(Path.Combine(root, "App.xaml"));
        string widgetXaml = File.ReadAllText(Path.Combine(root, "UI", "WidgetWindow.xaml"));
        string settingsXaml = File.ReadAllText(Path.Combine(root, "UI", "SettingsWindow.xaml"));

        Assert.DoesNotContain("DropShadowEffect", appXaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BitmapCache", appXaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DropShadowEffect", widgetXaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BitmapCache", widgetXaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DropShadowEffect", settingsXaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BitmapCache", settingsXaml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FluentThemeManager_ApplyToResources_IncludesFrozenOuterShadowBrushes()
    {
        var resources = new ResourceDictionary();

        FluentThemeManager.ApplyToResources(resources, isLight: false);
        var darkMenuOuter = Assert.IsType<SolidColorBrush>(resources["MenuOuterShadowBrush"]);
        var darkTipOuter = Assert.IsType<SolidColorBrush>(resources["ToolTipOuterShadowBrush"]);
        Assert.True(darkMenuOuter.IsFrozen);
        Assert.True(darkTipOuter.IsFrozen);

        FluentThemeManager.ApplyToResources(resources, isLight: true);
        var lightMenuOuter = Assert.IsType<SolidColorBrush>(resources["MenuOuterShadowBrush"]);
        var lightTipOuter = Assert.IsType<SolidColorBrush>(resources["ToolTipOuterShadowBrush"]);
        Assert.True(lightMenuOuter.IsFrozen);
        Assert.True(lightTipOuter.IsFrozen);
        Assert.NotEqual(darkMenuOuter.Color, lightMenuOuter.Color);
        Assert.NotEqual(darkTipOuter.Color, lightTipOuter.Color);
    }

    [Fact]
    public void JsonHidProfileProvider_LoadProfiles_CachesUnchangedDirectoryAndRefreshesOnChange()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"bw-prof-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string profile1 = """
            {
              "Name": "Cache Test Mouse A",
              "VendorIdHex": "1234",
              "ProductIdsHex": ["0001"],
              "Protocol": "CompxDirect08"
            }
            """;
            File.WriteAllText(Path.Combine(tempDir, "mouse-a.json"), profile1);

            using var provider = new JsonHidProfileProvider(tempDir);
            var first = provider.LoadProfiles();
            var second = provider.LoadProfiles();

            Assert.Single(first);
            Assert.Same(first, second);

            string profile2 = """
            {
              "Name": "Cache Test Mouse B",
              "VendorIdHex": "1234",
              "ProductIdsHex": ["0002"],
              "Protocol": "CompxDirect08"
            }
            """;
            File.WriteAllText(Path.Combine(tempDir, "mouse-b.json"), profile2);

            var refreshed = provider.LoadProfiles();
            Assert.Equal(2, refreshed.Count);
            Assert.NotSame(first, refreshed);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore cleanup errors */ }
        }
    }

    [Fact]
    public void RemoteProfileSyncService_LoadEmbeddedBaselineDatabase_ReturnsConsistentCachedProfiles()
    {
        var first = RemoteProfileSyncService.LoadEmbeddedBaselineDatabase();
        var second = RemoteProfileSyncService.LoadEmbeddedBaselineDatabase();

        Assert.NotNull(first);
        Assert.NotEmpty(first.Profiles);
        Assert.Same(first, second);
    }
}
