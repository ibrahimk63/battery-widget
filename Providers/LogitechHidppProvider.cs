using System.Collections.Concurrent;
using System.Text;
using BatteryWidget.Models;
using HidSharp;

namespace BatteryWidget.Providers;

/// <summary>
/// Reads battery levels from Logitech wireless mice, keyboards, and headsets via HID++ 2.0:
/// - Unified Battery (0x1004)
/// - Battery Level Status (0x1000)
/// - Battery Voltage (0x1001, e.g. G305 / G502 Lightspeed)
/// - Device Name (0x0005) across Unifying/Bolt/Lightspeed slots 1..6 and 0xFF
/// </summary>
public sealed class LogitechHidppProvider : IHidAwareBatteryProvider
{
    public const int LogitechVendorId = 0x046D;

    private static readonly (int Mv, int Pct)[] LiIonCurve =
    [
        (4186, 100),
        (4067, 90),
        (3989, 80),
        (3922, 70),
        (3859, 60),
        (3811, 50),
        (3778, 40),
        (3751, 30),
        (3717, 20),
        (3671, 10),
        (3500, 1)
    ];

    private static readonly (int Mv, int Pct)[] AaCellCurve =
    [
        (1500, 100),
        (1400, 80),
        (1300, 55),
        (1200, 30),
        (1100, 10),
        (1000, 1)
    ];

    private readonly ConcurrentDictionary<string, string> _deviceNameCache = new(StringComparer.OrdinalIgnoreCase);

    public string ProviderName => "Logitech HID++ 2.0";

    public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(CancellationToken cancellationToken = default) =>
        PollDevicesAsync(DeviceList.Local.GetHidDevices(LogitechVendorId).ToList(), cancellationToken);

