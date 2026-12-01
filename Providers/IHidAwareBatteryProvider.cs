using BatteryWidget.Models;
using HidSharp;

namespace BatteryWidget.Providers;

/// <summary>
/// Allows the central HID bus coordinator to pass a single pre-enumerated,
/// ownership-filtered list of available HID interfaces per poll cycle.
/// </summary>
public interface IHidAwareBatteryProvider : IBatteryProvider
{
    Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(
        IReadOnlyList<HidDevice> availableHidDevices,
        CancellationToken cancellationToken = default);
}
