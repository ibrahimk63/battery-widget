using BatteryWidget.Models;
using BatteryWidget.Providers;
using BatteryWidget.Services;
using HidSharp;
using Xunit;

namespace BatteryWidget.Tests;

public class Phase1HidOwnershipTests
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
        public List<(int Vid, int Pid)> ObservedPairs { get; } = [];
        public string ProviderName => name;

        public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DeviceBatteryInfo>>([]);

        public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(
            IReadOnlyList<HidDevice> availableHidDevices,
            CancellationToken cancellationToken = default)
        {
            ObservedPairs.AddRange(availableHidDevices.Select(d => (d.VendorID, d.ProductID)));
            return Task.FromResult(handler(availableHidDevices));
        }
    }

    [Fact]
    public async Task HidBusCoordinator_PollHidProvidersSequentially_ExcludesClaimedPairsFromLowerPriorityProviders()
    {
        var devices = new List<HidDevice>
        {
            new FakeHidDevice(0x04F3, 0x026F, @"\\?\hid#vid_04f3&pid_026f#1"),
            new FakeHidDevice(0x04F3, 0x026E, @"\\?\hid#vid_04f3&pid_026e#2"),
            new FakeHidDevice(0x3554, 0xFA12, @"\\?\hid#vid_3554&pid_fa12#3")
        };

        var highPriority = new FakeHidAwareProvider("Profile", available =>
        {
            if (available.Any(d => d.VendorID == 0x04F3 && d.ProductID == 0x026F))
            {
                return
                [
                    new DeviceBatteryInfo
                    {
                        Id = "profile-04F3-026F",
                        Name = "Throne Repel 8K",
                        BatteryPercent = 88,
                        IsConnected = true,
                        VendorId = 0x04F3,
                        ProductId = 0x026F,
                        ClaimedHardwarePairs = [(0x04F3, 0x026F), (0x04F3, 0x026E)]
                    }
                ];
            }
            return [];
        });

        var lowPriority = new FakeHidAwareProvider("UniversalCompX", available =>
            available
                .Select(d => new DeviceBatteryInfo
                {
                    Id = $"compx-{d.VendorID:X4}-{d.ProductID:X4}",
                    Name = d.GetProductName(),
                    BatteryPercent = 70,
                    IsConnected = true,
                    VendorId = d.VendorID,
                    ProductId = d.ProductID
                })
                .ToList());

        var results = await HidBusCoordinator.PollHidProvidersSequentiallyAsync(
            [highPriority, lowPriority], devices, CancellationToken.None);

        Assert.Equal(3, highPriority.ObservedPairs.Count);
        Assert.Single(lowPriority.ObservedPairs);
        Assert.Equal((0x3554, 0xFA12), lowPriority.ObservedPairs[0]);

        Assert.Equal(2, results.Count);
        Assert.Contains(results, r => r.Id == "profile-04F3-026F");
        Assert.Contains(results, r => r.Id == "compx-3554-FA12");
        Assert.DoesNotContain(results, r => r.Id.Contains("04F3-026E", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MonitorService_DeduplicateByHardwareIdentity_RemovesCrossProviderDuplicatesButKeepsSameProviderSlots()
    {
        var list = new List<DeviceBatteryInfo>
        {
            new()
            {
                Id = "profile-3554-F511",
                Name = "GHOST PRO",
                BatteryPercent = 90,
                IsConnected = true,
                VendorId = 0x3554,
                ProductId = 0xF511
            },
            new()
            {
                Id = "compx-3554-F511",
                Name = "GHOST PRO Duplicate",
                BatteryPercent = 90,
                IsConnected = true,
                VendorId = 0x3554,
                ProductId = 0xF511
            },
            new()
            {
                Id = "profile-04F3-026F",
                Name = "Throne Repel 8K",
                BatteryPercent = 75,
                IsConnected = true,
                VendorId = 0x04F3,
                ProductId = 0x026F,
                ClaimedHardwarePairs = [(0x04F3, 0x026F), (0x04F3, 0x026E)]
            },
            new()
            {
                Id = "compx-04F3-026E",
                Name = "Gaming Mouse Wired",
                BatteryPercent = 75,
                IsConnected = true,
                VendorId = 0x04F3,
                ProductId = 0x026E
            },
            new()
            {
                Id = "logi-C547-01",
                Name = "Logitech Superlight",
                BatteryPercent = 82,
                IsConnected = true,
                VendorId = 0x046D,
                ProductId = 0xC547
            },
            new()
            {
                Id = "logi-C547-02",
                Name = "Logitech G915 TKL",
                BatteryPercent = 64,
                IsConnected = true,
                VendorId = 0x046D,
                ProductId = 0xC547
            }
        };

        BatteryMonitorService.DeduplicateByHardwareIdentity(list);

        Assert.Equal(4, list.Count);
        Assert.Contains(list, d => d.Id == "profile-3554-F511");
        Assert.DoesNotContain(list, d => d.Id == "compx-3554-F511");
        Assert.Contains(list, d => d.Id == "profile-04F3-026F");
        Assert.DoesNotContain(list, d => d.Id == "compx-04F3-026E");
        Assert.Contains(list, d => d.Id == "logi-C547-01");
        Assert.Contains(list, d => d.Id == "logi-C547-02");
    }

    [Fact]
    public void HidDescriptorHelpers_IsVendorUsagePage_RejectsStandardPagesAndAcceptsVendorPages()
    {
        Assert.False(HidDescriptorHelpers.IsVendorUsagePage(0x0001));
        Assert.False(HidDescriptorHelpers.IsVendorUsagePage(0x000A));
        Assert.False(HidDescriptorHelpers.IsVendorUsagePage(0x000C));
        Assert.False(HidDescriptorHelpers.IsVendorUsagePage(0x000D));

        Assert.True(HidDescriptorHelpers.IsVendorUsagePage(0xFF00));
        Assert.True(HidDescriptorHelpers.IsVendorUsagePage(0xFF02));
        Assert.True(HidDescriptorHelpers.IsVendorUsagePage(0xFF1C));
        Assert.True(HidDescriptorHelpers.IsVendorUsagePage(0xFFFF));
    }

    [Fact]
    public void UniversalHidFingerprintProvider_RemovedHechiDuplicateWhileKeepingRapoo8KParser()
    {
        var nestedTypes = typeof(UniversalHidFingerprintProvider)
            .GetNestedTypes(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        var fpKindEnum = nestedTypes.FirstOrDefault(t => t.Name == "FingerprintKind");
        Assert.NotNull(fpKindEnum);
        Assert.DoesNotContain("Hechi8KReport0B", Enum.GetNames(fpKindEnum));

        var rapooPkt = new byte[19];
        rapooPkt[0] = 0x07;
        rapooPkt[7] = 2; // charging
        rapooPkt[8] = 77;
        Assert.Equal((77, true), UniversalHidFingerprintProvider.ParseRapoo8KReport(rapooPkt));
    }
}
