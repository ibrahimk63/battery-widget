using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using BatteryWidget.Models;
using Microsoft.Win32.SafeHandles;

namespace BatteryWidget.Providers;

/// <summary>
/// Reads peripheral batteries directly from Windows OS battery class devices (GUID_DEVICE_BATTERY)
/// via Win32 SetupAPI + IOCTL_BATTERY_*, catching HID/BLE/wireless devices locked by OS drivers.
/// Strictly excludes internal laptop/UPS system batteries via ACPI ID checks and BATTERY_SYSTEM_BATTERY.
/// </summary>
public sealed partial class WindowsPeripheralBatteryProvider : IBatteryProvider
{
    public const uint BatterySystemBatteryFlag = 0x80000000;
    public const uint BatteryCapacityRelativeFlag = 0x40000000;
    public const uint BatteryChargingFlag = 0x00000004;
    public const uint BatteryUnknownCapacity = 0xFFFFFFFF;

    [GeneratedRegex(@"VID_([0-9A-Fa-f]{4}).*PID_([0-9A-Fa-f]{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex VidPidHardwareRegex();

    public string ProviderName => "Windows OS Çevre Birimi Pili";

    public Task<IReadOnlyList<DeviceBatteryInfo>> PollDevicesAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<DeviceBatteryInfo>>(() => ReadPeripheralBatteries(cancellationToken), cancellationToken);
    }

    public static (int Percent, bool IsCharging)? ParseBatteryStatus(
        uint capabilities,
        uint fullChargedCapacity,
        uint powerState,
        uint capacity)
    {
        if ((capabilities & BatterySystemBatteryFlag) != 0)
            return null;

        if (capacity == BatteryUnknownCapacity)
            return null;

        bool isCharging = (powerState & BatteryChargingFlag) != 0;
        int percent;

        if (fullChargedCapacity > 0 && fullChargedCapacity != BatteryUnknownCapacity &&
            (capabilities & BatteryCapacityRelativeFlag) == 0)
        {
            percent = Math.Clamp((int)Math.Round(capacity * 100.0 / fullChargedCapacity), 0, 100);
        }
        else if (capacity <= 100)
        {
            percent = (int)capacity;
        }
        else
        {
            return null;
        }

        if (percent == 0 && !isCharging)
            return null;

        return (percent, isCharging);
    }

    public static bool IsSystemOrInternalBatteryDescriptor(string? instanceOrHardwareId, string? friendlyName)
    {
        string id = instanceOrHardwareId ?? string.Empty;
        if (id.Contains(@"ACPI\", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("PNP0C0A", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("ACPI0003", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string name = friendlyName ?? string.Empty;
        return name.Contains("ACPI", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Internal Battery", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("System Battery", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Microsoft AC Adapter", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("UPS", StringComparison.OrdinalIgnoreCase);
    }

    private static List<DeviceBatteryInfo> ReadPeripheralBatteries(CancellationToken ct)
    {
        var results = new List<DeviceBatteryInfo>();
        Guid batteryInterfaceGuid = new("72631e54-78a4-11d0-bcf7-00aa00b7b32a");

        IntPtr devInfoSet = SetupDiGetClassDevsW(
            in batteryInterfaceGuid,
            null,
            IntPtr.Zero,
            DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);

        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1))
            return results;

        try
        {
            var interfaceData = new SP_DEVICE_INTERFACE_DATA
            {
                cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
            };

            uint index = 0;
            while (SetupDiEnumDeviceInterfaces(devInfoSet, IntPtr.Zero, in batteryInterfaceGuid, index++, ref interfaceData))
            {
                ct.ThrowIfCancellationRequested();

                var detail = GetInterfaceDetail(devInfoSet, ref interfaceData);
                if (detail is null)
                    continue;

                var (devicePath, devInfoData) = detail.Value;
                string? instanceId = TryGetStringProperty(devInfoSet, ref devInfoData, DEVPKEY_Device_InstanceId);
                string? hardwareId = TryGetRegistryString(devInfoSet, ref devInfoData, SPDRP_HARDWAREID);
                string? name = TryGetStringProperty(devInfoSet, ref devInfoData, DEVPKEY_Device_FriendlyName)
                            ?? TryGetStringProperty(devInfoSet, ref devInfoData, DEVPKEY_Device_DeviceDesc);

                if (IsSystemOrInternalBatteryDescriptor(instanceId, name) ||
                    IsSystemOrInternalBatteryDescriptor(hardwareId, name))
                {
                    continue;
                }

                var reading = QueryBatteryIoctl(devicePath);
                if (!reading.HasValue)
                    continue;

                string? containerId = TryGetGuidProperty(devInfoSet, ref devInfoData, DEVPKEY_Device_ContainerId);
                var (vid, pid) = ParseVidPid(hardwareId) ?? ParseVidPid(instanceId) ?? (null, null);

                string cleanName = string.IsNullOrWhiteSpace(name)
                    ? (vid is > 0 && pid is >= 0 ? $"Kablosuz Cihaz ({vid:X4}:{pid:X4})" : "Windows Pil Aygıtı")
                    : BluetoothBatteryProvider.NormalizeBluetoothName(name);

                string key = vid is > 0 && pid is >= 0
                    ? $"{vid:X4}-{pid:X4}"
                    : (!string.IsNullOrWhiteSpace(containerId) ? containerId : (instanceId ?? devicePath).GetHashCode().ToString("X8"));

                ConnectionKind conn = (!string.IsNullOrEmpty(instanceId) &&
                                       (instanceId.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase) ||
                                        instanceId.Contains("BTHLE", StringComparison.OrdinalIgnoreCase)))
                    ? ConnectionKind.Bluetooth
                    : ConnectionKind.Wireless24Ghz;

                results.Add(new DeviceBatteryInfo
                {
                    Id = $"win-batt-{key}",
                    Name = cleanName,
                    Category = BluetoothBatteryProvider.GuessCategory(cleanName),
                    Connection = conn,
                    BatteryPercent = reading.Value.Percent,
                    IsCharging = reading.Value.IsCharging,
                    IsConnected = true,
                    VendorId = vid,
                    ProductId = pid,
                    ContainerId = containerId,
                    ConfidenceScore = 72,
                    ProviderSource = "Windows OS Pil"
                });
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Non-fatal SetupAPI error
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        return results;
    }

    private static (int Percent, bool IsCharging)? QueryBatteryIoctl(string devicePath)
    {
        try
        {
            using var handle = OpenBatteryHandle(devicePath);
            if (handle is null || handle.IsInvalid)
                return null;

            uint waitTimeout = 0;
            if (!DeviceIoControl(
                    handle,
                    IOCTL_BATTERY_QUERY_TAG,
                    ref waitTimeout,
                    sizeof(uint),
                    out uint batteryTag,
                    sizeof(uint),
                    out _,
                    IntPtr.Zero) || batteryTag == 0)
            {
                return null;
            }

            var queryInfo = new BATTERY_QUERY_INFORMATION
            {
                BatteryTag = batteryTag,
                InformationLevel = 0, // BatteryInformation
                AtRate = 0
            };

            if (!DeviceIoControl(
                    handle,
                    IOCTL_BATTERY_QUERY_INFORMATION,
                    in queryInfo,
                    Marshal.SizeOf<BATTERY_QUERY_INFORMATION>(),
                    out BATTERY_INFORMATION info,
                    Marshal.SizeOf<BATTERY_INFORMATION>(),
                    out _,
                    IntPtr.Zero))
            {
                return null;
            }

            if ((info.Capabilities & BatterySystemBatteryFlag) != 0)
                return null;

            var waitStatus = new BATTERY_WAIT_STATUS
            {
                BatteryTag = batteryTag,
                Timeout = 0,
                PowerState = 0,
                LowCapacity = 0,
                HighCapacity = 0
            };

            if (!DeviceIoControl(
                    handle,
                    IOCTL_BATTERY_QUERY_STATUS,
                    in waitStatus,
                    Marshal.SizeOf<BATTERY_WAIT_STATUS>(),
                    out BATTERY_STATUS status,
                    Marshal.SizeOf<BATTERY_STATUS>(),
                    out _,
                    IntPtr.Zero))
            {
                return null;
            }

            return ParseBatteryStatus(info.Capabilities, info.FullChargedCapacity, status.PowerState, status.Capacity);
        }
        catch
        {
            return null;
        }
    }

    private static SafeFileHandle? OpenBatteryHandle(string devicePath)
    {
        var handle = CreateFileW(
            devicePath,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (!handle.IsInvalid)
            return handle;

        handle.Dispose();
        handle = CreateFileW(
            devicePath,
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (!handle.IsInvalid)
            return handle;

        handle.Dispose();
        return null;
    }

    private static (int? Vid, int? Pid)? ParseVidPid(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var m = VidPidHardwareRegex().Match(text);
        if (m.Success &&
            int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out int vid) &&
            int.TryParse(m.Groups[2].Value, System.Globalization.NumberStyles.HexNumber, null, out int pid) &&
            vid > 0)
        {
            return (vid, pid);
        }

        return null;
    }

    #region Win32 SetupAPI & Battery IOCTL P/Invoke

    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    private const uint SPDRP_HARDWAREID = 0x00000001;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint DEVPROP_TYPE_GUID = 0x0000000D;
    private const uint DEVPROP_TYPE_STRING = 0x00000012;

    private const uint IOCTL_BATTERY_QUERY_TAG = 0x00294040;
    private const uint IOCTL_BATTERY_QUERY_INFORMATION = 0x00294044;
    private const uint IOCTL_BATTERY_QUERY_STATUS = 0x0029404C;

    private static readonly DEVPROPKEY DEVPKEY_Device_DeviceDesc = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 2
    };

    private static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 14
    };

    private static readonly DEVPROPKEY DEVPKEY_Device_InstanceId = new()
    {
        fmtid = new Guid("78C34FC8-104A-4ACA-9EA4-524D52996E57"),
        pid = 256
    };

    private static readonly DEVPROPKEY DEVPKEY_Device_ContainerId = new()
    {
        fmtid = new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"),
        pid = 2
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BATTERY_QUERY_INFORMATION
    {
        public uint BatteryTag;
        public int InformationLevel;
        public int AtRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BATTERY_INFORMATION
    {
        public uint Capabilities;
        public byte Technology;
        public byte Reserved0;
        public byte Reserved1;
        public byte Reserved2;
        public uint Chemistry;
        public uint DesignedCapacity;
        public uint FullChargedCapacity;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
        public uint CriticalBias;
        public uint CycleCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BATTERY_WAIT_STATUS
    {
        public uint BatteryTag;
        public uint Timeout;
        public uint PowerState;
        public uint LowCapacity;
        public uint HighCapacity;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BATTERY_STATUS
    {
        public uint PowerState;
        public uint Capacity;
        public int Voltage;
        public int Rate;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(in Guid ClassGuid, string? Enumerator, IntPtr hwndParent, uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr DeviceInfoSet,
        IntPtr DeviceInfoData,
        in Guid InterfaceClassGuid,
        uint MemberIndex,
        ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr DeviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData,
        byte[]? DeviceInterfaceDetailData,
        uint DeviceInterfaceDetailDataSize,
        out uint RequiredSize,
        ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDevicePropertyW(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        in DEVPROPKEY PropertyKey,
        out uint PropertyType,
        byte[]? PropertyBuffer,
        uint PropertyBufferSize,
        out uint RequiredSize,
        uint Flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        uint Property,
        out uint PropertyRegDataType,
        byte[]? PropertyBuffer,
        uint PropertyBufferSize,
        out uint RequiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref uint lpInBuffer,
        int nInBufferSize,
        out uint lpOutBuffer,
        int nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        in BATTERY_QUERY_INFORMATION lpInBuffer,
        int nInBufferSize,
        out BATTERY_INFORMATION lpOutBuffer,
        int nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        in BATTERY_WAIT_STATUS lpInBuffer,
        int nInBufferSize,
        out BATTERY_STATUS lpOutBuffer,
        int nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    private static (string DevicePath, SP_DEVINFO_DATA DevInfoData)? GetInterfaceDetail(
        IntPtr devInfoSet,
        ref SP_DEVICE_INTERFACE_DATA interfaceData)
    {
        var devInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
        SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref interfaceData, null, 0, out uint reqSize, ref devInfoData);
        if (reqSize <= 4 || reqSize > 4096)
            return null;

        var buf = new byte[reqSize];
        int cbDetail = IntPtr.Size == 8 ? 8 : 6;
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), cbDetail);

        if (!SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref interfaceData, buf, reqSize, out _, ref devInfoData))
            return null;

        string? path = Marshal.PtrToStringUni(Marshal.UnsafeAddrOfPinnedArrayElement(buf, 4))?.TrimEnd('\0');
        return string.IsNullOrWhiteSpace(path) ? null : (path, devInfoData);
    }

    private static string? TryGetStringProperty(IntPtr devInfoSet, ref SP_DEVINFO_DATA devInfoData, in DEVPROPKEY key)
    {
        SetupDiGetDevicePropertyW(devInfoSet, ref devInfoData, key, out uint propType, null, 0, out uint reqSize, 0);
        if (reqSize == 0 || reqSize > 4096)
            return null;

        var buf = new byte[reqSize];
        if (!SetupDiGetDevicePropertyW(devInfoSet, ref devInfoData, key, out propType, buf, reqSize, out _, 0))
            return null;

        if (propType != DEVPROP_TYPE_STRING)
            return null;

        return Marshal.PtrToStringUni(Marshal.UnsafeAddrOfPinnedArrayElement(buf, 0))?.TrimEnd('\0');
    }

    private static string? TryGetGuidProperty(IntPtr devInfoSet, ref SP_DEVINFO_DATA devInfoData, in DEVPROPKEY key)
    {
        var buf = new byte[16];
        if (!SetupDiGetDevicePropertyW(devInfoSet, ref devInfoData, key, out uint propType, buf, 16, out uint reqSize, 0))
            return null;

        if (propType != DEVPROP_TYPE_GUID || reqSize != 16)
            return null;

        return new Guid(buf).ToString("N");
    }

    private static string? TryGetRegistryString(IntPtr devInfoSet, ref SP_DEVINFO_DATA devInfoData, uint prop)
    {
        SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfoData, prop, out _, null, 0, out uint reqSize);
        if (reqSize == 0 || reqSize > 4096)
            return null;

        var buf = new byte[reqSize];
        if (!SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfoData, prop, out _, buf, reqSize, out _))
            return null;

        return Marshal.PtrToStringUni(Marshal.UnsafeAddrOfPinnedArrayElement(buf, 0))?.TrimEnd('\0');
    }

    #endregion
}
