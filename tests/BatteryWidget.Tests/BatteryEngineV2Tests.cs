using BatteryWidget.Models;
using BatteryWidget.Providers;
using BatteryWidget.Services;
using HidSharp;
using Xunit;

namespace BatteryWidget.Tests;

public class BatteryEngineV2Tests
{
    private sealed class FakeHidDevice(int vid, int pid, string path) : HidDevice
    {
        public override int VendorID => vid;
        public override int ProductID => pid;
        public override int ReleaseNumberBcd => 0x0100;
        public override string DevicePath => path;
        public override string GetManufacturer() => "FakeVendor";
        public override string GetProductName() => $"Fake Device {vid:X4}:{pid:X4}";
        public override string GetSerialNumber() => "0001";
        public override string GetFileSystemName() => path;
        public override int GetMaxInputReportLength() => 64;
        public override int GetMaxOutputReportLength() => 64;
        public override int GetMaxFeatureReportLength() => 0;
        protected override DeviceStream OpenDeviceDirectly(OpenConfiguration config) =>
            throw new NotSupportedException();
    }

    private sealed class FakeHidAwareProvider(
        string name,
        Func<IReadOnlyList<HidDevice>, IReadOnlyList<DeviceBatteryInfo>> handler) : IHidAwareBatteryProvider
    {
        public string ProviderName => name;

        public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DeviceBatteryInfo>>([]);

        public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(
            IReadOnlyList<HidDevice> availableHidDevices,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(availableHidDevices));
    }

    [Fact]
    public async Task HidBusCoordinator_DoesNotLockVidPid_OnUnverifiedZeroOrSleep_AllowingFallbackProviderToWin()
    {
        var devices = new List<HidDevice>
        {
            new FakeHidDevice(0x3554, 0xFA12, @"\\?\hid#vid_3554&pid_fa12#1"),
            new FakeHidDevice(0x03F0, 0x05B7, @"\\?\hid#vid_03f0&pid_05b7#2")
        };

        var primary = new FakeHidAwareProvider("PrimaryProfile", _ =>
        [
            new DeviceBatteryInfo
            {
                Id = "profile-3554-FA12",
                Name = "Wrong Wildcard",
                BatteryPercent = 0,
                IsCharging = false,
                IsConnected = true,
                VendorId = 0x3554,
                ProductId = 0xFA12
            },
            new DeviceBatteryInfo
            {
                Id = "hyperx-03F0-05B7",
                Name = "HyperX Cloud III",
                BatteryPercent = -1,
                IsConnected = false,
                StatusNote = "Uyku",
                VendorId = 0x03F0,
                ProductId = 0x05B7
            }
        ]);

        var fallback = new FakeHidAwareProvider("UniversalCompx", available =>
            available.Select(d => new DeviceBatteryInfo
            {
                Id = $"compx-{d.VendorID:X4}-{d.ProductID:X4}",
                Name = d.GetProductName(),
                BatteryPercent = 76,
                IsConnected = true,
                VendorId = d.VendorID,
                ProductId = d.ProductID
            }).ToList());

        var results = await HidBusCoordinator.PollHidProvidersSequentiallyAsync(
            [primary, fallback], devices, CancellationToken.None);

        // Fallback still received BOTH devices because primary returned uncharging 0% and Sleep
        Assert.Contains(results, r => r.Id == "compx-3554-FA12" && r.BatteryPercent == 76);
        Assert.Contains(results, r => r.Id == "compx-03F0-05B7" && r.BatteryPercent == 76);
    }

