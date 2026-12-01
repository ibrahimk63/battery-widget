using BatteryWidget.Providers;
using Xunit;

namespace BatteryWidget.Tests;

public class V134DeviceProtocolTests
{
    [Fact]
    public void Razer_IsMatchingRazerResponse_ValidatesCommandAndCrcAndRejectsSynapseForeignFrames()
    {
        // Valid 0x07:0x80 response at 80% (~204 / 255)
        var valid = new byte[90];
        valid[0] = 0x02;
        valid[1] = 0x1F;
        valid[5] = 0x02;
        valid[6] = 0x07;
        valid[7] = 0x80;
        valid[9] = 204;
        valid[88] = RazerBatteryProvider.ComputeRazerChecksum(valid);

        Assert.True(RazerBatteryProvider.IsMatchingRazerResponse(valid, 0x07, 0x80));
        Assert.Equal(80, RazerBatteryProvider.ParseRazerBatteryPercent(valid));

        // Synapse RGB frame (class 0x0F, cmd 0x03) with status=0x02 must be rejected as foreign
        var synapseFrame = new byte[90];
        synapseFrame[0] = 0x02;
        synapseFrame[1] = 0x1F;
        synapseFrame[6] = 0x0F;
        synapseFrame[7] = 0x03;
        synapseFrame[88] = RazerBatteryProvider.ComputeRazerChecksum(synapseFrame);
        Assert.False(RazerBatteryProvider.IsMatchingRazerResponse(synapseFrame, 0x07, 0x80));

        // Corrupt checksum must be rejected
        var badCrc = (byte[])valid.Clone();
        badCrc[88] ^= 0xFF;
        Assert.False(RazerBatteryProvider.IsMatchingRazerResponse(badCrc, 0x07, 0x80));
    }

    [Fact]
    public void HyperX_ParseCloud3SResponse_HandlesReport0CAnd0DAndRejectsInvalidValues()
    {
        var repBat = new byte[64];
        repBat[0] = 0x0C;
        repBat[5] = 0x06;
        repBat[6] = 87;
        Assert.Equal(("battery", 87), HyperXCloud3Provider.ParseCloud3SResponse(repBat));

        var repChg = new byte[64];
        repChg[0] = 0x0C;
        repChg[5] = 0x48;
        repChg[6] = 1;
        Assert.Equal(("charging", 1), HyperXCloud3Provider.ParseCloud3SResponse(repChg));

        // Offline 0xFF must be rejected
        repBat[6] = 0xFF;
        Assert.Null(HyperXCloud3Provider.ParseCloud3SResponse(repBat));

        // Invalid charging enum > 2 must be rejected
        repChg[6] = 0xFF;
        Assert.Null(HyperXCloud3Provider.ParseCloud3SResponse(repChg));

        // Push notification 0x0D
        var pushBat = new byte[64];
        pushBat[0] = 0x0D;
        pushBat[4] = 0x01;
        pushBat[5] = 64;
        Assert.Equal(("battery", 64), HyperXCloud3Provider.ParseCloud3SResponse(pushBat));

        var pushChg = new byte[64];
        pushChg[0] = 0x0D;
        pushChg[4] = 0x0A;
        pushChg[5] = 2; // full on cable
        Assert.Equal(("charging", 2), HyperXCloud3Provider.ParseCloud3SResponse(pushChg));
    }

    [Fact]
    public void VgnKeyboard_ParseVgnKeyboardResponse_HandlesVxeV87WirelessAndWired()
    {
        // Wireless VXE V87 2.4G Dongle reply (04 00 00 1A 06 ... byte[8]=82)
        var wireless = new byte[64];
        wireless[0] = 0x04;
        wireless[3] = 0x1A;
        wireless[4] = 0x06;
        wireless[8] = 82;
        var resWireless = OpenSourcePeripheralsProvider.ParseVgnKeyboardResponse(wireless, isWired: false);
        Assert.Equal((82, false), resWireless);

        // Request echo [04 00 00 1A 06 00...] must be rejected
        var echo = new byte[64];
        echo[0] = 0x04;
        echo[3] = 0x1A;
        echo[4] = 0x06;
        Assert.Null(OpenSourcePeripheralsProvider.ParseVgnKeyboardResponse(echo, isWired: false));

        // Sleep / offline frame (byte[3] == 0xFF) must be rejected
        var sleep = new byte[64];
        sleep[0] = 0x04;
        sleep[3] = 0xFF;
        Assert.Null(OpenSourcePeripheralsProvider.ParseVgnKeyboardResponse(sleep, isWired: false));

        // Wired 320F:5055 reply with charging byte[9]=2
        var wired = new byte[64];
        wired[0] = 0x04;
        wired[1] = 0x01;
        wired[3] = 0x1A;
        wired[8] = 95;
        wired[9] = 0x02;
        var resWired = OpenSourcePeripheralsProvider.ParseVgnKeyboardResponse(wired, isWired: true);
        Assert.Equal((95, true), resWired);
    }
}
