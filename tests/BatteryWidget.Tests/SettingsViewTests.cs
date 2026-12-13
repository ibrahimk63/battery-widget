using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BatteryWidget.Models;
using BatteryWidget.Services;
using BatteryWidget.UI;
using Xunit;

namespace BatteryWidget.Tests;

public class SettingsViewTests
{
    [Fact]
    public void FluentThemeManager_ApplySettingsTheme_PopulatesAllFrozenBrushesForDarkAndLight()
    {
        string[] keys =
        [
            "SettingsWindowBgBrush",
            "SettingsSidebarBgBrush",
            "SettingsCardBgBrush",
            "SettingsCardBorderBrush",
            "SettingsControlBgBrush",
            "SettingsControlBorderBrush",
            "SettingsControlHoverBrush",
            "SettingsNavSelectedBrush",
            "SettingsNavHoverBrush",
            "SettingsTextPrimaryBrush",
            "SettingsTextSecondaryBrush",
            "SettingsAccentBrush",
            "SettingsAccentHoverBrush",
            "SettingsAccentTextBrush",
            "SettingsDangerBgBrush",
            "SettingsDangerBorderBrush",
            "SettingsDangerTextBrush",
            "SettingsDividerBrush",
            "SettingsToggleOffTrackBrush",
            "SettingsToggleThumbBrush"
        ];

        var darkResources = new ResourceDictionary();
        FluentThemeManager.ApplySettingsTheme(darkResources, isLight: false);

        var lightResources = new ResourceDictionary();
        FluentThemeManager.ApplySettingsTheme(lightResources, isLight: true);

        foreach (string key in keys)
        {
            var darkBrush = Assert.IsType<SolidColorBrush>(darkResources[key]);
            var lightBrush = Assert.IsType<SolidColorBrush>(lightResources[key]);
            Assert.True(darkBrush.IsFrozen);
            Assert.True(lightBrush.IsFrozen);
        }

        Assert.NotEqual(
            ((SolidColorBrush)darkResources["SettingsWindowBgBrush"]).Color,
            ((SolidColorBrush)lightResources["SettingsWindowBgBrush"]).Color);
        Assert.NotEqual(
            ((SolidColorBrush)darkResources["SettingsTextPrimaryBrush"]).Color,
            ((SolidColorBrush)lightResources["SettingsTextPrimaryBrush"]).Color);
    }

    [Fact]
    public void SettingsViewHelper_BuildUnifiedDeviceRows_CombinesDetectedAndHiddenAndOrdersCleanly()
    {
        var detected = new List<DeviceBatteryInfo>
        {
            new()
            {
                Id = "mouse-1",
                Name = "Razer Mouse",
                Category = DeviceCategory.Mouse,
                Connection = ConnectionKind.Wireless24Ghz,
                BatteryPercent = 72,
                IsConnected = true
            },
            new()
            {
                Id = "headset-1",
                Name = "HyperX Headset",
                Category = DeviceCategory.Headset,
                Connection = ConnectionKind.Wireless24Ghz,
                BatteryPercent = 45,
                IsCharging = true,
                IsConnected = true
            }
        };

        var hidden = new List<HiddenDeviceEntry>
        {
            new() { Id = "headset-1", Name = "HyperX Headset" },
            new() { Id = "gamepad-offline", Name = "Xbox Controller" }
        };

        var rows = SettingsViewHelper.BuildUnifiedDeviceRows(detected, hidden);

        Assert.Equal(3, rows.Count);

        // Visible connected first
        Assert.Equal("mouse-1", rows[0].Id);
        Assert.True(rows[0].IsVisible);
        Assert.Equal("72%", rows[0].PercentText);
        Assert.Equal("2.4 GHz", rows[0].StatusSummary);

        // Hidden but currently connected second
        Assert.Equal("headset-1", rows[1].Id);
        Assert.False(rows[1].IsVisible);
        Assert.True(rows[1].IsConnected);
        Assert.Contains("Şarj oluyor", rows[1].StatusSummary);
        Assert.Contains("Gizli", rows[1].StatusSummary);

        // Hidden and offline last
        Assert.Equal("gamepad-offline", rows[2].Id);
        Assert.False(rows[2].IsVisible);
        Assert.False(rows[2].IsConnected);
        Assert.Equal("--", rows[2].PercentText);
    }

    [Fact]
    public void SettingsViewHelper_ComputeContextualVisibility_HidesIrrelevantSettings()
    {
        var desktopNotifOn = SettingsViewHelper.ComputeContextualVisibility(
            isDockedToTaskbar: false,
            lowBatteryNotificationsEnabled: true);
        Assert.True(desktopNotifOn.ShowDesktopOnlyOptions);
        Assert.False(desktopNotifOn.ShowTaskbarOnlyOptions);
        Assert.True(desktopNotifOn.ShowLowBatteryThreshold);

        var taskbarNotifOff = SettingsViewHelper.ComputeContextualVisibility(
            isDockedToTaskbar: true,
            lowBatteryNotificationsEnabled: false);
        Assert.False(taskbarNotifOff.ShowDesktopOnlyOptions);
        Assert.True(taskbarNotifOff.ShowTaskbarOnlyOptions);
        Assert.False(taskbarNotifOff.ShowLowBatteryThreshold);
    }

    [Fact]
    public void SettingsViewHelper_IntervalHelpers_MapExactAndOutOfRangeValues()
    {
        Assert.Equal(0, SettingsViewHelper.FindNearestIntervalIndex(5));
        Assert.Equal(3, SettingsViewHelper.FindNearestIntervalIndex(60));
        Assert.Equal(6, SettingsViewHelper.FindNearestIntervalIndex(999));

        Assert.Equal(10, SettingsViewHelper.SecondsForIntervalIndex(-3));
        Assert.Equal(60, SettingsViewHelper.SecondsForIntervalIndex(3));
        Assert.Equal(300, SettingsViewHelper.SecondsForIntervalIndex(99));
    }

    [Fact]
    public void SettingsWindow_MaterializesAllThreeSectionsWithoutTemplateErrors()
    {
        Exception? threadException = null;
        var thread = new Thread(() =>
        {
            var settings = new AppSettings();
            using var monitor = new BatteryMonitorService([], new NotificationService(), settings);
            try
            {
                var win = new SettingsWindow(settings, monitor, () => { });
                var content = Assert.IsAssignableFrom<UIElement>(win.Content);

                var navGeneral = Assert.IsType<RadioButton>(win.FindName("NavGeneralRadio"));
                var navDevices = Assert.IsType<RadioButton>(win.FindName("NavDevicesRadio"));
                var navAdvanced = Assert.IsType<RadioButton>(win.FindName("NavAdvancedRadio"));
                var learnExpander = Assert.IsType<Expander>(win.FindName("LearnExpander"));
                var diagExpander = Assert.IsType<Expander>(win.FindName("DiagExpander"));

                foreach (var nav in new[] { navGeneral, navDevices, navAdvanced })
                {
                    nav.IsChecked = true;
                    content.Measure(new Size(800, 600));
                    content.Arrange(new Rect(0, 0, 800, 600));
                    content.UpdateLayout();
                }

                learnExpander.IsExpanded = true;
                diagExpander.IsExpanded = true;
                content.Measure(new Size(800, 600));
                content.Arrange(new Rect(0, 0, 800, 600));
                content.UpdateLayout();

                win.Close();
            }
            catch (Exception ex)
            {
                threadException = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(threadException);
    }
}
