using System.Diagnostics;
using BatteryWidget.Models;
using HidSharp;

namespace BatteryWidget.Providers;

/// <summary>
/// Reads battery status from:
/// 1) HyperX Cloud III S Wireless (HP/HyperX VID 0x03F0, PID 0x02CC / 0x06BE) via 64B Report 0x0C/0x0D protocol
/// 2) HyperX Cloud III Wireless (HP/HyperX VID 0x03F0, PID 0x05B7 / 0x0FCC / 0x098D) via 62B Report 0x66 protocol
/// </summary>
public sealed class HyperXCloud3Provider : IHidAwareBatteryProvider
{
    public const int VendorId = 0x03F0;
    public static readonly int[] KnownProductIds = [0x05B7, 0x0FCC, 0x098D];
    public static readonly int[] Cloud3SPids = [0x02CC, 0x06BE];

    private const byte Cloud3SReportId = 0x0C;
    private const byte Cloud3SNotifyId = 0x0D;
    private const byte Cloud3SCmdBattery = 0x06;
    private const byte Cloud3SCmdCharging = 0x48;

    public string ProviderName => "HyperX Cloud III / III S Wireless";

    public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(CancellationToken cancellationToken = default) =>
        PollDevicesAsync(DeviceList.Local.GetHidDevices(VendorId).ToList(), cancellationToken);

    public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(
        IReadOnlyList<HidDevice> availableHidDevices,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<DeviceBatteryInfo>>(() =>
        {
            var allVendorDevices = availableHidDevices.Where(d => d.VendorID == VendorId).ToList();
            if (allVendorDevices.Count == 0)
                return [];

            var results = new List<DeviceBatteryInfo>();
            results.AddRange(PollCloud3SDevices(allVendorDevices, cancellationToken));
            results.AddRange(PollLegacyCloud3Devices(allVendorDevices, cancellationToken));
            return results;
        }, cancellationToken);
    }

    private static bool IsCloud3SDevice(HidDevice d) =>
        Cloud3SPids.Contains(d.ProductID) ||
        (TryGetProductName(d)?.Contains("Cloud III S", StringComparison.OrdinalIgnoreCase) ?? false);

    private static bool IsLegacyCloud3Device(HidDevice d) =>
        !IsCloud3SDevice(d) &&
        (KnownProductIds.Contains(d.ProductID) ||
         (TryGetProductName(d)?.Contains("Cloud III", StringComparison.OrdinalIgnoreCase) ?? false));

