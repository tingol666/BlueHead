using System.Diagnostics;
using System.Windows.Threading;
using Windows.Media;
using Windows.Media.Playback;

namespace BlueHead.Desktop;

[Flags]
internal enum MediaButtons { None = 0, Play = 1, Pause = 2, Previous = 4, Next = 8, Stop = 16 }

internal sealed record SystemMediaItem(string Session, string Title, string Artist, string Album,
    string Status, MediaButtons Buttons, long? Duration, long? Position);

// Each remotely controllable source owns its own SMTC, including its callback.
// MediaPlayer has no Source and never plays audio. Windows arbitrates keyboard
// focus among these sessions and other applications.
internal sealed class WindowsMediaSessions(Dispatcher dispatcher, Action<DeviceCard, string, string> send)
{
    private readonly Dictionary<DeviceCard, Entry> entries = [];
    private readonly Dictionary<DeviceCard, long> retryAfter = [];

    public void Update(IReadOnlyDictionary<DeviceCard, SystemMediaItem> wanted)
    {
        foreach (var card in entries.Keys.Where(card =>
            !wanted.TryGetValue(card, out var item) || item.Session != entries[card].Session).ToArray())
            Remove(card);
        foreach (var card in retryAfter.Keys.Where(card => !wanted.ContainsKey(card)).ToArray()) retryAfter.Remove(card);

        foreach (var pair in wanted)
        {
            var card = pair.Key;
            if (retryAfter.TryGetValue(card, out var retry) && Stopwatch.GetTimestamp() < retry) continue;
            try
            {
                if (!entries.TryGetValue(card, out var entry))
                {
                    entry = new Entry(pair.Value.Session);
                    entries.Add(card, entry);
                    entry.Open(button => QueueButton(card, entry, button));
                }
                entry.Apply(pair.Value);
                retryAfter.Remove(card);
            }
            catch (Exception error) when (WindowsMediaFailure(error))
            {
                Remove(card);
                retryAfter[card] = Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency;
            }
        }
    }

    private void QueueButton(DeviceCard card, Entry entry, MediaButtons button)
    {
        if (button == MediaButtons.None || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(new Action(() =>
        {
            if (!entries.TryGetValue(card, out var current) || current != entry ||
                entry.Published is not { } item || (item.Buttons & button) == 0) return;
            send(card, item.Session, button.ToString().ToLowerInvariant());
        }));
    }

    private void Remove(DeviceCard card)
    {
        if (!entries.TryGetValue(card, out var entry)) return;
        entries.Remove(card); // Invalidate queued input before touching the OS.
        entry.Close();
    }

    private static bool WindowsMediaFailure(Exception error) => error is
        System.Runtime.InteropServices.ExternalException or System.Runtime.InteropServices.InvalidComObjectException or
        TypeLoadException or TypeInitializationException or
        MissingMemberException or NotSupportedException or InvalidOperationException or UnauthorizedAccessException or
        System.IO.IOException or ArgumentException;

    private sealed class Entry(string session)
    {
        public string Session { get; } = session;
        public SystemMediaItem? Published { get; private set; }
        private MediaPlayer? player;
        private SystemMediaTransportControls? controls;
        private Action<MediaButtons>? buttonPressed;

        public void Open(Action<MediaButtons> notify)
        {
            player = new MediaPlayer();
            player.CommandManager.IsEnabled = false;
            controls = player.SystemMediaTransportControls;
            controls.IsEnabled = false;
            buttonPressed = notify;
            controls.ButtonPressed += OnButton;
        }

        private void OnButton(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
            => buttonPressed?.Invoke(args.Button switch {
                SystemMediaTransportControlsButton.Play => MediaButtons.Play,
                SystemMediaTransportControlsButton.Pause => MediaButtons.Pause,
                SystemMediaTransportControlsButton.Previous => MediaButtons.Previous,
                SystemMediaTransportControlsButton.Next => MediaButtons.Next,
                SystemMediaTransportControlsButton.Stop => MediaButtons.Stop, _ => MediaButtons.None });

        public void Apply(SystemMediaItem item)
        {
            var previous = Published;
            if (previous == item) return;
            var smtc = controls!;
            // Windows distributes timeline and text updates independently.
            // Clear the old position before announcing a track with no clock.
            if (previous?.Duration != item.Duration || previous?.Position != item.Position)
            {
                var timeline = new SystemMediaTransportControlsTimelineProperties();
                if (item.Duration is long duration && item.Position is long position)
                {
                    timeline.EndTime = TimeSpan.FromMilliseconds(duration);
                    timeline.Position = TimeSpan.FromMilliseconds(position);
                }
                smtc.UpdateTimelineProperties(timeline);
            }
            if (previous?.Buttons != item.Buttons)
            {
                smtc.IsPlayEnabled = (item.Buttons & MediaButtons.Play) != 0;
                smtc.IsPauseEnabled = (item.Buttons & MediaButtons.Pause) != 0;
                smtc.IsNextEnabled = (item.Buttons & MediaButtons.Next) != 0;
                smtc.IsPreviousEnabled = (item.Buttons & MediaButtons.Previous) != 0;
                smtc.IsStopEnabled = (item.Buttons & MediaButtons.Stop) != 0;
            }
            if (previous?.Status != item.Status)
                smtc.PlaybackStatus = item.Status switch {
                    "playing" or "forward_seek" or "reverse_seek" => MediaPlaybackStatus.Playing,
                    "paused" => MediaPlaybackStatus.Paused, "stopped" => MediaPlaybackStatus.Stopped,
                    _ => MediaPlaybackStatus.Changing };
            if (previous == null || previous.Title != item.Title || previous.Artist != item.Artist || previous.Album != item.Album)
            {
                var display = smtc.DisplayUpdater;
                display.Type = MediaPlaybackType.Music;
                display.MusicProperties.Title = item.Title;
                display.MusicProperties.Artist = item.Artist;
                display.MusicProperties.AlbumTitle = item.Album;
                display.Update();
            }
            if (previous == null) smtc.IsEnabled = true;
            Published = item;
        }

        public void Close()
        {
            buttonPressed = null;
            try
            {
                if (controls != null)
                {
                    controls.ButtonPressed -= OnButton;
                    controls.PlaybackStatus = MediaPlaybackStatus.Closed;
                    controls.DisplayUpdater.ClearAll();
                    controls.DisplayUpdater.Update();
                }
            }
            catch (Exception error) when (WindowsMediaFailure(error)) { }
            try
            {
                if (controls != null)
                    controls.IsEnabled = false;
            }
            catch (Exception error) when (WindowsMediaFailure(error)) { }
            try { player?.Dispose(); }
            catch (Exception error) when (WindowsMediaFailure(error)) { }
            controls = null; player = null; Published = null;
        }
    }
}