    [Fact]
    public void ZeroPercentGate_RejectsColdStartZero_AcceptsChargingZero_AcceptsGradualDrainFromLow_AndConvertsToSleepWithPriorReading()
    {
        var lastKnown = new Dictionary<string, (int Percent, string? DisplayLevel, int? VisualFill)>(
            StringComparer.OrdinalIgnoreCase);

        // 1. Cold start uncharging 0% -> rejected (null)
        var coldStartZero = new DeviceBatteryInfo
        {
            Id = "hid-std-1234-5678",
            Name = "Mystery Mouse",
            BatteryPercent = 0,
            IsCharging = false,
            IsConnected = true,
            VendorId = 0x1234,
            ProductId = 0x5678
        };
        var trace = new List<PollDecisionEntry>();
        Assert.Null(BatteryConfidenceEngine.ApplyZeroPercentGate(coldStartZero, lastKnown, trace));
        Assert.Contains(trace, t => t.Outcome == "Sahte %0 Reddedildi");

        // 2. Charging 0% -> accepted
        var chargingZero = coldStartZero with { IsCharging = true };
        var acceptedChg = BatteryConfidenceEngine.ApplyZeroPercentGate(chargingZero, lastKnown);
        Assert.NotNull(acceptedChg);
        Assert.True(acceptedChg.IsCharging);
        Assert.Equal(0, acceptedChg.BatteryPercent);

        // 3. Prior reading was 75% -> 0% uncharging converts to Uyku keeping 75%
        lastKnown["hid-std-1234-5678"] = (75, null, null);
        var sleepConverted = BatteryConfidenceEngine.ApplyZeroPercentGate(coldStartZero, lastKnown);
        Assert.NotNull(sleepConverted);
        Assert.False(sleepConverted.IsConnected);
        Assert.Equal(75, sleepConverted.BatteryPercent);
        Assert.Equal("Uyku", sleepConverted.StatusNote);

        // 4. Prior reading was 3% -> genuine drain to 0% accepted
        lastKnown["hid-std-1234-5678"] = (3, null, null);
        var genuineDrain = BatteryConfidenceEngine.ApplyZeroPercentGate(coldStartZero, lastKnown);
        Assert.NotNull(genuineDrain);
        Assert.True(genuineDrain.IsConnected);
        Assert.Equal(0, genuineDrain.BatteryPercent);
    }

    [Fact]
    public void CrossChannelMerge_MergesWirelessDongleAndUsbWiredChargingIntoSingleCard_WhileKeepingMultiSlotLogitechSeparate()
    {
        var list = new List<DeviceBatteryInfo>
        {
            new()
            {
                Id = "compx-3554-F511",
                Name = "VXE R1 Pro Receiver",
                Category = DeviceCategory.Mouse,
                Connection = ConnectionKind.Wireless24Ghz,
                BatteryPercent = 65,
                IsConnected = false,
                StatusNote = "Uyku",
                VendorId = 0x3554,
                ProductId = 0xF511
            },
            new()
            {
                Id = "win-batt-3554-F512",
                Name = "VXE R1 Pro Wired",
                Category = DeviceCategory.Mouse,
                Connection = ConnectionKind.UsbWired,
                BatteryPercent = 68,
                IsCharging = true,
                IsConnected = true,
                VendorId = 0x3554,
                ProductId = 0xF512
            },
            new()
            {
                Id = "bt-pnp-abc123",
                Name = "WH-1000XM5",
                Category = DeviceCategory.Headset,
                Connection = ConnectionKind.Bluetooth,
                BatteryPercent = 82,
                IsConnected = true,
                ContainerId = "abc123"
            },
            new()
            {
                Id = "win-batt-abc123",
                Name = "Sony Headphones",
                Category = DeviceCategory.Headset,
                Connection = ConnectionKind.Bluetooth,
                BatteryPercent = 80,
                IsConnected = true,
                ContainerId = "abc123"
            },
            // Same-provider multi-slot Logitech receiver must remain separate!
            new()
            {
                Id = "logi-C547-01",
                Name = "PRO X SUPERLIGHT",
                BatteryPercent = 90,
                IsConnected = true,
                VendorId = 0x046D,
                ProductId = 0xC547
            },
            new()
            {
                Id = "logi-C547-02",
                Name = "G915 TKL",
                BatteryPercent = 55,
                IsConnected = true,
                VendorId = 0x046D,
                ProductId = 0xC547
            }
        };

        BatteryConfidenceEngine.MergeCrossChannelSiblings(list);

        Assert.Equal(4, list.Count);
        Assert.Contains(list, d => d.Id == "win-batt-3554-F512" && d.IsCharging && d.BatteryPercent == 68);
        Assert.DoesNotContain(list, d => d.Id == "compx-3554-F511");
        Assert.Contains(list, d => d.Id == "bt-pnp-abc123");
        Assert.DoesNotContain(list, d => d.Id == "win-batt-abc123");
        Assert.Contains(list, d => d.Id == "logi-C547-01");
        Assert.Contains(list, d => d.Id == "logi-C547-02");
    }

