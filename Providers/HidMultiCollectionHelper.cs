using System.Diagnostics;
using HidSharp;

namespace BatteryWidget.Providers;

/// <summary>
/// Safely queries 2.4GHz / 8K HID peripherals that split Output commands and Input battery replies
/// across sibling HID collections of the same (VID, PID) device.
/// Enforces UsagePage >= 0xFF00 before writing any vendor command.
/// </summary>
public static class HidMultiCollectionHelper
{
    public delegate (int Percent, bool IsCharging)? PacketParser(ReadOnlySpan<byte> data);

    public static (int Percent, bool IsCharging)? TryQueryAcrossCollections(
        IReadOnlyList<HidDevice> siblingCollections,
        ReadOnlySpan<byte> requestPayload,
        int timeoutMs,
        PacketParser parser)
    {
        if (siblingCollections.Count < 2 || requestPayload.IsEmpty)
            return null;

        var vendorCollections = new List<HidDevice>(siblingCollections.Count);
        foreach (var d in siblingCollections)
        {
            try
            {
                if (HidDescriptorHelpers.HasVendorUsagePage(d.GetReportDescriptor()))
                    vendorCollections.Add(d);
            }
            catch
            {
                // Skip unreadable descriptors
            }
        }

        if (vendorCollections.Count < 2)
            return null;

        var opened = new List<(HidDevice Dev, HidStream Stream)>(vendorCollections.Count);
        try
        {
            foreach (var dev in vendorCollections)
            {
                if (!dev.TryOpen(out var stream))
                    continue;

                stream.ReadTimeout = 20;
                stream.WriteTimeout = Math.Min(350, timeoutMs);
                opened.Add((dev, stream));
            }

            if (opened.Count < 2)
                return null;

            int reqLen = requestPayload.Length;
            var outHandles = opened
                .Where(x => x.Dev.GetMaxOutputReportLength() >= reqLen)
                .ToList();
            var inHandles = opened
                .Where(x => x.Dev.GetMaxInputReportLength() > 0)
                .Select(x => (x.Stream, Buf: new byte[x.Dev.GetMaxInputReportLength()]))
                .ToList();

            if (outHandles.Count == 0 || inHandles.Count == 0)
                return null;

            foreach (var (outDev, outStream) in outHandles)
            {
                try
                {
                    var req = new byte[outDev.GetMaxOutputReportLength()];
                    requestPayload.CopyTo(req);
                    outStream.Write(req, 0, req.Length);

                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < timeoutMs)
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
                                var parsed = parser(buf.AsSpan(0, read));
                                if (parsed.HasValue)
                                    return parsed;
                            }
                            catch (TimeoutException) { }
                            catch { }
                        }

                        if (!anyRead)
                            Thread.Sleep(10);
                    }
                }
                catch
                {
                    // Try next writable vendor collection
                }
            }
        }
        finally
        {
            foreach (var (_, stream) in opened)
            {
                try { stream.Dispose(); } catch { }
            }
        }

        return null;
    }
}
