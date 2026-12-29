using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace BlueHead.Platform;

public static partial class Drivers
{
    // SetupAPI's native driver node is valid only for this device information set.
    // Keep the matching node, not just its INF name: one INF can have several matches.
    private sealed record DriverNode(DriverCandidate Candidate, DeviceNative.DriverInfo Native);

    private static T WithDrivers<T>(string instanceId,
        Func<IntPtr, DeviceNative.DeviceInfo, List<DriverNode>, T> action)
    {
        var (set, device) = Open(instanceId);
        try
        {
            if (!DeviceNative.SetupDiBuildDriverInfoList(set, ref device, DeviceNative.CompatibleDriver))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var nodes = new List<DriverNode>();
            for (uint i = 0; ; i++)
            {
                var driver = DeviceNative.NewDriver();
                if (!DeviceNative.SetupDiEnumDriverInfo(set, ref device, DeviceNative.CompatibleDriver, i, ref driver))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == 259) break; // ERROR_NO_MORE_ITEMS
                    throw new Win32Exception(error, "无法完整读取此适配器的兼容驱动，请重新检测。");
                }
                var inf = DeviceNative.DetailInf(set, ref device, ref driver);
                var parameters = new DeviceNative.DriverInstallParameters { Size = (uint)Marshal.SizeOf<DeviceNative.DriverInstallParameters>() };
                if (!DeviceNative.SetupDiGetDriverInstallParams(set, ref device, ref driver, ref parameters))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "无法比较驱动的匹配程度，请重新检测。");
                var date = ((long)driver.Date.dwHighDateTime << 32) | (uint)driver.Date.dwLowDateTime;
                nodes.Add(new(new(inf, driver.Description, driver.Provider, parameters.Rank, driver.Version, date,
                    DeviceNative.IsBluetoothInf(inf), parameters.Flags), driver));
            }
            return action(set, device, nodes);
        }
        finally
        {
            DeviceNative.SetupDiDestroyDriverInfoList(set, ref device, DeviceNative.CompatibleDriver);
            DeviceNative.SetupDiDestroyDeviceInfoList(set);
        }
    }

    public static List<DriverCandidate> CompatibleDrivers(string instanceId) =>
        WithDrivers(instanceId, (_, _, nodes) => nodes.Select(node => node.Candidate).ToList());

    private static string StagePackage(string infPath)
    {
        var destination = new StringBuilder(1024);
        if (!DeviceNative.SetupCopyOEMInf(infPath, Path.GetDirectoryName(infPath), 1, 0,
                destination, destination.Capacity, out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法将驱动包加入 Windows 驱动仓库。");
        return Path.GetFileName(destination.Length > 0 ? destination.ToString() : infPath);
    }

    private static bool InstallNode(IntPtr set, DeviceNative.DeviceInfo device, DriverNode node)
    {
        var driver = node.Native;
        if (!DeviceNative.DiInstallDevice(IntPtr.Zero, set, ref device, ref driver, 0, out var reboot))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows 未能绑定所选驱动。");
        return reboot;
    }

    private static bool BindDedicated(DriverRecord record, string infPath)
    {
        var wanted = StagePackage(infPath);
        return WithDrivers(record.InstanceId, (set, device, nodes) =>
        {
            // The currently bound package need not be offered again by SetupAPI.
            // Confirm it by its content, including when Windows renumbered it.
            DriverBackup.ConfirmActive(PublishedInf(DeviceNative.DriverInf(set, ref device)), record);
            var match = DriverSelection.Dedicated(nodes.Select(node => node.Candidate), wanted);
            if (match == null) throw new IOException("专用驱动不在此适配器的兼容驱动列表中，已停止操作。");
            return InstallNode(set, device, nodes.First(node => ReferenceEquals(node.Candidate, match)));
        });
    }

    private static bool? BindOriginalFromStore(string instanceId) =>
        WithDrivers<bool?>(instanceId, (set, device, nodes) =>
        {
            // Avoid a second install if PnP has already returned the radio to Windows.
            var service = DeviceNative.Property(set, ref device, 4);
            if (service.Length == 0) throw new IOException("无法确认当前蓝牙驱动，请重新检测。");
            if (!service.Equals("WinUSB", StringComparison.OrdinalIgnoreCase)) return false;
            var current = DeviceNative.DriverInf(set, ref device);
            var best = DriverSelection.Original(nodes.Select(node => node.Candidate), current);
            if (best == null) return null;
            return InstallNode(set, device, nodes.First(node => ReferenceEquals(node.Candidate, best)));
        });

    private static bool BindOriginal(DriverRecord record) =>
        DriverSelection.Restore(() => BindOriginalFromStore(record.InstanceId), () =>
        {
            // Published oemNN.inf names are recycled. Never use OriginalInf as a path.
            var backup = DriverBackup.VerifiedExport(RecordDirectory(record.InstanceId), record);
            if (backup == null || !DeviceNative.IsBluetoothInf(backup))
                throw new IOException("Windows 中没有匹配的蓝牙驱动，原厂备份也不可用。请安装设备厂商提供的蓝牙驱动，再重新检测。");
            StagePackage(backup);
        });
}