    private static List<DeviceBatteryInfo> PollCloud3SDevices(List<HidDevice> allVendorDevices, CancellationToken ct)
    {
        var results = new List<DeviceBatteryInfo>();
        var groups = allVendorDevices.Where(IsCloud3SDevice).GroupBy(d => d.ProductID);

        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            int pid = group.Key;
            var collections = group
                .OrderByDescending(IsVendorOrAudioCollection)
                .ThenByDescending(d => d.GetMaxOutputReportLength())
                .ToList();

            string displayName = collections
                .Select(TryGetProductName)
                .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n))
                ?? "HyperX Cloud III S Wireless";

            var opened = new List<(HidDevice Dev, HidStream Stream, bool DeclaresOut0C)>();
            try
            {
                foreach (var dev in collections)
                {
                    if (!dev.TryOpen(out var stream))
                        continue;

                    stream.ReadTimeout = 20;
                    stream.WriteTimeout = 300;
                    opened.Add((dev, stream, DeclaresOutputReport(dev, Cloud3SReportId)));
                }

                if (opened.Count > 0)
                {
                    HidStream? preferredOut = null;
                    int? pct = QueryCloud3S(opened, ref preferredOut, Cloud3SCmdBattery, "battery");
                    if (pct.HasValue)
                    {
                        int? chgState = QueryCloud3S(opened, ref preferredOut, Cloud3SCmdCharging, "charging");
                        bool isCharging = chgState is 1 or 2;

                        results.Add(new DeviceBatteryInfo
                        {
                            Id = $"hyperx-3s-{VendorId:X4}-{pid:X4}",
                            Name = displayName,
                            Category = DeviceCategory.Headset,
                            Connection = ConnectionKind.Wireless24Ghz,
                            BatteryPercent = pct.Value,
                            IsCharging = isCharging,
                            IsConnected = true,
                            VendorId = VendorId,
                            ProductId = pid
                        });
                        continue;
                    }
                }
            }
            catch
            {
                // Fallback to sleep card if dongle is attached
            }
            finally
            {
                foreach (var (_, stream, _) in opened)
                {
                    try { stream.Dispose(); } catch { /* ignore */ }
                }
            }

            results.Add(new DeviceBatteryInfo
            {
                Id = $"hyperx-3s-{VendorId:X4}-{pid:X4}",
                Name = displayName,
                Category = DeviceCategory.Headset,
                Connection = ConnectionKind.Wireless24Ghz,
                BatteryPercent = -1,
                IsConnected = false,
                StatusNote = "Uyku",
                VendorId = VendorId,
                ProductId = pid
            });
        }

        return results;
    }

    private static int? QueryCloud3S(
        List<(HidDevice Dev, HidStream Stream, bool DeclaresOut0C)> opened,
        ref HidStream? preferredOut,
        byte cmd,
        string expectedKind)
    {
        var outCandidates = new List<HidStream>();
        if (preferredOut is not null)
            outCandidates.Add(preferredOut);

        foreach (var entry in opened
            .Where(x => x.Dev.GetMaxOutputReportLength() >= 64)
            .OrderByDescending(x => x.DeclaresOut0C))
        {
            if (entry.Stream != preferredOut)
                outCandidates.Add(entry.Stream);
        }

        var inHandles = opened
            .Where(x => x.Dev.GetMaxInputReportLength() >= 7)
            .Select(x => (x.Stream, Buf: new byte[Math.Max(64, x.Dev.GetMaxInputReportLength())]))
            .ToList();

        if (outCandidates.Count == 0 || inHandles.Count == 0)
            return null;

        bool sent = false;
        foreach (var outStream in outCandidates)
        {
            try
            {
                int outLen = Math.Max(64, outStream.Device.GetMaxOutputReportLength());
                var req = new byte[outLen];
                req[0] = Cloud3SReportId;
                req[1] = 0x02;
                req[2] = 0x03;
                req[3] = 0x01;
                req[4] = 0x00;
                req[5] = cmd;
                outStream.Write(req, 0, req.Length);
                preferredOut = outStream;
                sent = true;
                break;
            }
            catch
            {
                // Try next collection
            }
        }

        if (!sent)
            return null;

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 1000)
        {
            bool anyRead = false;
            foreach (var (inStream, buf) in inHandles)
            {
                try
                {
                    int read = inStream.Read(buf, 0, buf.Length);
                    if (read <= 0)
                        continue;

                    anyRead = true;
                    var parsed = ParseCloud3SResponse(buf.AsSpan(0, read));
                    if (parsed.HasValue && string.Equals(parsed.Value.Kind, expectedKind, StringComparison.Ordinal))
                        return parsed.Value.Value;
                }
                catch (TimeoutException)
                {
                    // Normal when polling silent sibling collections
                }
                catch
                {
                    // Ignore unreadable collection handle
                }
            }

            if (!anyRead)
                Thread.Sleep(10);
        }

        return null;
    }

    /// <summary>
    /// Parses HyperX Cloud III S Wireless HID input/notification packets (Report ID 0x0C and 0x0D).
    /// </summary>
    public static (string Kind, int Value)? ParseCloud3SResponse(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 7 && data[0] == Cloud3SReportId)
        {
            byte cmd = data[5];
            byte val = data[6];
            if (cmd == Cloud3SCmdBattery)
                return val <= 100 ? ("battery", val) : null;
            if (cmd == Cloud3SCmdCharging)
                return val <= 2 ? ("charging", val) : null;
            return null;
        }

        if (data.Length >= 6 && data[0] == Cloud3SNotifyId)
        {
            byte ev = data[4];
            byte val = data[5];
            if (ev == 0x01)
                return val <= 100 ? ("battery", val) : null;
            if (ev == 0x0A)
                return val <= 2 ? ("charging", val) : null;
        }

        return null;
    }

    private static bool IsVendorOrAudioCollection(HidDevice device)
    {
        try
        {
            var desc = device.GetReportDescriptor();
            return desc.DeviceItems.Any(di =>
                di.Usages.GetAllValues().Any(u =>
                {
                    int page = (int)(u >> 16);
                    return page >= 0xFF00 || page == 0x01C0;
                }));
        }
        catch
        {
            return false;
        }
    }

    private static bool DeclaresOutputReport(HidDevice device, byte reportId)
    {
        try
        {
            return device.GetReportDescriptor().OutputReports.Any(r => r.ReportID == reportId);
        }
        catch
        {
            return false;
        }
    }

    private static List<DeviceBatteryInfo> PollLegacyCloud3Devices(List<HidDevice> allVendorDevices, CancellationToken ct)
    {
        var results = new List<DeviceBatteryInfo>();
        var devices = allVendorDevices.Where(IsLegacyCloud3Device).ToList();
        if (devices.Count == 0)
            return results;

        // Prioritize the 62-byte vendor-defined control interface (In=62, Out=62)
        var ordered = devices
            .OrderByDescending(d => d.GetMaxOutputReportLength() == 62 && d.GetMaxInputReportLength() == 62)
            .ThenByDescending(d => d.GetMaxOutputReportLength())
            .ToList();

        foreach (var device in ordered)
        {
            ct.ThrowIfCancellationRequested();
            var parsed = TryQueryLegacyDevice(device);
            if (parsed is not null)
            {
                results.Add(parsed);
                break;
            }
        }

        // Dongle is connected, but headset is asleep or powered off
        if (results.Count == 0 && ordered.Count > 0)
        {
            results.Add(new DeviceBatteryInfo
            {
                Id = $"hyperx-{ordered[0].VendorID:X4}-{ordered[0].ProductID:X4}",
                Name = GetDisplayName(ordered[0]),
                Category = DeviceCategory.Headset,
                Connection = ConnectionKind.Wireless24Ghz,
                BatteryPercent = -1,
                IsConnected = false,
                StatusNote = "Uyku",
                VendorId = ordered[0].VendorID,
                ProductId = ordered[0].ProductID
            });
        }

        return results;
    }

    private static DeviceBatteryInfo? TryQueryLegacyDevice(HidDevice device)
    {
        try
        {
            int outLen = device.GetMaxOutputReportLength();
            int inLen = device.GetMaxInputReportLength();
            if (outLen < 16 || inLen < 16)
                return null;

            if (!device.TryOpen(out var stream))
                return null;

            using (stream)
            {
                stream.ReadTimeout = 400;
                stream.WriteTimeout = 400;

                // 1) Primary Cloud III Wireless protocol: Report ID 0x66, Command 0x89 (battery)
                var req = new byte[outLen];
                req[0] = 0x66;
                req[1] = 0x89;
                stream.Write(req, 0, req.Length);

                var resp = new byte[inLen];
                int read = stream.Read(resp, 0, resp.Length);
                if (read > 0)
                {
                    var parsed = ParseBatteryResponse(resp.AsSpan(0, read));
                    if (parsed.HasValue)
                    {
                        bool isCharging = parsed.Value.IsCharging;
                        // Query charging state (0x66, 0x8A) if not already known
                        try
                        {
                            var chgReq = new byte[outLen];
                            chgReq[0] = 0x66;
                            chgReq[1] = 0x8A;
                            stream.Write(chgReq, 0, chgReq.Length);
                            var chgResp = new byte[inLen];
                            int chgRead = stream.Read(chgResp, 0, chgResp.Length);
                            if (chgRead >= 5 && chgResp[0] == 0x66 && chgResp[1] == 0x8A)
                                isCharging = chgResp[4] != 0 || chgResp[2] == 1;
                        }
                        catch
                        {
                            // Optional charging query
                        }

                        return new DeviceBatteryInfo
                        {
                            Id = $"hyperx-{device.VendorID:X4}-{device.ProductID:X4}",
                            Name = GetDisplayName(device),
                            Category = DeviceCategory.Headset,
                            Connection = ConnectionKind.Wireless24Ghz,
                            BatteryPercent = parsed.Value.Percent,
                            IsCharging = isCharging,
                            IsConnected = true,
                            VendorId = device.VendorID,
                            ProductId = device.ProductID
                        };
                    }
                }
            }
        }
        catch
        {
            // Ignore unreadable HID interfaces
        }

        return null;
    }

    /// <summary>
    /// Parses HyperX Cloud III Wireless HID battery response packets.
    /// </summary>
    public static (int Percent, bool IsCharging)? ParseBatteryResponse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5)
            return null;

        // Pattern 1 (Cloud III Wireless 62-byte): [0x66, 0x89, ..., percent at index 4 (or 3)]
        if (data[0] == 0x66 && data[1] == 0x89)
        {
            int pct = data[4];
            if (pct is >= 1 and <= 100)
                return (pct, data.Length > 5 && data[5] == 1);

            if (data[3] is >= 1 and <= 100)
                return (data[3], data.Length > 4 && data[4] == 1);
        }

        // Pattern 2 (Legacy / NGENUITY): [0x06, 0xFF, 0xBB, 0x02, ..., percent, charging]
        for (int i = 0; i < data.Length - 4; i++)
        {
            if (data[i] == 0xFF && data[i + 1] == 0xBB && data[i + 2] == 0x02)
            {
                int percentIdx = i + 4;
                if (percentIdx < data.Length)
                {
                    int pct = data[percentIdx];
                    if (pct is >= 0 and <= 100)
                    {
                        bool charging = (percentIdx + 1 < data.Length) && (data[percentIdx + 1] == 1 || data[percentIdx + 1] == 2);
                        return (pct, charging);
                    }
                }
            }
        }

        return null;
    }

    private static string GetDisplayName(HidDevice device)
    {
        var raw = TryGetProductName(device);
        return string.IsNullOrWhiteSpace(raw) ? "HyperX Cloud III" : raw;
    }

    private static string? TryGetProductName(HidDevice device)
    {
        try { return device.GetProductName(); }
        catch { return null; }
    }
}
