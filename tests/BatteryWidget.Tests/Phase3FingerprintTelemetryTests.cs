using BatteryWidget.Models;
using BatteryWidget.Services;
using Xunit;

namespace BatteryWidget.Tests;

public class Phase3FingerprintTelemetryTests
{
    [Fact]
    public void AnonymousReport_CapturesPassiveStatusCollectionsAndFiltersBootOnlyInterfaces()
    {
        var snapshots = new List<HidDeviceSnapshot>
        {
            // Boot-only input interface (0x0001) with In >= 8, Out=0, Feat=0 must remain ignored
            new(0x1111, 0x0001, "Standard Boot Keyboard", 16, 0, 0, "0x0001", "0x0006", [0]),
            // Vendor passive status interface (0x000A) with In >= 8, Out=0, Feat=0 MUST be captured
            new(0x04F3, 0x0999, "New Elan Passive Mouse", 32, 0, 0, "0x000A", "0x0001", [4], [], []),
            // Vendor collection with Out=64 (0xFF1C)
            new(0x320F, 0x5099, "VXE V87 New Revision", 64, 64, 0, "0xFF1C", "0x0092", [4], [4], [])
        };

        var payload = AnonymousReportService.BuildPayload([], snapshots, "1.4.0", []);

        Assert.Equal(2, payload.UnknownHidCandidates.Count);
        Assert.DoesNotContain(payload.UnknownHidCandidates, c => c.Vid == "0x1111");

        var elan = payload.UnknownHidCandidates.Single(c => c.Vid == "0x04F3");
        Assert.NotNull(elan.Collections);
        Assert.Single(elan.Collections);
        Assert.Equal("0x000A", elan.Collections[0].UsagePageHex);
        Assert.Equal([4], elan.Collections[0].InReportIds);

        var vxe = payload.UnknownHidCandidates.Single(c => c.Vid == "0x320F");
        Assert.NotNull(vxe.Collections);
        Assert.Equal("0xFF1C", vxe.Collections[0].UsagePageHex);
        Assert.Equal("0x0092", vxe.Collections[0].UsageHex);
        Assert.Equal([4], vxe.Collections[0].OutReportIds);
    }

    [Fact]
    public void AnonymousReport_StrictVidPidMatch_DoesNotSuppressDifferentVendorSharingSamePid()
    {
        var active = new List<DeviceBatteryInfo>
        {
            new()
            {
                Id = "profile-373E-0047",
                Name = "Attack Shark R5 Ultra",
                Category = DeviceCategory.Mouse,
                BatteryPercent = 85,
                IsConnected = true,
                VendorId = 0x373E,
                ProductId = 0x0047
            }
        };

        var snapshots = new List<HidDeviceSnapshot>
        {
            // Same VID & PID -> already detected, suppressed
            new(0x373E, 0x0047, "Attack Shark R5 Ultra", 64, 64, 0),
            // Different VID sharing bare PID 0x0047 -> MUST NOT be suppressed!
            new(0x9999, 0x0047, "Different Vendor Sharing PID", 64, 64, 0)
        };

        var payload = AnonymousReportService.BuildPayload(active, snapshots, "1.4.0", []);

        Assert.Single(payload.UnknownHidCandidates);
        Assert.Equal("0x9999", payload.UnknownHidCandidates[0].Vid);
        Assert.Equal("0x0047", payload.UnknownHidCandidates[0].Pid);
    }

    [Fact]
    public void AnonymousReport_FiltersHidi2cTouchpadsAndWiredOnlyControllers_WhileKeepingWirelessRazer()
    {
        Assert.True(AnonymousReportService.IsNonBatterySystemDevice(0x093A, 0x0255, "HIDI2C Device"));
        Assert.True(AnonymousReportService.IsNonBatterySystemDevice(0x30FA, 0x1440, "USB GAMING MOUSE"));
        Assert.True(AnonymousReportService.IsNonBatterySystemDevice(0x1532, 0x006E, "Razer DeathAdder Essential"));

        Assert.False(AnonymousReportService.IsNonBatterySystemDevice(0x1532, 0x00B7, "Razer DeathAdder V3 Pro"));
        Assert.False(AnonymousReportService.IsNonBatterySystemDevice(0x30FA, 0x1441, "2.4G Wireless Gaming Mouse"));
    }
}