    [Fact]
    public void Bluetooth_FilterAndMapConnectedPnpBatteries_SkipsZeroPercentSoBleGattFallbackCanRun()
    {
        var connected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["cid_mouse"] = "Logitech MX Master 3S",
            ["cid_headset"] = "JBL Tune 760NC"
        };

        var rawPnp = new List<(string ContainerId, byte BatteryPercent, string? FallbackName)>
        {
            ("cid_mouse", 0, "MX Master 3S"),     // Stale/uninitialized 0% must be skipped!
            ("cid_headset", 85, "JBL Tune 760NC")
        };

        var mapped = BluetoothBatteryProvider.FilterAndMapConnectedPnpBatteries(rawPnp, connected);

        Assert.Single(mapped);
        Assert.Equal("bt-pnp-cid_headset", mapped[0].Id);
        Assert.Equal("cid_headset", mapped[0].ContainerId);
        Assert.Equal(85, mapped[0].BatteryPercent);
    }

    [Fact]
    public void HidDescriptorHelpers_ReadUnsignedBits_Reads16BitAndUnalignedFieldsWithoutTruncation()
    {
        // Report ID = 0x05, 16-bit LE value 0x0190 (400) starting at bit offset 0
        byte[] buf16 = [0x05, 0x90, 0x01, 0x00];
        Assert.Equal(400, HidDescriptorHelpers.ReadUnsignedBits(buf16, totalBitOffsetInPayload: 0, bitCount: 16));

        // 10-bit field starting at bit offset 4 across byte 1 and byte 2
        // Payload bytes: byte[1] = 0xA0 (high nibble 0xA), byte[2] = 0x15 (low 6 bits 0x15)
        // Expected 10-bit value = (0x15 << 4) | 0x0A = 0x15A = 346
        byte[] bufUnaligned = [0x01, 0xA3, 0x15];
        Assert.Equal(0x15A, HidDescriptorHelpers.ReadUnsignedBits(bufUnaligned, totalBitOffsetInPayload: 4, bitCount: 10));

        // All-zero payload check ignores ReportID at index 0
        byte[] allZero = [0x06, 0x00, 0x00, 0x00];
        Assert.True(HidDescriptorHelpers.IsPayloadAllZero(allZero));
        Assert.False(HidDescriptorHelpers.IsPayloadAllZero(buf16));
    }

    [Fact]
    public void UniversalCompx_Parses08_03_Compx55_AndRejectsAllZeroFrames()
    {
        var resp03 = new byte[17];
        resp03[0] = 0x08;
        resp03[1] = 0x03;
        resp03[6] = 81;
        resp03[7] = 1;
        var parsed03 = UniversalCompxProvider.ParseCompxResponse(resp03);
        Assert.Equal((81, true), parsed03);

        var zeroPrefixed03 = new byte[18];
        zeroPrefixed03[0] = 0x00;
        zeroPrefixed03[1] = 0x08;
        zeroPrefixed03[2] = 0x03;
        zeroPrefixed03[7] = 64;
        zeroPrefixed03[8] = 0;
        Assert.Equal((64, false), UniversalCompxProvider.ParseCompxResponse(zeroPrefixed03));

        var allZero = new byte[17];
        allZero[0] = 0x08;
        allZero[1] = 0x03;
        Assert.Null(UniversalCompxProvider.ParseCompxResponse(allZero));
    }

    [Fact]
    public void ProviderParsers_RejectUnchargingZeroSleepFrames_AcrossRazerLogitechSteelSeriesDarmosharkAtk()
    {
        // Logitech HID++ 0% uncharging -> null; 0% charging -> accepted
        var logiSleep = new byte[20];
        logiSleep[0] = 0x11;
        logiSleep[4] = 0;
        logiSleep[6] = 0;
        Assert.Null(LogitechHidppProvider.ParseHidppBatteryResponse(logiSleep, isUnified: true));

        logiSleep[6] = 1; // charging
        Assert.Equal((0, true), LogitechHidppProvider.ParseHidppBatteryResponse(logiSleep, isUnified: true));

        // SteelSeries 0% uncharging -> null
        Assert.Null(HeadsetVendorsProvider.ParseSteelSeriesResponse([0x06, 0x18, 0x00, 0x00]));
        Assert.Null(HeadsetVendorsProvider.ParseSteelSeriesResponse([0xB0, 0x00, 0x00, 0x00]));

        // Darmoshark Realtek 0% uncharging -> null
        var darmoSleep = new byte[64];
        darmoSleep[0] = 0xB6;
        darmoSleep[1] = 0x05;
        darmoSleep[20] = 0x00;
        Assert.Null(DarmosharkM3V2Provider.ParseBatteryResponse(darmoSleep));

        // ATK N9 Serial & Bolutek 0% uncharging -> null
        var atkSerialSleep = new byte[64];
        atkSerialSleep[1] = 0x00;
        atkSerialSleep[2] = 0x03;
        atkSerialSleep[4] = 0x00;
        Assert.Null(HeadsetVendorsProvider.ParseAtkN9SerialBattery(atkSerialSleep));
        Assert.Null(HeadsetVendorsProvider.ParseAtkN9BolutekBattery([0x55, 0x65, 0x00, 0x00]));

        // Windows OS Peripheral Battery skips BATTERY_SYSTEM_BATTERY and uncharging 0%
        Assert.Null(WindowsPeripheralBatteryProvider.ParseBatteryStatus(
            WindowsPeripheralBatteryProvider.BatterySystemBatteryFlag, 1000, 0, 800));
        Assert.Null(WindowsPeripheralBatteryProvider.ParseBatteryStatus(0, 1000, 0, 0));
        Assert.Equal((50, true), WindowsPeripheralBatteryProvider.ParseBatteryStatus(
            0, 1000, WindowsPeripheralBatteryProvider.BatteryChargingFlag, 500));
    }

    [Fact]
    public void AnonymousReport_DoesNotSuppressDeviceWhenOnlyZeroOrInvalidReadingExists()
    {
        var activeWithBogusZero = new List<DeviceBatteryInfo>
        {
            new()
            {
                Id = "hid-std-1111-2222",
                Name = "Mystery 8K Mouse",
                BatteryPercent = 0,
                IsCharging = false,
                IsConnected = true,
                VendorId = 0x1111,
                ProductId = 0x2222
            }
        };

        var snapshots = new List<HidDeviceSnapshot>
        {
            new(0x1111, 0x2222, "Mystery 8K Mouse", 64, 64, 65)
        };

        var payload = AnonymousReportService.BuildPayload(activeWithBogusZero, snapshots, "1.4.3");
        Assert.Single(payload.UnknownHidCandidates);
        Assert.Equal("0x1111", payload.UnknownHidCandidates[0].Vid);
        Assert.Equal("0x2222", payload.UnknownHidCandidates[0].Pid);
    }

    [Fact]
    public void AnonymousReport_FilterAndRecordReportedCandidates_DeduplicatesPerDeviceAcrossRestarts()
    {
        var payload = new AnonymousReportPayload(
            AppVersion: "1.4.4",
            OsPlatform: "Windows",
            DetectedDeviceCount: 1,
            DetectedCategories: ["Mouse"],
            UnknownHidCandidates:
            [
                new UnknownHidCandidate("0x1111", "0x2222", "Already Sent Mouse", 64, 64, 0),
                new UnknownHidCandidate("0x3333", "0x4444", "Brand New Headset", 64, 64, 0)
            ]);

        var settings = new AppSettings
        {
            ReportedDeviceIds = ["0x1111:0x2222"]
        };

        // Case-insensitive match must filter out 0x1111:0x2222 and keep only 0x3333:0x4444
        var filtered = AnonymousReportService.FilterUnreportedCandidates(
            payload with
            {
                UnknownHidCandidates =
                [
                    new UnknownHidCandidate("0x1111", "0x2222", "Already Sent Mouse", 64, 64, 0),
                    new UnknownHidCandidate("0x3333", "0x4444", "Brand New Headset", 64, 64, 0)
                ]
            },
            ["1111:2222"]);

        Assert.Single(filtered.UnknownHidCandidates);
        Assert.Equal("0x3333", filtered.UnknownHidCandidates[0].Vid);
        Assert.Equal("0x4444", filtered.UnknownHidCandidates[0].Pid);

        AnonymousReportService.RecordReportedCandidates(settings, filtered.UnknownHidCandidates);
        AnonymousReportService.RecordReportedCandidates(settings, filtered.UnknownHidCandidates);

        Assert.Equal(2, settings.ReportedDeviceIds.Count);
        Assert.Contains("0x1111:0x2222", settings.ReportedDeviceIds);
        Assert.Contains("0x3333:0x4444", settings.ReportedDeviceIds);
    }
}
