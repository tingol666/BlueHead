using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Win32;

namespace BlueHead.Upgrade;

// Installer-only, runs as the signed-in user. Never starts the previous copy,
// reads pairing data or touches the controller. NSIS owns the extracted payload.
internal static class Program
{
    internal const int Running = 10, Unregistered = 11, Changed = 12, BadPayload = 13,
        Blocked = 14, RestoreNeeded = 15, PreviousKept = 16, PreviousExists = 17;
    private const string Uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\BlueHead2";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    private static int Main(string[] args)
    {
        if (args.Length != 2) return Unregistered;
        try
        {
            var destination = Path.GetFullPath(args[0]);
            using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var app = root.OpenSubKey(@"Software\BlueHead2");
            using var removal = root.OpenSubKey(Uninstall);
            if (!Names.Equals(destination, app?.GetValue("InstallDir") as string) ||
                !Names.Equals(destination, removal?.GetValue("InstallLocation") as string) ||
                !Names.Equals("\"" + Path.Combine(destination, "Uninstall.exe") + "\"", removal?.GetValue("UninstallString") as string))
                return Unregistered;
            using var gate = new Mutex(true, @"Local\BlueHead.Desktop." + Environment.UserName, out var first);
            if (!first) return Running;
            try
            {
                var incoming = Path.Combine(AppContext.BaseDirectory, "payload");
                return Replace(destination, incoming, args[1], Directory.Move);
            }
            finally { gate.ReleaseMutex(); }
        }
        catch (Exception) { return Blocked; }
    }

    private static string Hash(string path)
    {
        using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
    }

    private static void CheckPath(string path)
    {
        var current = new DirectoryInfo(path);
        if (current.Parent == null || current.FullName.StartsWith(@"\\", StringComparison.Ordinal) ||
            !Names.Equals(path, current.FullName) || Path.GetFileName(path).Length == 0) throw new InvalidDataException();
        for (var p = current; p != null; p = p.Parent)
            if (!p.Exists || (p.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
    }

    private static void Walk(DirectoryInfo dir, string prefix, List<string> files, List<string> directories)
    {
        foreach (var entry in dir.EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
            string relative = prefix + entry.Name;
            if (entry is DirectoryInfo child)
            {
                if (prefix.Length == 0 && relative is not ("app" or "licenses")) throw new InvalidDataException();
                directories.Add(relative);
                int before = files.Count;
                Walk(child, relative + "/", files, directories);
                if (before == files.Count) throw new InvalidDataException();
            }
            else
            {
                if (prefix.Length == 0 && relative is not ("BlueHead.exe" or "Uninstall.exe" or "manifest.sha256" or
                    "README.txt" or "THIRD_PARTY_NOTICES.txt" or "VALIDATION.md" or "LICENSE")) throw new InvalidDataException();
                files.Add(relative);
            }
        }
    }

    // Paths come from the actual tree, never from a path supplied in a manifest.
    // Reject extra files/directories and link targets even if a launcher exists.
    private sealed class Tree
    {
        public readonly List<string> Directories = new();
        public readonly Dictionary<string, string> Files = new(Names);
        public readonly Version Version;
        public Tree(string root)
        {
            CheckPath(root);
            var actual = new List<string>();
            Walk(new DirectoryInfo(root), "", actual, Directories);
            string manifest = Path.Combine(root, "manifest.sha256");
            if (new FileInfo(manifest).Length > 1024 * 1024) throw new InvalidDataException();
            var expected = new Dictionary<string, string>(Names);
            foreach (var line in File.ReadLines(manifest))
            {
                if (line.Length < 67 || line.Substring(64, 2) != "  ") throw new InvalidDataException();
                expected.Add(line.Substring(66), line.Substring(0, 64));
            }
            foreach (var name in actual)
            {
                string hash = Hash(Path.Combine(root, name));
                if (name is not ("Uninstall.exe" or "manifest.sha256"))
                {
                    if (!expected.TryGetValue(name, out var value) || value != hash) throw new InvalidDataException();
                    expected.Remove(name);
                }
                Files.Add(name, hash);
            }
            if (expected.Count != 0 || !Files.ContainsKey("Uninstall.exe") || !Files.ContainsKey("BlueHead.exe") ||
                !Files.ContainsKey("app/BlueHead.DriverHelper.exe") || !Files.ContainsKey("app/engine/BlueHead.Engine.exe"))
                throw new InvalidDataException();
            var info = FileVersionInfo.GetVersionInfo(Path.Combine(root, "app/BlueHead.exe"));
            if (info.ProductName != "BlueHead" || info.FileMajorPart != 2) throw new InvalidDataException();
            Version = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
        }

        internal bool Matches(string root)
        {
            var found = new Tree(root);
            return found.Files.Count == Files.Count && Files.All(pair =>
                found.Files.TryGetValue(pair.Key, out var value) && pair.Value == value);
        }

        internal bool Retire(string root)
        {
            try
            {
                if (!Matches(root)) return false;
                foreach (string name in Files.Keys) File.Delete(Path.Combine(root, name));
                foreach (string name in Enumerable.Reverse(Directories)) Directory.Delete(Path.Combine(root, name));
                Directory.Delete(root);
                return true;
            }
            catch (Exception) { return false; }
        }
    }

    internal static int Replace(string target, string incoming, string manifestDigest, Action<string, string> move)
    {
        Tree old, next;
        try { old = new Tree(target); }
        catch (Exception) { return Changed; }
        try
        {
            next = new Tree(incoming);
            if (!Names.Equals(next.Files["manifest.sha256"], manifestDigest) || next.Version < old.Version)
                return BadPayload;
        }
        catch (Exception) { return BadPayload; }

        // Stay on a single volume, including installs on a different drive from TEMP.
        var stage = target + ".new-" + Guid.NewGuid().ToString("N");
        var previous = target + ".BlueHead-previous";
        var written = new List<string>();
        try
        {
            if (Directory.Exists(previous) || File.Exists(previous)) return PreviousExists;
            Directory.CreateDirectory(stage);
            CheckPath(stage);
            foreach (var name in next.Directories) Directory.CreateDirectory(Path.Combine(stage, name));
            foreach (var name in next.Files.Keys)
            {
                File.Copy(Path.Combine(incoming, name), Path.Combine(stage, name));
                written.Add(name);
            }
            if (!next.Matches(stage)) return BadPayload;
            if (!old.Matches(target)) return Changed;
            move(target, previous);
            try { move(stage, target); }
            catch (Exception)
            {
                try { move(previous, target); }
                catch (Exception) { return RestoreNeeded; }
                return Blocked;
            }
            written.Clear();
            return old.Retire(previous) ? 0 : PreviousKept;
        }
        catch (Exception) { return Blocked; }
        finally
        {
            // Remove only the files that this invocation successfully copied.
            if (Directory.Exists(stage))
            {
                try
                {
                    CheckPath(stage);
                    foreach (string name in written) File.Delete(Path.Combine(stage, name));
                    foreach (string name in Enumerable.Reverse(next.Directories))
                        if (Directory.Exists(Path.Combine(stage, name))) Directory.Delete(Path.Combine(stage, name));
                    Directory.Delete(stage);
                }
                catch (Exception) { /* Leave a blocked stage for manual inspection. */ }
            }
        }
    }
}
