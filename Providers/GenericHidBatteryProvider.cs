using System.Collections.Concurrent;
using BatteryWidget.Models;
using HidSharp;
using HidSharp.Reports;

namespace BatteryWidget.Providers;

/// <summary>
/// Auto-discovers any standard USB/wireless HID device reporting a standard HID Battery Strength (0x06/0x20)
/// or Battery System Remaining Capacity / Absolute State of Charge (0x85/0x66, 0x85/0x65).
/// Skips devices handled by dedicated providers and internal ACPI/laptop batteries.
/// </summary>
public sealed class GenericHidBatteryProvider : IHidAwareBatteryProvider
{
    private static readonly HashSet<int> DedicatedVendorIds = [0x03F0, 0x0BDA, 0x054C, 0x046D, 0x1532, 0x1038, 0x36A7];
    private const uint UsageBatteryStrength = 0x00060020;       // Generic Device Controls -> Battery Strength
    private const uint UsageAbsoluteSoc = 0x00850065;           // Battery System -> Absolute State of Charge
    private const uint UsageRemainingCapacity = 0x00850066;     // Battery System -> Remaining Capacity
    private const uint UsageCharging = 0x00850044;              // Battery System -> Charging
    private const uint UsageAcPresent = 0x008500D0;             // Battery System -> AC Present

    private sealed record CachedHidBatteryTarget(
        string DevicePath,
        byte ReportId,
        int ReportLength,
        int BitOffsetInPayload,
        int BitCount,
        int LogicalMin,
        int LogicalMax,
        int? ChargingBitOffsetInPayload,
        int ChargingBitCount,
        bool IsFeatureReport);

    private readonly ConcurrentDictionary<string, CachedHidBatteryTarget?> _descriptorCache = new(StringComparer.OrdinalIgnoreCase);

    public string ProviderName => "Standart USB/HID Pil Aygıtları";

    public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(CancellationToken cancellationToken = default) =>
        PollDevicesAsync(DeviceList.Local.GetHidDevices().Where(d => d.VendorID > 0).ToList(), cancellationToken);

    public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(
        IReadOnlyList<HidDevice> availableHidDevices,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<DeviceBatteryInfo>>(() =>
        {
            var results = new List<DeviceBatteryInfo>();
            var devices = availableHidDevices
                .Where(d => d.VendorID > 0 && !DedicatedVendorIds.Contains(d.VendorID))
                .ToList();

            var activePaths = new HashSet<string>(devices.Select(d => d.DevicePath), StringComparer.OrdinalIgnoreCase);
            foreach (var key in _descriptorCache.Keys)
            {
                if (!activePaths.Contains(key))
                    _descriptorCache.TryRemove(key, out _);
            }

            foreach (var device in devices)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var target = _descriptorCache.GetOrAdd(device.DevicePath, _ => InspectDescriptor(device));
                if (target is null || !target.IsFeatureReport)
                    continue;

                var reading = TryReadFeatureBattery(device, target);
                if (!reading.HasValue)
                    continue;

                string name = TryGetProductName(device) ?? $"HID Cihazı ({device.VendorID:X4}:{device.ProductID:X4})";
                if (IsInternalLaptopBattery(name))
                    continue;

                results.Add(new DeviceBatteryInfo
                {
                    Id = $"hid-std-{device.VendorID:X4}-{device.ProductID:X4}",
                    Name = name,
                    Category = BluetoothBatteryProvider.GuessCategory(name),
                    Connection = ConnectionKind.Wireless24Ghz,
                    BatteryPercent = reading.Value.Percent,
                    IsCharging = reading.Value.IsCharging,
                    IsConnected = true,
                    VendorId = device.VendorID,
                    ProductId = device.ProductID
                });
            }

            return results;
        }, cancellationToken);
    }

    private static CachedHidBatteryTarget? InspectDescriptor(HidDevice device)
    {
        try
        {
            if (device.GetMaxFeatureReportLength() <= 0)
                return null;

            var desc = device.GetReportDescriptor();
            foreach (var report in desc.FeatureReports)
            {
                int totalBitsBefore = 0;
                int? chargingBitOffset = null;
                int chargingBitCount = 0;

                foreach (var item in report.DataItems)
                {
                    var usages = item.Usages.GetAllValues().ToList();
                    if (chargingBitOffset is null &&
                        item.ElementBits is >= 1 and <= 8 &&
                        usages.Any(u => u == UsageCharging || u == UsageAcPresent))
                    {
                        chargingBitOffset = totalBitsBefore;
                        chargingBitCount = item.ElementBits;
                    }
                    totalBitsBefore += item.TotalBits;
                }

                totalBitsBefore = 0;
                foreach (var item in report.DataItems)
                {
                    bool matches = item.Usages.GetAllValues().Any(u =>
                        u == UsageBatteryStrength || u == UsageAbsoluteSoc || u == UsageRemainingCapacity);

                    int span = item.LogicalMaximum - item.LogicalMinimum;
                    if (matches && item.ElementCount >= 1 && item.ElementBits is >= 2 and <= 16 && span >= 3)
                    {
                        return new CachedHidBatteryTarget(
                            device.DevicePath,
                            report.ReportID,
                            Math.Max(report.Length, device.GetMaxFeatureReportLength()),
                            totalBitsBefore,
                            item.ElementBits,
                            item.LogicalMinimum,
                            item.LogicalMaximum,
                            chargingBitOffset,
                            chargingBitCount,
                            true);
                    }

                    totalBitsBefore += item.TotalBits;
                }
            }
        }
        catch
        {
            // Ignore unreadable descriptors
        }

        return null;
    }

    private static (int Percent, bool IsCharging)? TryReadFeatureBattery(HidDevice device, CachedHidBatteryTarget target)
    {
        try
        {
            if (!device.TryOpen(out var stream))
                return null;

            using (stream)
            {
                stream.ReadTimeout = 250;
                var buf = new byte[target.ReportLength];
                buf[0] = target.ReportId;
                stream.GetFeature(buf);

                if (HidDescriptorHelpers.IsPayloadAllZero(buf))
                    return null;

                int? rawOpt = HidDescriptorHelpers.ReadUnsignedBits(buf, target.BitOffsetInPayload, target.BitCount);
                if (!rawOpt.HasValue)
                    return null;

                bool isCharging = false;
                if (target.ChargingBitOffsetInPayload.HasValue)
                {
                    int? chgRaw = HidDescriptorHelpers.ReadUnsignedBits(
                        buf, target.ChargingBitOffsetInPayload.Value, target.ChargingBitCount);
                    isCharging = chgRaw is > 0;
                }

                int raw = rawOpt.Value;
                if (raw > target.LogicalMax && raw <= 100 && target.LogicalMax < 100)
                {
                    // Some firmwares declare e.g. 0..10 in descriptor but send 0..100 directly
                }
                else if (raw < target.LogicalMin)
                {
                    return null;
                }

                int span = Math.Max(1, target.LogicalMax - target.LogicalMin);
                int pct = Math.Clamp((int)Math.Round((raw - target.LogicalMin) * 100.0 / span), 0, 100);

                if (pct == 0 && !isCharging)
                    return null;

                return (pct, isCharging);
            }
        }
        catch
        {
            return null;
        }
    }

    private static bool IsInternalLaptopBattery(string name)
    {
        return name.Contains("ACPI", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Internal Battery", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("System Battery", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryGetProductName(HidDevice device)
    {
        try { return device.GetProductName(); }
        catch { return null; }
    }
}
