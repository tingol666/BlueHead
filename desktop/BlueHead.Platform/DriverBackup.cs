using System.Text.RegularExpressions;

namespace BlueHead.Platform;

internal static class DriverBackup
{
    private static string? ExistingFile(string folder, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) return null;
        var path = folder;
        foreach (var part in relative.Split('\\', '/'))
        {
            if (part.Length == 0 || part.TrimEnd(' ', '.').Length != part.Length || part.IndexOf(':') >= 0) return null;
            path = Path.Combine(path, part);
            if (!File.Exists(path) && !Directory.Exists(path)) return null;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
        }
        return File.Exists(path) ? path : null;
    }

    // Older records predate the digest. The directory is restricted to
    // administrators; class, signing policy and hardware match are checked again
    // by SetupAPI before any exported package can be used.
    internal static string? VerifiedExport(string folder, DriverRecord record)
    {
        var path = ExistingFile(folder, record.BackupInf);
        if (path == null || !string.Equals(Path.GetExtension(path), ".inf", StringComparison.OrdinalIgnoreCase)) return null;
        return record.BackupInfSha256 == null || record.BackupInfSha256.Equals(
            DriverSelection.Digest(path), StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    internal static void ConfirmActive(string path, DriverRecord record)
    {
        if (record.BackupInfSha256 == null || !File.Exists(path) || DriverSelection.Digest(path) != record.BackupInfSha256)
            throw new IOException("Windows 已更改此蓝牙驱动。请点击“重新检测”后重试，原备份已保留。");
    }

    // Write to a fresh directory. Neither an interrupted export nor a recycled
    // oemNN.inf name may overwrite the last working backup or its recovery record.
    internal static void Capture(string folder, DriverRecord record, string installedInf,
        Action<string> createDirectory, Action<string, string> export)
    {
        var name = Path.GetFileName(installedInf);
        var digest = DriverSelection.Digest(installedInf);
        var oem = Regex.IsMatch(name, @"^oem[0-9]+\.inf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        string saved;
        var previous = ExistingFile(folder, record.BackupInf);
        if (oem && previous != null && Path.GetExtension(previous).Equals(".inf", StringComparison.OrdinalIgnoreCase)
            && DriverSelection.Digest(previous) == digest)
            saved = previous;
        else if (!oem && previous != null && Path.GetFileName(previous) == "inbox-reference.txt"
            && new FileInfo(previous).Length <= 1024 && string.Equals(File.ReadAllText(previous), name, StringComparison.OrdinalIgnoreCase))
            saved = previous;
        else
        {
            var target = Path.Combine(folder, "original-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            if (Directory.Exists(target)) throw new IOException("驱动备份目录已存在，请重试。");
            createDirectory(target);
            if (oem)
            {
                export(name, target);
                saved = DriverSelection.MatchExport(digest, Directory.EnumerateFiles(target, "*.inf", SearchOption.AllDirectories));
            }
            else
            {
                // Windows supplies inbox packages. This is a reference, never
                // a path to install without a matching live Bluetooth node.
                saved = Path.Combine(target, "inbox-reference.txt");
                File.WriteAllText(saved, name);
            }
        }
        if (DriverSelection.Digest(installedInf) != digest)
            throw new IOException("Windows 正在更新此蓝牙驱动。请等更新完成后再试，原备份已保留。");
        var relative = FrameworkCompat.RelativePath(folder, saved);
        record.OriginalInf = name;
        record.BackupInf = relative;
        record.BackupInfSha256 = digest;
    }
}

public static partial class Drivers
{
    private static string PublishedInf(string path)
    {
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name) || !string.Equals(Path.GetExtension(name), ".inf", StringComparison.OrdinalIgnoreCase)
            || name.IndexOf(':') >= 0)
            throw new IOException("无法确认 Windows 当前使用的蓝牙驱动，未切换驱动。请重新检测。");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", name);
    }

    public static Task<DriverRecord> BackupAsync(string instanceId) => Task.Run(() =>
    {
        RequireAdministrator();
        using var lease = new DriverOperationLease();
        return BackupCore(instanceId);
    });

    // Called only by a worker holding the driver operation lease.
    private static DriverRecord BackupCore(string instanceId, DriverRecord? record = null)
    {
        var device = Enumerate().Single(item => item.InstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase));
        SecureDirectory(Path.GetDirectoryName(Store)!);
        SecureDirectory(Store);
        var folder = RecordDirectory(instanceId);
        SecureDirectory(folder);
        record ??= ReadRecord(instanceId) ?? new DriverRecord { InstanceId = instanceId };
        var dedicated = device.Service.Equals("WinUSB", StringComparison.OrdinalIgnoreCase);
        var original = dedicated ? DriverSelection.Original(CompatibleDrivers(instanceId), device.Inf) : null;
        if (dedicated && original == null)
        {
            if (DriverBackup.VerifiedExport(folder, record) is not string backup || !DeviceNative.IsBluetoothInf(backup))
                throw new IOException("未找到匹配的蓝牙驱动或可用备份。请先安装设备厂商提供的蓝牙驱动，再重新检测。");
        }
        else
        {
            // On Windows -> WinUSB capture what is actually bound, even if the
            // user chose a different driver since the previous switch.
            var path = PublishedInf(original?.Inf ?? device.Inf);
            if (!File.Exists(path) || !DeviceNative.IsBluetoothInf(path))
                throw new IOException("无法确认 Windows 当前使用的蓝牙驱动，未切换驱动。请重新检测。");
            DriverBackup.Capture(folder, record, path, SecureDirectory,
                (inf, target) => RunPnPAsync("/export-driver", inf, target).GetAwaiter().GetResult());
            record.OriginalDescription = original?.Description ?? device.Name;
            record.OriginalProvider = original?.Provider ?? "";
        }
        EnsureAddressProfile(record, BluetoothRadio.Address(instanceId), device.PhysicalInstanceId);
        Save(record);
        return record;
    }
}
