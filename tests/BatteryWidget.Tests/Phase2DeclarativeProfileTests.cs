using BatteryWidget.Models;
using BatteryWidget.Providers;
using BatteryWidget.Services;
using Xunit;

namespace BatteryWidget.Tests;

public class Phase2DeclarativeProfileTests
{
    [Fact]
    public void JsonHidProfile_ResponseMatchBytes_AcceptsMatchAndRejectsMismatch()
    {
        var profile = new HidDeviceProfile
        {
            ExpectedReportId = 0x04,
            ResponseMatchBytes = new Dictionary<string, string>
            {
                ["3"] = "0x1A",
                ["4"] = "06"
            },
            BatteryByteIndex = 8
        };

        var valid = new byte[64];
        valid[0] = 0x04;
        valid[3] = 0x1A;
        valid[4] = 0x06;
        valid[8] = 79;
        Assert.Equal((79, false), JsonHidProfileProvider.ParseWithProfile(profile, valid));

        var wrongOpcode = (byte[])valid.Clone();
        wrongOpcode[4] = 0x99;
        Assert.Null(JsonHidProfileProvider.ParseWithProfile(profile, wrongOpcode));
    }

    [Fact]
    public void JsonHidProfile_RejectEcho_RejectsZeroPaddedQueryEchoButAcceptsRealReply()
    {
        byte[] sentQuery = [0x04, 0x00, 0x00, 0x1A, 0x06];
        var profile = new HidDeviceProfile
        {
            ExpectedReportId = 0x04,
            RejectEcho = true,
            ResponseMatchBytes = new Dictionary<string, string>
            {
                ["3"] = "0x1A",
                ["4"] = "0x06"
            },
            BatteryByteIndex = 8
        };

        var echoReply = new byte[64];
        Array.Copy(sentQuery, echoReply, sentQuery.Length);
        Assert.Null(JsonHidProfileProvider.ParseFrameWithProfile(profile, echoReply, sentQuery));

        var realReply = new byte[64];
        Array.Copy(sentQuery, realReply, sentQuery.Length);
        realReply[8] = 85;
        var frame = JsonHidProfileProvider.ParseFrameWithProfile(profile, realReply, sentQuery);
        Assert.NotNull(frame);
        Assert.True(frame.Value.IsOnline);
        Assert.Equal(85, frame.Value.Percent);
    }

    [Fact]
    public void JsonHidProfile_SleepByteIndex_ReturnsOfflineInFrameAndNullInParseWithProfile()
    {
        var profile = new HidDeviceProfile
        {
            ExpectedReportId = 0x04,
            SleepByteIndex = 3,
            SleepByteValue = 0xFF,
            BatteryByteIndex = 8
        };

        var sleepPkt = new byte[64];
        sleepPkt[0] = 0x04;
        sleepPkt[3] = 0xFF;
        sleepPkt[8] = 50;

        var frame = JsonHidProfileProvider.ParseFrameWithProfile(profile, sleepPkt);
        Assert.NotNull(frame);
        Assert.False(frame.Value.IsOnline);
        Assert.Null(JsonHidProfileProvider.ParseWithProfile(profile, sleepPkt));
    }

    [Fact]
    public void JsonHidProfile_ParseChargingReplyWithProfile_EvaluatesMatchBytesAndTrueValues()
    {
        var profile = new HidDeviceProfile
        {
            ExpectedReportId = 0x0C,
            ChargingQueryPacketHex = "0C 02 03 01 00 48",
            ChargingResponseReportId = 0x0C,
            ChargingResponseMatchBytes = new Dictionary<string, string>
            {
                ["5"] = "0x48"
            },
            ChargingResponseByteIndex = 6,
            ChargingTrueValues = [1, 2]
        };

        Assert.Equal([0x0C, 0x02, 0x03, 0x01, 0x00, 0x48], profile.ParseChargingQueryPacket());

        var chgReply = new byte[64];
        chgReply[0] = 0x0C;
        chgReply[5] = 0x48;
        chgReply[6] = 2; // fully charged on cable
        Assert.True(JsonHidProfileProvider.ParseChargingReplyWithProfile(profile, chgReply));

        chgReply[6] = 0; // discharging
        Assert.False(JsonHidProfileProvider.ParseChargingReplyWithProfile(profile, chgReply));

        chgReply[5] = 0x06; // wrong opcode
        Assert.Null(JsonHidProfileProvider.ParseChargingReplyWithProfile(profile, chgReply));
    }

    [Fact]
    public void HidDeviceProfile_ParseUsageAndUsagePage_ParseHexCorrectly()
    {
        var profile = new HidDeviceProfile
        {
            UsagePageHex = "0xFF1C",
            UsageHex = "0x0092"
        };

        Assert.Equal(0xFF1C, profile.ParseUsagePage());
        Assert.Equal(0x0092, profile.ParseUsage());
    }

    [Fact]
    public void RemoteProfileSync_SelectNewerDatabase_PrefersNewerTimestampAndHandlesInvalidDates()
    {
        var olderCached = new RemoteProfilesDatabase
        {
            UpdatedAt = "2026-11-27T10:00:00Z",
            Profiles = [new HidDeviceProfile { Name = "Old" }]
        };
        var newerEmbedded = new RemoteProfilesDatabase
        {
            UpdatedAt = "2026-12-01T12:00:00Z",
            Profiles = [new HidDeviceProfile { Name = "New" }]
        };

        var pick1 = RemoteProfileSyncService.SelectNewerDatabase(olderCached, newerEmbedded);
        Assert.Equal("New", pick1.Profiles[0].Name);

        var newerRemoteCache = new RemoteProfilesDatabase
        {
            UpdatedAt = "2026-12-05T12:00:00Z",
            Profiles = [new HidDeviceProfile { Name = "RemoteNewer" }]
        };
        var pick2 = RemoteProfileSyncService.SelectNewerDatabase(newerRemoteCache, newerEmbedded);
        Assert.Equal("RemoteNewer", pick2.Profiles[0].Name);

        var corruptCache = new RemoteProfilesDatabase
        {
            UpdatedAt = "not-a-date",
            Profiles = [new HidDeviceProfile { Name = "Corrupt" }]
        };
        var pick3 = RemoteProfileSyncService.SelectNewerDatabase(corruptCache, newerEmbedded);
        Assert.Equal("New", pick3.Profiles[0].Name);
    }
}
