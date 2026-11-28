using System.IO;
using System.Windows;

namespace BlueHead.Desktop;

public partial class MainWindow
{
    private WindowsMediaSessions? windowsMedia;
    private string mediaOwnerKey = "";

    internal void InitializeWindowsMedia() =>
        windowsMedia ??= new(Dispatcher, (card, session, action) =>
        {
            if (SystemMediaFor(card)?.Session == session)
                _ = Send(new { command = "device_action", key = card.Key, action, control_session = session });
        });

    private SystemMediaItem? SystemMediaFor(DeviceCard card)
    {
        if (!running || closing || stopping || !preferences.WindowsMediaKeys || settings.mode == "native" || VoiceBusy ||
            !devices.TryGetValue(card.Key, out var connected) || connected != card) return null;
        if (settings.media_mode == "single" && mediaOwnerKey != card.Key &&
            (mediaOwnerKey.Length > 0 || devices.Count != 1)) return null;
        return card.WindowsMediaItem();
    }

    private void RefreshWindowsMedia()
    {
        if (windowsMedia == null) return;
        var wanted = new Dictionary<DeviceCard, SystemMediaItem>();
        foreach (var card in devices.Values)
            if (SystemMediaFor(card) is { } item) wanted.Add(card, item);
        windowsMedia.Update(wanted);
    }

    private void WindowsMediaKeysChanged(object sender, RoutedEventArgs e)
    {
        if (applying || closing || WindowsMediaKeysToggle == null) return;
        preferences.WindowsMediaKeys = WindowsMediaKeysToggle.IsChecked == true;
        RefreshWindowsMedia();
        try { WriteDesktopPreferences(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { SettingsHint.Text = "媒体键设置已生效，但未能保存。"; }
    }
}
