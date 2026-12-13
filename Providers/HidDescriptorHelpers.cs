using HidSharp.Reports;

namespace BatteryWidget.Providers;

public static class HidDescriptorHelpers
{
    public static bool IsVendorUsagePage(int usagePage) => usagePage >= 0xFF00;

    public static bool HasVendorUsagePage(ReportDescriptor desc)
    {
        return desc.DeviceItems.Any(di =>
            di.Usages.GetAllValues().Any(u => IsVendorUsagePage((int)(u >> 16))));
    }

    public static bool HasUsagePage(ReportDescriptor desc, int usagePage)
    {
        return desc.DeviceItems.Any(di =>
            di.Usages.GetAllValues().Any(u => (int)(u >> 16) == usagePage));
    }

    /// <summary>
    /// Reads an unsigned little-endian bitfield (1..16 bits) from an HID report buffer
    /// where byte 0 is the Report ID and payload bits begin at byte 1.
    /// </summary>
    public static int? ReadUnsignedBits(ReadOnlySpan<byte> reportBuffer, int totalBitOffsetInPayload, int bitCount)
    {
        if (bitCount is < 1 or > 16 || totalBitOffsetInPayload < 0)
            return null;

        int firstByte = 1 + (totalBitOffsetInPayload / 8);
        int bitShift = totalBitOffsetInPayload % 8;
        int endBit = bitShift + bitCount;
        int bytesNeeded = (endBit + 7) / 8;

        if (firstByte + bytesNeeded > reportBuffer.Length)
            return null;

        uint accum = 0;
        for (int i = 0; i < bytesNeeded; i++)
            accum |= (uint)reportBuffer[firstByte + i] << (8 * i);

        uint mask = bitCount == 16 ? 0xFFFFu : ((1u << bitCount) - 1u);
        return (int)((accum >> bitShift) & mask);
    }

    public static bool IsPayloadAllZero(ReadOnlySpan<byte> reportBuffer)
    {
        if (reportBuffer.Length <= 1)
            return true;

        for (int i = 1; i < reportBuffer.Length; i++)
        {
            if (reportBuffer[i] != 0)
                return false;
        }
        return true;
    }
}
