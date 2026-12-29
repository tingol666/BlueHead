using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlueHead.Platform;

public record DriverDevice(string InstanceId, string Name, string Service, string Inf, string HardwareIds, bool Healthy, bool HasBackup)
{
    public bool RebootRequired { get; init; }
    public bool? SystemRadioReady { get; init; }
    public string PhysicalInstanceId { get; init; } = "";
    public string LocationPaths { get; init; } = "";
    public string RecoveryStage { get; init; } = "";
    public string AdapterId => FrameworkCompat.HashPrefix((PhysicalInstanceId.Length > 0 ? PhysicalInstanceId : InstanceId).ToUpperInvariant()).ToLowerInvariant();
    public override string ToString() => DisplayName;
    public string PortHint
    {
        get
        {
            var matches = Regex.Matches(LocationPaths.Split('\0')[0], @"USB\((\d+)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            return matches.Count > 0 ? "USB " + string.Join(" / ", matches.Cast<Match>().Select(match => match.Groups[1].Value)) : "设备 " + AdapterId.Substring(0, 6);
        }
    }
    public string DeviceLabel => Name + " · " + PortHint;
    public string DisplayName => $"{DeviceLabel} · {(RebootRequired ? "驱动尚未生效" : string.Equals(Service, "WinUSB", StringComparison.OrdinalIgnoreCase) ? "专用接收" : "系统蓝牙")}";
}
public sealed class DriverRecord
{
    public int Schema { get; set; } = 1;
    public string InstanceId { get; set; } = "";
    public string OriginalInf { get; set; } = "";
    public string OriginalDescription { get; set; } = "";
    public string OriginalProvider { get; set; } = "";
    public string BackupInf { get; set; } = "";
    public string? BackupInfSha256 { get; set; }
    public string Stage { get; set; } = "backed_up";
    public string? Error { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public bool RebootRequired { get; set; }
    public bool SystemRadioReady { get; set; }
    public string? FirmwarePreparation { get; set; }
    public string PhysicalInstanceId { get; set; } = "";
    public string OriginalAddress { get; set; } = "";
    public string DedicatedAddress { get; set; } = "";
    public List<string> SuspendedAudioDevices { get; set; } = [];
    public bool AudioGatewayWasRunning { get; set; }
    public string? AudioRestoreWarning { get; set; }
    public string? ReleaseDiagnostic { get; set; }
}
public static partial class Drivers
{
    public static IReadOnlyList<DriverDevice> MatchTransport(string transport, IEnumerable<DriverDevice> devices)
    {
        var identity = Regex.Match(transport, @"^usb-id:([0-9a-f]{24})(?:\+sco=0)?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (identity.Success) return devices.Where(device => device.AdapterId == identity.Groups[1].Value).ToArray();
        var match = Regex.Match(transport, @"^usb:([0-9a-f]{4}):([0-9a-f]{4})#\d+(?:\+sco=0)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (!match.Success) return Array.Empty<DriverDevice>();
        var prefix = $@"USB\VID_{match.Groups[1].Value}&PID_{match.Groups[2].Value}";
        return devices.Where(device => device.InstanceId.StartsWith(prefix + @"\", StringComparison.OrdinalIgnoreCase)
            || device.InstanceId.StartsWith(prefix + "&MI_", StringComparison.OrdinalIgnoreCase)).ToArray();
    }
    public static bool RequiresRestart(string transport, IEnumerable<DriverDevice> devices)
    {
        var matching = MatchTransport(transport, devices);
        return matching.Count == 1 && matching[0].RebootRequired;
    }
    public static bool SystemRadioAvailable() => BluetoothRadio.AnyReady();
    public static bool LegacyMatches(string transport, int vid, int pid)
    {
        var prefix = $"usb:{vid:x4}:{pid:x4}#";
        return transport.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(transport, @"^usb:[0-9a-fA-F]{4}:[0-9a-fA-F]{4}#\d{1,2}(?:\+sco=0)?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
    public static string? SelectTransport(string saved, IEnumerable<(string Transport, int Vid, int Pid)> choices)
    {
        var values = choices.ToArray();
        var exact = values.Where(item => item.Transport == saved).ToArray();
        if (exact.Length == 1) return exact[0].Transport;
        if (saved.StartsWith("usb-id:", StringComparison.Ordinal)) return null;
        var legacy = values.Where(item => LegacyMatches(saved, item.Vid, item.Pid)).ToArray();
        if (legacy.Length == 1) return legacy[0].Transport;
        return string.IsNullOrEmpty(saved) && values.Length == 1 ? values[0].Transport : null;
    }
    public static string Store => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "BlueHead", "Drivers");
    private static readonly Regex instancePattern = new(@"^USB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4}(?:&MI_[0-9A-F]{2})?\\[^\r\n]{1,200}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static Regex InstancePattern() => instancePattern;
    public static string RecordDirectory(string instanceId) => Path.Combine(Store, FrameworkCompat.HashPrefix(instanceId.ToUpperInvariant()));
    public static DriverRecord? ReadRecord(string instanceId)
    {
        try
        {
            var folder = RecordDirectory(instanceId);
            var info = new DirectoryInfo(folder);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            var owner = info.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
            if (owner?.Value != "S-1-5-32-544" && owner?.Value != "S-1-5-18") return null;
            var record = JsonSerializer.Deserialize<DriverRecord>(File.ReadAllText(Path.Combine(folder, "recovery.json")));
            if (record == null || !string.Equals(record.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(record.BackupInf) || Path.IsPathRooted(record.BackupInf)) return null;
            var backup = Path.GetFullPath(Path.Combine(folder, record.BackupInf));
            return backup.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? record : null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
    public static List<DriverDevice> Enumerate()
    {
        var result = new List<DriverDevice>();
        var set = DeviceNative.SetupDiGetClassDevs(IntPtr.Zero, "USB", IntPtr.Zero, DeviceNative.Present | DeviceNative.AllClasses);
        if (set == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            for (uint i = 0; ; i++)
            {
                var device = DeviceNative.NewDevice();
                if (!DeviceNative.SetupDiEnumDeviceInfo(set, i, ref device)) break;
                var instance = DeviceNative.InstanceId(set, ref device);
                var service = DeviceNative.Property(set, ref device, 4);
                var compatible = DeviceNative.Property(set, ref device, 2);
                var hardware = DeviceNative.Property(set, ref device, 1);
                // USB Bluetooth HCI interfaces only. Never infer eligibility from a friendly name.
                if (!InstancePattern().IsMatch(instance) || !compatible.Contains("Class_E0&SubClass_01&Prot_01", StringComparison.OrdinalIgnoreCase)) continue;
                var name = DeviceNative.Property(set, ref device, 12);
                if (name.Length == 0) name = DeviceNative.Property(set, ref device, 0);
                var queried = DeviceNative.CM_Get_DevNode_Status(out var status, out var problem, device.Instance, 0) == 0;
                var restart = queried && (status & 0x100) != 0; // DN_NEED_RESTART
                var record = ReadRecord(instance);
                // Operation history is diagnostic only. It cannot manufacture a
                // new reboot requirement after the device has recovered itself.
                var healthy = queried && problem == 0 && (status & 8) != 0 && !restart;
                bool? radioReady = service.Equals("WinUSB", StringComparison.OrdinalIgnoreCase) ? null : queried && problem == 0 && (status & 8) != 0 && BluetoothRadio.IsReady(instance);
                var backupAvailable = record != null && File.Exists(Path.Combine(RecordDirectory(instance), record.BackupInf));
                result.Add(new(instance, name, service, DeviceNative.DriverInf(set, ref device), hardware.Replace('\0', ';'), healthy, backupAvailable) { RebootRequired = restart, SystemRadioReady = radioReady, PhysicalInstanceId = DeviceNative.PhysicalInstance(device.Instance), LocationPaths = DeviceNative.Property(set, ref device, 35), RecoveryStage = record?.Stage ?? "" });
            }
            return result;
        }
        finally { DeviceNative.SetupDiDestroyDeviceInfoList(set); }
    }
    private static void SecureDirectory(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (parent != null && Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("恢复目录不能位于目录链接中。");
        if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("恢复目录不能是目录链接。");
        Directory.CreateDirectory(path);
        var rules = new DirectorySecurity();
        rules.SetAccessRuleProtection(true, false);
        var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
            rules.AddAccessRule(new(new SecurityIdentifier(sid, null), FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        rules.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, inheritance, PropagationFlags.None, AccessControlType.Allow));
        rules.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        new DirectoryInfo(path).SetAccessControl(rules);
    }
    private static void Save(DriverRecord record)
    {
        record.UpdatedUtc = DateTime.UtcNow;
        var path = Path.Combine(RecordDirectory(record.InstanceId), "recovery.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }));
        FrameworkCompat.ReplaceFile(path + ".tmp", path);
        if (record.OriginalAddress.Length == 12 && record.DedicatedAddress.Length == 12)
        {
            var identityRoot = Path.Combine(Store, "Identities"); SecureDirectory(identityRoot);
            var instance = record.PhysicalInstanceId.Length > 0 ? record.PhysicalInstanceId : record.InstanceId;
            var identity = Path.Combine(identityRoot, FrameworkCompat.HashPrefix(instance.ToUpperInvariant()) + ".json");
            var text = JsonSerializer.Serialize(new { InstanceId = instance, record.OriginalAddress, record.DedicatedAddress });
            if (!File.Exists(identity) || File.ReadAllText(identity) != text)
            {
                File.WriteAllText(identity + ".tmp", text);
                FrameworkCompat.ReplaceFile(identity + ".tmp", identity);
            }
        }
    }
    private static void EnsureAddressProfile(DriverRecord record, string? original, string physical)
    {
        record.PhysicalInstanceId = physical;
        if (record.OriginalAddress.Length == 0 && original != null && Regex.IsMatch(original, "^[0-9A-Fa-f]{12}$"))
            record.OriginalAddress = original.ToUpperInvariant();
        if (record.OriginalAddress.Length == 12 && record.DedicatedAddress.Length == 0)
        {
            var bytes = new byte[6];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            bytes[0] = 0x02; // locally administered, unicast; never impersonate a vendor OUI
            record.DedicatedAddress = BitConverter.ToString(bytes).Replace("-", "");
        }
    }
    private static (IntPtr Set, DeviceNative.DeviceInfo Device) Open(string instanceId)
    {
        if (!InstancePattern().IsMatch(instanceId)) throw new ArgumentException("无效 USB 设备实例。");
        var eligible = Enumerate().SingleOrDefault(item => item.InstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("所选设备已断开或不是蓝牙 HCI 适配器。");
        var set = DeviceNative.SetupDiGetClassDevs(IntPtr.Zero, "USB", IntPtr.Zero, DeviceNative.Present | DeviceNative.AllClasses);
        if (set == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        for (uint i = 0; ; i++)
        {
            var device = DeviceNative.NewDevice();
            if (!DeviceNative.SetupDiEnumDeviceInfo(set, i, ref device)) break;
            if (DeviceNative.InstanceId(set, ref device).Equals(eligible.InstanceId, StringComparison.OrdinalIgnoreCase)) return (set, device);
        }
        DeviceNative.SetupDiDestroyDeviceInfoList(set);
        throw new IOException("所选适配器已断开。");
    }
    private static async Task RunPnPAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.AddArgument(argument);
        using var process = Process.Start(start) ?? throw new IOException("无法启动驱动管理工具。");
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90)); }
        catch (TimeoutException)
        {
            if (!process.HasExited) process.Kill();
            throw new IOException("原厂驱动备份超时，未切换驱动。请稍后重试。");
        }
        await Task.WhenAll(stdout, stderr);
        if (process.ExitCode != 0 && process.ExitCode != 3010) throw new IOException($"驱动备份失败，Windows 返回 {process.ExitCode}。");
    }
    public static Task<DriverRecord> InstallAsync(string instanceId) => Task.Run(() =>
    {
        RequireAdministrator();
        RequireReceiverStopped(instanceId);
        using (var lease = new DriverOperationLease())
        {
            RequireReceiverStopped(instanceId);
            var record = BackupCore(instanceId);
            if (Enumerate().Single(item => item.InstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase)).Service.Equals("WinUSB", StringComparison.OrdinalIgnoreCase))
            {
                using var audio = QuiesceDriverAudio(record);
                WaitForDriverReady(record, true);
                record.Stage = record.RebootRequired ? "winusb_restart_required" : "winusb_ready"; record.Error = null; Save(record); return record;
            }
            record.Stage = "preparing_winusb"; record.Error = null; Save(record);
            try
            {
                var package = Path.Combine(RecordDirectory(instanceId), "winusb"); SecureDirectory(package);
                LibWdi.Prepare(instanceId, package);
                record.Stage = "binding_winusb"; Save(record);
                BindDedicatedAndConfirm(record, Path.Combine(package, "bluehead.inf"));
                record.Stage = record.RebootRequired ? "winusb_restart_required" : "winusb_ready"; Save(record); return record;
            }
            catch (Exception error)
            {
                record.Stage = "failed"; record.Error = error.Message; Save(record);
                try { RestoreCore(record); } catch (Exception rollback) { record.Stage = "recovery_required"; record.Error += "；恢复失败：" + rollback.Message; Save(record); }
                throw;
            }
        }
    });
    private static DriverRecord RestoreCore(DriverRecord record, bool prepareFirmware = true)
    {
        using var audio = QuiesceDriverAudio(record);
        var current = Enumerate().SingleOrDefault(item => item.InstanceId.Equals(record.InstanceId, StringComparison.OrdinalIgnoreCase));
        bool dedicated = current?.Service.Equals("WinUSB", StringComparison.OrdinalIgnoreCase) == true;
        if (dedicated && (prepareFirmware || record.OriginalAddress.Length == 12)) PrepareControllerRestore(record);
        record.Stage = "restoring"; record.Error = null; Save(record);
        // An already-bound Windows driver needs observation/restart, not a new
        // install (which can create another pending driver transaction).
        if (dedicated) record.RebootRequired = BindOriginal(record);
        record.SystemRadioReady = false;
        WaitForDriverReady(record, false);
        record.Error = record.RebootRequired ? "驱动恢复完成，请重启电脑。" : null;
        record.Stage = record.RebootRequired ? "restored_restart_required" : "restored"; Save(record); return record;
    }
    public static Task<DriverRecord> RestoreAsync(string instanceId) => Task.Run(() =>
    {
        RequireAdministrator();
        RequireReceiverStopped(instanceId);
        using (var lease = new DriverOperationLease())
        {
            RequireReceiverStopped(instanceId);
            var record = ReadRecord(instanceId) ?? BackupCore(instanceId);
            try { return RestoreCore(record); }
            catch (Exception error) { record.Stage = "recovery_required"; record.Error = error.Message; Save(record); throw; }
        }
    });
    private static void RequireAdministrator()
    {
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) throw new UnauthorizedAccessException("更换或恢复驱动需要 Windows 管理员授权。");
    }
    public static bool DesktopRunning()
    {
        try { if (Mutex.TryOpenExisting("Local\\BlueHead.Desktop." + Environment.UserName, out var mutex)) { mutex?.Dispose(); return true; } }
        catch (UnauthorizedAccessException) { return true; }
        return false;
    }
    private static void RequireReceiverStopped(string instanceId)
    {
        var adapter = Enumerate().SingleOrDefault(device => device.InstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase));
        if (adapter != null)
            foreach (var scope in new[] { "Local", "Global" })
                try
                {
                    if (Mutex.TryOpenExisting(scope + "\\BlueHead-Controller-" + adapter.AdapterId, out var controller))
                    { controller?.Dispose(); throw new IOException("这个蓝牙适配器仍在接收，请先停止接收。"); }
                }
                catch (UnauthorizedAccessException) { throw new IOException("这个蓝牙适配器可能正在被另一个接收器使用。"); }
        var match = Regex.Match(instanceId, @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
        if (!match.Success) throw new IOException("无效适配器身份。");
        for (var i = 0; i < 16; i++)
        {
            var transport = $"usb:{match.Groups[1].Value}:{match.Groups[2].Value}#{i}".ToLowerInvariant();
            var hash = FrameworkCompat.HashPrefix(transport).ToLowerInvariant();
            foreach (var scope in new[] { "Local", "Global" }) try
            {
                if (Mutex.TryOpenExisting(scope + "\\BlueHead-HCI-" + hash, out var mutex))
                { mutex?.Dispose(); throw new IOException("蓝牙接收器仍在使用这个适配器。请先停止接收，再重试。"); }
            }
            catch (UnauthorizedAccessException) { throw new IOException("适配器可能正在被另一个接收器使用，请先关闭接收器。"); }
        }
    }
}
