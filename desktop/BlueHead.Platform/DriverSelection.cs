namespace BlueHead.Platform;

public sealed record DriverCandidate(string Inf, string Description, string Provider, uint Rank, ulong Version, long Date, bool BluetoothClass, uint Flags);
public static class DriverSelection
{
    private const uint BadDriver = 0x00000800; // DNF_BAD_DRIVER

    internal static string Digest(string path)
    {
        using var hash = System.Security.Cryptography.SHA256.Create();
        using var stream = File.OpenRead(path);
        return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
    }

    public static string ExportedInf(string installedInf, IEnumerable<string> exported)
        => MatchExport(Digest(installedInf), exported);

    internal static string MatchExport(string expected, IEnumerable<string> exported)
    {
        var files = exported.Take(65).ToArray();
        if (files.Length > 64) throw new IOException("原厂驱动包包含过多安装信息，未更换驱动。");
        var matches = files.Where(path => Digest(path) == expected).ToArray();
        if (matches.Length != 1) throw new IOException("导出的原厂驱动包无法唯一匹配原安装信息，未更换驱动。");
        return matches[0];
    }

    // Windows rank first, then the Windows date/version tie breakers. No brand preference.
    private static DriverCandidate? Best(IEnumerable<DriverCandidate> candidates)
        => candidates.Where(item => item.Rank != uint.MaxValue && (item.Flags & BadDriver) == 0
              && string.Equals(Path.GetExtension(item.Inf), ".inf", StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Rank).ThenByDescending(item => item.Date).ThenByDescending(item => item.Version)
            .FirstOrDefault();

    public static DriverCandidate? Original(IEnumerable<DriverCandidate> candidates, string currentInf)
        => Best(candidates.Where(item => item.BluetoothClass &&
              !string.Equals(Path.GetFileName(item.Inf), Path.GetFileName(currentInf), StringComparison.OrdinalIgnoreCase)));

    internal static DriverCandidate? Dedicated(IEnumerable<DriverCandidate> candidates, string stagedInf)
        => Best(candidates.Where(item => !item.BluetoothClass &&
              string.Equals(Path.GetFileName(item.Inf), stagedInf, StringComparison.OrdinalIgnoreCase)));

    // Only an empty, successfully queried store permits importing the backup.
    // false = installed without a reboot. Query errors and install failures must
    // propagate: retrying them with an older package can silently undo an update.
    internal static bool Restore(Func<bool?> bindFromStore, Action stageBackup)
    {
        var result = bindFromStore();
        if (result.HasValue) return result.Value;
        stageBackup();
        return bindFromStore() ?? throw new IOException("备份驱动与此蓝牙适配器不匹配。请先安装设备厂商提供的蓝牙驱动，再重新检测。");
    }
}
