using System.Runtime;
using System.Runtime.InteropServices;

namespace BatteryWidget.Services;

/// <summary>
/// Compacts the managed heap (including LOH) and trims the Windows process working set
/// at low-frequency boundaries so transient startup, UI, or poll allocations are returned to the OS.
/// </summary>
public static class MemoryTrimService
{
    public static bool ShouldTrimAfterPoll(int pollCount, int everyNPolls = 20)
        => pollCount > 0 && everyNPolls > 0 && (pollCount % everyNPolls == 0);

    public static void TrimWorkingSet(bool collectManaged = true)
    {
        try
        {
            if (collectManaged)
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }

            SetProcessWorkingSetSizeEx(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1), 0);
        }
        catch
        {
            // Memory trimming is strictly best-effort and non-fatal
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(
        IntPtr hProcess,
        IntPtr dwMinimumWorkingSetSize,
        IntPtr dwMaximumWorkingSetSize,
        uint Flags);
}
