using System.Text;
using BatteryWidget.Providers;
using Xunit;

namespace BatteryWidget.Tests;

public class Phase4LogitechHidppTests
{
    [Fact]
    public void LogitechHidpp_ParseVoltageResponse_MapsLiIonAndAaCurvesCorrectly()
    {
        // Li-Ion discharging: 3859 mV -> 60%
        var liDis = new byte[20];
        liDis[0] = 0x11;
        liDis[4] = 3859 >> 8;
        liDis[5] = 3859 & 0xFF;
        liDis[6] = 0x00;
        Assert.Equal((60, false), LogitechHidppProvider.ParseHidppVoltageResponse(liDis));

        // Li-Ion full + charging bit (0x80): 4186 mV -> 100%, charging = true
        var liChg = new byte[20];
        liChg[0] = 0x11;
        liChg[4] = 4186 >> 8;
        liChg[5] = 4186 & 0xFF;
        liChg[6] = 0x80;
        Assert.Equal((100, true), LogitechHidppProvider.ParseHidppVoltageResponse(liChg));

        // 1x AA (e.g. G305): 1400 mV -> 80%, 1100 mV -> 10%
        var aaHigh = new byte[20];
        aaHigh[0] = 0x11;
        aaHigh[4] = 1400 >> 8;
        aaHigh[5] = 1400 & 0xFF;
        Assert.Equal((80, false), LogitechHidppProvider.ParseHidppVoltageResponse(aaHigh));

        var aaLow = new byte[20];
        aaLow[0] = 0x11;
        aaLow[4] = 1100 >> 8;
        aaLow[5] = 1100 & 0xFF;
        Assert.Equal((10, false), LogitechHidppProvider.ParseHidppVoltageResponse(aaLow));

        // Out-of-range voltages must return null
        var zero = new byte[20];
        zero[0] = 0x11;
        Assert.Null(LogitechHidppProvider.ParseHidppVoltageResponse(zero));

        var invalid = new byte[20];
        invalid[0] = 0x11;
        invalid[4] = 2400 >> 8;
        invalid[5] = 2400 & 0xFF;
        Assert.Null(LogitechHidppProvider.ParseHidppVoltageResponse(invalid));
    }

    [Fact]
    public void LogitechHidpp_SanitizeDeviceName_StripsNullsAndTrimsWhitespace()
    {
        byte[] padded = Encoding.ASCII.GetBytes("  G305 Lightspeed \0\0\0EXTRA");
        Assert.Equal("G305 Lightspeed", LogitechHidppProvider.SanitizeHidppDeviceName(padded));
        Assert.Null(LogitechHidppProvider.SanitizeHidppDeviceName("\0\0\0"u8));
    }
}
