using System.Text.RegularExpressions;
using BatteryWidget.Models;
using BatteryWidget.Providers;
using HidSharp;

namespace BatteryWidget.Services;

/// <summary>
/// Coordinates single-pass HID device enumeration and strict priority-based ownership
/// so each physical (VID, PID) peripheral is queried by at most one HID provider per poll cycle.
/// </summary>
public static partial class HidBusCoordinator
{
    [GeneratedRegex(@"([0-9A-Fa-f]{4})[-:]([0-9A-Fa-f]{4})", RegexOptions.Compiled)]
    private static partial Regex VidPidRegex();

    public static IReadOnlyList<HidDevice> SnapshotHidDevices()
    {
        try
        {
            return DeviceList.Local.GetHidDevices()
                .Where(d => d.VendorID > 0)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public static IEnumerable<(int Vid, int Pid)> ExtractHardwarePairs(DeviceBatteryInfo device)
    {
        bool yieldedAny = false;

        if (device.ClaimedHardwarePairs is { Count: > 0 })
        {
            foreach (var pair in device.ClaimedHardwarePairs)
            {
                if (pair.Vid > 0 && pair.Pid >= 0)
                {
                    yield return pair;
                    yieldedAny = true;
                }
            }
        }

        if (device.VendorId is > 0 && device.ProductId is >= 0)
        {
            var explicitPair = (device.VendorId.Value, device.ProductId.Value);
            if (device.ClaimedHardwarePairs is null || !device.ClaimedHardwarePairs.Contains(explicitPair))
            {
                yield return explicitPair;
                yieldedAny = true;
            }
        }

        if (yieldedAny || string.IsNullOrWhiteSpace(device.Id))
            yield break;

        var m = VidPidRegex().Match(device.Id);
        if (m.Success &&
            int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out int vid) &&
            int.TryParse(m.Groups[2].Value, System.Globalization.NumberStyles.HexNumber, null, out int pid) &&
            vid > 0)
        {
            yield return (vid, pid);
        }
    }

    public static string ExtractProviderPrefix(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return string.Empty;

        int dash = id.IndexOf('-');
        return (dash > 0 ? id[..dash] : id).ToLowerInvariant();
    }

    public static bool ShouldLockHardwareOwnership(DeviceBatteryInfo info)
    {
        if (!info.IsConnected)
            return false;

        return info.BatteryPercent >= 1
            || (info.BatteryPercent == 0 && info.IsCharging)
            || !string.IsNullOrEmpty(info.DisplayLevelText);
    }

    public static async Task<List<DeviceBatteryInfo>> PollHidProvidersSequentiallyAsync(
        IReadOnlyList<IHidAwareBatteryProvider> hidProviders,
        IReadOnlyList<HidDevice> allHidDevices,
        CancellationToken ct)
    {
        var results = new List<DeviceBatteryInfo>();
        if (hidProviders.Count == 0 || allHidDevices.Count == 0)
            return results;

        var claimed = new HashSet<(int Vid, int Pid)>();

        foreach (var provider in hidProviders)
        {
            ct.ThrowIfCancellationRequested();

            var available = allHidDevices
                .Where(d => !claimed.Contains((d.VendorID, d.ProductID)))
                .ToList();

            if (available.Count == 0)
                break;

            IReadOnlyList<DeviceBatteryInfo> found;
            try
            {
                found = await provider.PollDevicesAsync(available, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                continue;
            }

            foreach (var rawInfo in found)
            {
                var info = string.IsNullOrWhiteSpace(rawInfo.ProviderSource)
                    ? rawInfo with { ProviderSource = provider.ProviderName }
                    : rawInfo;

                results.Add(info);
                if (ShouldLockHardwareOwnership(info))
                {
                    foreach (var pair in ExtractHardwarePairs(info))
                        claimed.Add(pair);
                }
            }
        }

        return results;
    }
}
