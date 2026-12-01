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
}
