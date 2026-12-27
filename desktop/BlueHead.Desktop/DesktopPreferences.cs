using System.IO;
using System.Text.Json;
using System.Windows;
using BlueHead.Platform;
using Microsoft.Win32;

namespace BlueHead.Desktop;

// Desktop preferences are independent of the Bluetooth engine. Editing an
// unrelated setting must never add, overwrite or remove a Run entry.
public partial class MainWindow
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static string StartupCommand => FrameworkCompat.QuoteArgument(FrameworkCompat.ProcessPath) + " --tray";
    private bool ManageStartup => !offline && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BLUEHEAD_SOURCE_ROOT"));
    internal static bool OwnsStartup(object? command) =>
        command is string text && string.Equals(text.Trim(), StartupCommand, StringComparison.OrdinalIgnoreCase);

    private void ReadAutoStart()
    {
        if (!ManageStartup) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            preferences.AutoStart = OwnsStartup(key?.GetValue("BlueHead"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            AutoStartToggle.IsEnabled = false;
            AutoStartToggle.ToolTip = "Windows 暂时无法读取开机启动设置。";
        }
    }

    private void DesktopSettingChanged(object sender, RoutedEventArgs e)
    {
        if (applying || closing) return;
        if (ReferenceEquals(sender, AutoStartToggle))
        {
            bool wanted = AutoStartToggle.IsChecked == true;
            try
            {
                if (ManageStartup)
                {
                    using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                    if (wanted) key.SetValue("BlueHead", StartupCommand);
                    else if (OwnsStartup(key.GetValue("BlueHead"))) key.DeleteValue("BlueHead", false);
                }
                preferences.AutoStart = wanted;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                applying = true;
                try { AutoStartToggle.IsChecked = preferences.AutoStart; }
                finally { applying = false; }
                SettingsHint.Text = "无法更新 Windows 开机启动设置，原选项已保留。";
                return;
            }
        }
        preferences.Tray = TrayToggle.IsChecked == true;
        try { WriteDesktopPreferences(); SettingsHint.Text = "已自动保存。"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { SettingsHint.Text = "本次设置已生效，但未能保存到本机。请检查文件夹是否可写。"; }
    }

    private void WriteDesktopPreferences()
    {
        if (!offline) StoreDesktopPreferences(dataDirectory, preferences);
    }

    internal static void StoreDesktopPreferences(string directory, UiSettings settings)
    {
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, "desktop." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings));
            FrameworkCompat.ReplaceFile(temporary, Path.Combine(directory, "desktop.json"));
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
