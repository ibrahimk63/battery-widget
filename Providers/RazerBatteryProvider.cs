using BatteryWidget.Models;
using HidSharp;

namespace BatteryWidget.Providers;

/// <summary>
/// Reads battery percentage and charging status from Razer wireless mice, keyboards, and headsets
/// (VID 0x1532) using the 90-byte Razer Feature Report protocol with Synapse-safe command matching.
/// </summary>
public sealed class RazerBatteryProvider : IHidAwareBatteryProvider
{
    public const int RazerVendorId = 0x1532;
    private static readonly byte[] CandidateTransactionIds = [0x1F, 0x3F, 0xFF];

    public string ProviderName => "Razer Wireless HID";

    public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(CancellationToken cancellationToken = default) =>
        PollDevicesAsync(DeviceList.Local.GetHidDevices(RazerVendorId).ToList(), cancellationToken);

    public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(
        IReadOnlyList<HidDevice> availableHidDevices,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<DeviceBatteryInfo>>(() =>
        {
            var results = new List<DeviceBatteryInfo>();
            var devices = availableHidDevices
                .Where(d => d.VendorID == RazerVendorId && d.GetMaxFeatureReportLength() >= 90)
                .OrderByDescending(IsPreferredCollection)
                .ToList();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var device in devices)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string key = $"{device.VendorID:X4}:{device.ProductID:X4}";
                if (seen.Contains(key))
                    continue;

                var info = TryQueryRazer(device);
                if (info is not null)
                {
                    seen.Add(key);
                    results.Add(info);
                }
            }

            return results;
        }, cancellationToken);
    }

    private static bool IsPreferredCollection(HidDevice device)
    {
        if (device.DevicePath.Contains("mi_00", StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            var desc = device.GetReportDescriptor();
            return desc.DeviceItems.Any(di =>
                di.Usages.GetAllValues().Any(u => (int)(u >> 16) >= 0xFF00));
        }
        catch
        {
            return false;
        }
    }

    private static DeviceBatteryInfo? TryQueryRazer(HidDevice device)
    {
        try
        {
            if (!device.TryOpen(out var stream))
                return null;

            using (stream)
            {
                stream.ReadTimeout = 300;
                int featLen = device.GetMaxFeatureReportLength();
                bool hasReportIdPrefix = featLen >= 91;

                byte workingTxId = 0x1F;
                byte[]? batResp = null;

                foreach (byte txId in CandidateTransactionIds)
                {
                    var (status, resp) = SendRazerFeatureCommand(
                        stream, featLen, hasReportIdPrefix, txId, 0x07, 0x80, 0x02);

                    if (resp is not null)
                    {
                        workingTxId = txId;
                        batResp = resp;
                        break;
                    }

                    // 0x04 = device asleep / timeout; trying alternate TX IDs still helps older dongles on 0x3F/0xFF
                    if (status == 0x05)
                        continue;
                }

                if (batResp is null)
                    return null;

                var pct = ParseRazerBatteryPercent(batResp);
                if (!pct.HasValue)
                    return null;

                bool isCharging = false;
                var (_, chgResp) = SendRazerFeatureCommand(
                    stream, featLen, hasReportIdPrefix, workingTxId, 0x07, 0x84, 0x02);
                if (chgResp is { Length: >= 10 })
                    isCharging = chgResp[9] != 0;

                if (pct.Value == 0 && !isCharging)
                    return null;

                string name = TryGetProductName(device) ?? $"Razer ({device.ProductID:X4})";
                return new DeviceBatteryInfo
                {
                    Id = $"razer-{device.ProductID:X4}",
                    Name = name,
                    Category = BluetoothBatteryProvider.GuessCategory(name),
                    Connection = ConnectionKind.Wireless24Ghz,
                    BatteryPercent = pct.Value,
                    IsCharging = isCharging,
                    IsConnected = true,
                    VendorId = RazerVendorId,
                    ProductId = device.ProductID
                };
            }
        }
        catch
        {
            return null;
        }
    }

    private static (byte Status, byte[]? Response) SendRazerFeatureCommand(
        HidStream stream,
        int featLen,
        bool hasReportIdPrefix,
        byte transactionId,
        byte cmdClass,
        byte cmdId,
        byte dataSize)
    {
        var payload = new byte[90];
        payload[0] = 0x00; // Status: new command
        payload[1] = transactionId;
        payload[5] = dataSize;
        payload[6] = cmdClass;
        payload[7] = cmdId;
        payload[88] = ComputeRazerChecksum(payload);

        var txBuf = new byte[featLen];
        if (hasReportIdPrefix)
        {
            txBuf[0] = 0x00;
            Array.Copy(payload, 0, txBuf, 1, 90);
        }
        else
        {
            Array.Copy(payload, 0, txBuf, 0, 90);
        }

        var rxBuf = new byte[featLen];
        var resp = new byte[90];

        stream.SetFeature(txBuf);
        Thread.Sleep(60);

        int sends = 1;
        int foreignCount = 0;
        byte lastStatus = 0x00;

        for (int attempt = 0; attempt < 12; attempt++)
        {
            Array.Clear(rxBuf);
            rxBuf[0] = 0x00;
            stream.GetFeature(rxBuf);

            Array.Copy(rxBuf, hasReportIdPrefix ? 1 : 0, resp, 0, 90);
            lastStatus = resp[0];

            // 0x04 = device timeout/asleep, 0x05 = command not supported on this TX ID
            if (lastStatus is 0x04 or 0x05)
                return (lastStatus, null);

            if (lastStatus == 0x02)
            {
                if (IsMatchingRazerResponse(resp, cmdClass, cmdId))
                    return (lastStatus, resp);

                // Foreign packet (e.g., Razer Synapse 0x0F RGB frame); retry sending every 4th packet
                foreignCount++;
                if (foreignCount % 4 == 0 && sends < 3)
                {
                    stream.SetFeature(txBuf);
                    sends++;
                }
            }

            Thread.Sleep(80);
        }

        return (lastStatus, null);
    }

    public static bool IsMatchingRazerResponse(ReadOnlySpan<byte> response90, byte cmdClass, byte cmdId)
    {
        if (response90.Length < 90 || response90[0] != 0x02)
            return false;

        if (response90[6] != cmdClass || response90[7] != cmdId)
            return false;

        return ComputeRazerChecksum(response90) == response90[88];
    }

    public static byte ComputeRazerChecksum(ReadOnlySpan<byte> payload90)
    {
        byte crc = 0;
        int end = Math.Min(88, payload90.Length);
        for (int i = 2; i < end; i++)
            crc ^= payload90[i];
        return crc;
    }

    public static int? ParseRazerBatteryPercent(ReadOnlySpan<byte> response90)
    {
        if (response90.Length < 10 || response90[0] != 0x02)
            return null;

        int raw = response90[9];
        return Math.Clamp((int)Math.Round(raw * 100.0 / 255.0), 0, 100);
    }

    private static string? TryGetProductName(HidDevice device)
    {
        try { return device.GetProductName(); }
        catch { return null; }
    }
}