    public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(
        IReadOnlyList<HidDevice> availableHidDevices,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<DeviceBatteryInfo>>(() =>
        {
            var results = new List<DeviceBatteryInfo>();
            var devices = availableHidDevices
                .Where(d => d.VendorID == LogitechVendorId &&
                            d.GetMaxOutputReportLength() >= 20 &&
                            d.GetMaxInputReportLength() >= 20)
                .ToList();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var device in devices)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var desc = device.GetReportDescriptor();
                    if (!desc.OutputReports.Any(r => r.ReportID == 0x11))
                        continue;

                    if (!device.TryOpen(out var stream))
                        continue;

                    using (stream)
                    {
                        stream.ReadTimeout = 250;
                        stream.WriteTimeout = 250;

                        byte[] indices = [0xFF, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06];
                        foreach (byte devIdx in indices)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var parsed = TryQuerySlot(stream, devIdx);
                            if (parsed is null)
                                continue;

                            string id = $"logi-{device.ProductID:X4}-{devIdx:X2}";
                            if (!seen.Add(id))
                                continue;

                            string cacheKey = $"{device.ProductID:X4}:{devIdx:X2}";
                            if (!_deviceNameCache.TryGetValue(cacheKey, out var realName))
                            {
                                realName = QueryDeviceName(stream, devIdx) ?? string.Empty;
                                if (!string.IsNullOrWhiteSpace(realName))
                                    _deviceNameCache[cacheKey] = realName;
                            }

                            string baseName = !string.IsNullOrWhiteSpace(realName)
                                ? realName
                                : (TryGetProductName(device) ?? "Logitech Cihazı");

                            results.Add(new DeviceBatteryInfo
                            {
                                Id = id,
                                Name = baseName,
                                Category = BluetoothBatteryProvider.GuessCategory(baseName),
                                Connection = ConnectionKind.Wireless24Ghz,
                                BatteryPercent = parsed.Value.Percent,
                                IsCharging = parsed.Value.IsCharging,
                                IsConnected = true,
                                VendorId = LogitechVendorId,
                                ProductId = device.ProductID
                            });

                            if (devIdx == 0xFF)
                                break;
                        }
                    }
                }
                catch
                {
                    // Skip busy or non-HID++ interfaces
                }
            }

            return results;
        }, cancellationToken);
    }

    private static (int Percent, bool IsCharging)? TryQuerySlot(HidStream stream, byte devIdx)
    {
        byte featureIdx = GetFeatureIndex(stream, devIdx, 0x10, 0x04);
        bool isUnified = true;
        bool isVoltage = false;

        if (featureIdx == 0)
        {
            featureIdx = GetFeatureIndex(stream, devIdx, 0x10, 0x00);
            isUnified = false;
        }

        if (featureIdx == 0)
        {
            featureIdx = GetFeatureIndex(stream, devIdx, 0x10, 0x01);
            isVoltage = featureIdx != 0;
        }

        if (featureIdx == 0)
            return null;

        // Function 0x10 on 0x1004; Function 0x00 on 0x1000 and 0x1001
        var req = new byte[20];
        req[0] = 0x11;
        req[1] = devIdx;
        req[2] = featureIdx;
        req[3] = (byte)(isUnified ? 0x10 : 0x00);

        stream.Write(req, 0, req.Length);

        var resp = new byte[20];
        for (int i = 0; i < 3; i++)
        {
            int read = stream.Read(resp, 0, resp.Length);
            if (read <= 0)
                break;
            if (resp[0] == 0x11 && resp[1] == devIdx && resp[2] == 0xFF)
                return null; // HID++ 2.0 error response (fast-fail)
            if (resp[0] == 0x11 && resp[1] == devIdx && resp[2] == featureIdx)
            {
                return isVoltage
                    ? ParseHidppVoltageResponse(resp.AsSpan(0, read))
                    : ParseHidppBatteryResponse(resp.AsSpan(0, read), isUnified);
            }
        }

        return null;
    }

    private static string? QueryDeviceName(HidStream stream, byte devIdx)
    {
        try
        {
            byte nameFeatureIdx = GetFeatureIndex(stream, devIdx, 0x00, 0x05);
            if (nameFeatureIdx == 0)
                return null;

            // Function 0x00: getDeviceNameCount()
            var countReq = new byte[20];
            countReq[0] = 0x11;
            countReq[1] = devIdx;
            countReq[2] = nameFeatureIdx;
            countReq[3] = 0x00;
            stream.Write(countReq, 0, countReq.Length);

            int nameLen = 0;
            var resp = new byte[20];
            for (int i = 0; i < 3; i++)
            {
                int read = stream.Read(resp, 0, resp.Length);
                if (read < 5)
                    break;
                if (resp[0] == 0x11 && resp[1] == devIdx && resp[2] == 0xFF)
                    return null;
                if (resp[0] == 0x11 && resp[1] == devIdx && resp[2] == nameFeatureIdx)
                {
                    nameLen = Math.Clamp((int)resp[4], 0, 48);
                    break;
                }
            }

            if (nameLen <= 0)
                return null;

            var nameBytes = new List<byte>(nameLen);
            for (int offset = 0; offset < nameLen; offset += 16)
            {
                var getReq = new byte[20];
                getReq[0] = 0x11;
                getReq[1] = devIdx;
                getReq[2] = nameFeatureIdx;
                getReq[3] = 0x10; // getDeviceName(charIndex)
                getReq[4] = (byte)offset;
                stream.Write(getReq, 0, getReq.Length);

                bool chunkRead = false;
                for (int i = 0; i < 3; i++)
                {
                    int read = stream.Read(resp, 0, resp.Length);
                    if (read < 5)
                        break;
                    if (resp[0] == 0x11 && resp[1] == devIdx && resp[2] == 0xFF)
                        return null;
                    if (resp[0] == 0x11 && resp[1] == devIdx && resp[2] == nameFeatureIdx)
                    {
                        int count = Math.Min(Math.Min(16, nameLen - offset), read - 4);
                        for (int b = 0; b < count; b++)
                            nameBytes.Add(resp[4 + b]);
                        chunkRead = true;
                        break;
                    }
                }

                if (!chunkRead)
                    break;
            }

            return SanitizeHidppDeviceName(nameBytes.ToArray());
        }
        catch
        {
            return null;
        }
    }

    private static byte GetFeatureIndex(HidStream stream, byte devIdx, byte msb, byte lsb)
    {
        try
        {
            var req = new byte[20];
            req[0] = 0x11;
            req[1] = devIdx;
            req[2] = 0x00; // Root feature
            req[3] = 0x00; // GetFeature
            req[4] = msb;
            req[5] = lsb;
            stream.Write(req, 0, req.Length);

            var resp = new byte[20];
            for (int i = 0; i < 3; i++)
            {
                int read = stream.Read(resp, 0, resp.Length);
                if (read < 5)
                    break;
                if (resp[0] == 0x11 && resp[1] == devIdx && resp[2] == 0xFF)
                    return 0; // HID++ error: slot offline or feature unsupported
                if (resp[0] == 0x11 && resp[1] == devIdx && resp[2] == 0x00)
                    return resp[4];
            }
        }
        catch
        {
            // Slot inactive or error
        }
        return 0;
    }

    public static (int Percent, bool IsCharging)? ParseHidppBatteryResponse(ReadOnlySpan<byte> data, bool isUnified)
    {
        if (data.Length < 7 || data[0] != 0x11)
            return null;

        int percent = data[4];
        if (percent is < 0 or > 100)
            return null;

        int statusCode = isUnified ? data[6] : data[5];
        bool isCharging = isUnified
            ? statusCode is 1 or 2 or 3
            : statusCode is 1 or 2 or 3 or 4;

        if (percent == 0 && !isCharging)
            return null;

        return (percent, isCharging);
    }

    public static (int Percent, bool IsCharging)? ParseHidppVoltageResponse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 7 || data[0] != 0x11)
            return null;

        int mv = (data[4] << 8) | data[5];
        bool isCharging = (data[6] & 0x80) != 0;

        if (mv is >= 3200 and <= 4350)
            return (InterpolateCurve(mv, LiIonCurve), isCharging);

        if (mv is >= 900 and <= 1650)
            return (InterpolateCurve(mv, AaCellCurve), isCharging);

        return null;
    }

    private static int InterpolateCurve(int mv, ReadOnlySpan<(int Mv, int Pct)> points)
    {
        if (mv >= points[0].Mv)
            return points[0].Pct;
        if (mv <= points[^1].Mv)
            return points[^1].Pct;

        for (int i = 0; i < points.Length - 1; i++)
        {
            var (highMv, highPct) = points[i];
            var (lowMv, lowPct) = points[i + 1];
            if (mv >= lowMv)
            {
                double ratio = (double)(mv - lowMv) / (highMv - lowMv);
                return Math.Clamp((int)Math.Round(lowPct + ratio * (highPct - lowPct)), 1, 100);
            }
        }

        return points[^1].Pct;
    }

    public static string? SanitizeHidppDeviceName(ReadOnlySpan<byte> rawAscii)
    {
        if (rawAscii.IsEmpty)
            return null;

        var sb = new StringBuilder(rawAscii.Length);
        foreach (byte b in rawAscii)
        {
            if (b == 0x00)
                break;
            if (b is >= 0x20 and <= 0x7E)
                sb.Append((char)b);
        }

        string trimmed = sb.ToString().Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static string? TryGetProductName(HidDevice device)
    {
        try { return device.GetProductName(); }
        catch { return null; }
    }
}
