using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace BlueHead.Desktop;

// Keep inline labels next to their actions while reserving space for ellipsis.
public sealed class InlineWidthConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values[0] is not double width || width <= 0) return double.PositiveInfinity;
        var visible = values.Length < 3 || values[2] is true;
        var reserve = visible && values[1] is double actionWidth ? actionWidth + double.Parse(parameter.ToString()!, CultureInfo.InvariantCulture) : 0;
        return Math.Max(0, width - reserve);
    }
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public static class ProjectLinks
{
    public static Uri Repository { get; } = new("https://github.com/tingol666/BlueHead");
}

public sealed class DeviceCard : INotifyPropertyChanged
{
    public string Key { get; init; } = "";
    private string name = "移动设备", media = "媒体编码尚未协商", connection = "已连接", call = "", details = "已连接";
    private double volume = 100, uplink = 100;
    private bool answer, hangup, mixing = true;
    private string playbackNotice = "", mediaAction = "在电脑播放";
    private string codecNote = "";
    public string CodecNote { get => codecNote; set { codecNote = value; Changed(); Changed(nameof(HasCodecNote)); } }
    public bool HasCodecNote => codecNote.Length > 0;
    private bool selectMedia, selectedMedia, detailsOpen;
    public bool IsMediaSelected { get => selectedMedia; set { selectedMedia = value; Changed(); } }
    public bool DetailsOpen { get => detailsOpen; set { detailsOpen = value; Changed(); } }
    public string PlaybackNotice { get => playbackNotice; set { playbackNotice = value; Changed(); Changed(nameof(HasPlaybackNotice)); } }
    public bool HasPlaybackNotice => playbackNotice.Length > 0;
    public bool CanSelectMedia { get => selectMedia; set { selectMedia = value; Changed(); } }
    public string MediaAction { get => mediaAction; set { mediaAction = value; Changed(); } }
    public string Name { get => name; set { name = value; Changed(); } }
    public string MediaDescription { get => media; }
    public string LiveDetails { get => details; set { details = value; Changed(); } }
    public string Media { get => media; set { media = value; Changed(nameof(MediaDescription)); } }
    public string Connection { get => connection; set { connection = value; Changed(nameof(MediaDescription)); } }
    public string CallDescription { get => call; set { call = value; Changed(); Changed(nameof(CallVisible)); } }
    private string voiceNotice = "";
    public string VoiceNotice { get => voiceNotice; set { if (voiceNotice == value) return; voiceNotice = value; Changed(); Changed(nameof(HasVoiceNotice)); Changed(nameof(CallVisible)); } }
    public bool HasVoiceNotice => voiceNotice.Length != 0;
    public bool CallVisible => answer || hangup || HasVoiceNotice;
    public double Volume { get => volume; set { if (Math.Abs(volume - value) < .01) return; volume = value; Changed(); } }
    public double UplinkVolume { get => uplink; set { if (Math.Abs(uplink - value) < .01) return; uplink = value; Changed(); } }
    public bool CanAnswer { get => answer; set { answer = value; Changed(); Changed(nameof(CallVisible)); } }
    public bool CanHangup { get => hangup; set { hangup = value; Changed(); Changed(nameof(CallVisible)); } }
    internal bool VoiceChannelOpen { get; set; }
    internal void ApplyVoiceStatus(string phase, string description)
    {
        // Call control and microphone usage have independent lifetimes.
        if (phase == "channel")
        {
            VoiceChannelOpen = true;
            VoiceNotice = "";
            return;
        }
        if (phase is "failed" or "unavailable")
        {
            VoiceNotice = description;
            if (phase == "failed") return;
            VoiceChannelOpen = false;
        }
        else if (phase is "ready" or "incoming" or "active" or "outgoing")
            VoiceNotice = "";
        else return;
        CallDescription = description;
        CanAnswer = phase == "incoming";
        CanHangup = phase is "incoming" or "active" or "outgoing";
    }
    public bool CanMix { get => mixing; set { mixing = value; Changed(); } }
    private bool remoteConnected;
    private string trackTitle = "", trackArtist = "", trackAlbum = "", playbackStatus = "unknown";
    private double? durationMs, positionMs, standardVolume;
    private readonly HashSet<string> remoteControls = new(StringComparer.Ordinal);
    private string controlSession = "";
    internal SystemMediaItem? WindowsMediaItem()
    {
        if (!remoteConnected || controlSession.Length == 0 || playbackStatus == "error") return null;
        var title = DisplayMetadata(trackTitle);
        var artist = DisplayMetadata(trackArtist);
        var album = DisplayMetadata(trackAlbum);
        if (title.Length + artist.Length + album.Length == 0) return null;
        var buttons = MediaButtons.None;
        if (CanPrevious) buttons |= MediaButtons.Previous;
        if (CanNext) buttons |= MediaButtons.Next;
        if (remoteControls.Contains("stop")) buttons |= MediaButtons.Stop;
        if (CanPlayPause) buttons |= PlaybackAction == "play" ? MediaButtons.Play : MediaButtons.Pause;
        // AVRCP reports milliseconds, with all bits set reserved for unknown.
        long? duration = durationMs is > 0 and < uint.MaxValue ? (long)durationMs.Value : null;
        long? position = duration.HasValue && positionMs is >= 0 and < uint.MaxValue
            ? Math.Min(duration.Value, (long)positionMs.Value) : null;
        return new(controlSession, title, artist, album, playbackStatus, buttons, duration, position);
    }
    public bool HasRemoteMedia => remoteConnected;
    public string TrackDescription => string.Join(" · ", new[] { DisplayMetadata(trackTitle), DisplayMetadata(trackArtist) }.Where(value => value.Length > 0)) is { Length: > 0 } text ? text : "暂无曲目信息";
    public string PlaybackAction => playbackStatus == "playing" ? "pause" : playbackStatus is "paused" or "stopped" ? "play" : "";
    public bool CanPrevious => remoteConnected && remoteControls.Contains("previous");
    public bool CanNext => remoteConnected && remoteControls.Contains("next");
    public bool CanPlayPause => remoteConnected && PlaybackAction.Length > 0 && remoteControls.Contains(PlaybackAction);
    public string PlaybackIcon => playbackStatus == "playing" ? "\uE769" : "\uE768";
    public string PlaybackHint => !remoteConnected ? "媒体控制未连接" : PlaybackAction.Length == 0 ? "等待设备播放状态" : !CanPlayPause ? "此设备不支持该媒体操作" : PlaybackAction == "pause" ? "暂停此设备上的媒体" : "播放此设备上的媒体";
    private static string Clock(double? milliseconds)
    {
        if (milliseconds is null) return "—";
        var time = TimeSpan.FromSeconds(Math.Min(31536000, milliseconds.Value / 1000));
        return $"{(long)time.TotalMinutes}:{time.Seconds:00}";
    }
    public string RemoteDetails => $"{TrackDescription}{(DisplayMetadata(trackAlbum) is { Length: > 0 } album ? "\n专辑：" + album : "")}\n{(positionMs is null && durationMs is null ? "设备未提供播放进度" : $"播放位置：{Clock(positionMs)} / {Clock(durationMs)}")}\n设备标准音量：{(standardVolume is { } volume ? $"{volume * 100:0}%" : "未知")}（AVRCP，独立于接收增益）";
    private static string MetadataToken(string value) => new string(value.Where(character => !char.IsWhiteSpace(character) && character is not '_' and not '-').ToArray()).Trim('.').ToLowerInvariant();
    private static bool UnprovidedMetadata(string value) => MetadataToken(value) is "notprovided" or "notprovide" or "notproivde" or "notproivded";
    private static bool UnavailableMetadata(string value) => MetadataToken(value) is "unavailable" or "notavailable";
    private string DisplayMetadata(string value)
    {
        if (UnprovidedMetadata(value)) return "";
        // A real track may be called "Unavailable". Only fold ambiguous words
        // when no other field supplies meaningful track context; match whole
        // fields and never translate or remove fragments of real English names.
        var hasContext = new[] { trackTitle, trackArtist, trackAlbum }.Any(text => text.Length > 0 && !UnprovidedMetadata(text) && !UnavailableMetadata(text));
        return UnavailableMetadata(value) && !hasContext ? "" : value;
    }
    private static string MetadataText(string value)
    {
        var text = value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        var length = Math.Min(512, text.Length);
        if (length < text.Length && length > 0 && char.IsHighSurrogate(text[length-1])) length--;
        return text.Substring(0, length);
    }
    private static double? RemoteNumber(JsonElement message, string name)
    {
        if (!message.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !BlueHead.Platform.FrameworkCompat.IsFinite(number) || number < 0) return null;
        return number;
    }
    public void ApplyRemoteMedia(JsonElement message)
    {
        if (message.TryGetProperty("connected", out var connected)) remoteConnected = connected.ValueKind == JsonValueKind.True;
        if (message.TryGetProperty("control_session", out _)) controlSession = message.Text("control_session");
        if (message.TryGetProperty("title", out _)) trackTitle = MetadataText(message.Text("title"));
        if (message.TryGetProperty("artist", out _)) trackArtist = MetadataText(message.Text("artist"));
        if (message.TryGetProperty("album", out _)) trackAlbum = MetadataText(message.Text("album"));
        if (message.TryGetProperty("playback_status", out _)) playbackStatus = message.Text("playback_status", "unknown");
        if (message.TryGetProperty("duration_ms", out _)) durationMs = RemoteNumber(message, "duration_ms");
        if (message.TryGetProperty("position_ms", out _)) positionMs = RemoteNumber(message, "position_ms");
        if (message.TryGetProperty("volume", out _) || message.TryGetProperty("standard_volume", out _))
        {
            var volume = RemoteNumber(message, "volume") ?? RemoteNumber(message, "standard_volume");
            standardVolume = volume is { } gain ? BlueHead.Platform.FrameworkCompat.Clamp(gain, 0, 1) : null;
        }
        if (message.TryGetProperty("controls", out var controls))
        {
            remoteControls.Clear();
            if (controls.ValueKind == JsonValueKind.True) remoteControls.UnionWith(new[] { "play", "pause", "previous", "next", "stop" });
            else if (controls.ValueKind == JsonValueKind.Array)
                foreach (var control in controls.EnumerateArray())
                    if (control.ValueKind == JsonValueKind.String && control.GetString() is { } action) remoteControls.Add(action);
        }
        if (!remoteConnected)
        {
            controlSession = trackTitle = trackArtist = trackAlbum = ""; playbackStatus = "unknown"; remoteControls.Clear();
            durationMs = positionMs = standardVolume = null;
        }
        foreach (var name in new[] { nameof(HasRemoteMedia), nameof(TrackDescription), nameof(RemoteDetails), nameof(PlaybackAction), nameof(CanPrevious), nameof(CanNext), nameof(CanPlayPause), nameof(PlaybackIcon), nameof(PlaybackHint) }) Changed(name);
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
}
public record AudioChoice(int? Index, string Name, string? EndpointId = null, bool Missing = false) { public override string ToString() => Name; }
public record AdapterChoice(string Transport, string Name)
{
    public int Vid { get; init; }
    public int Pid { get; init; }
    public bool VoiceTransport { get; init; }
    public override string ToString() => Name;
}
public sealed class DesktopState
{
    public ObservableCollection<DeviceCard> Devices { get; } = [];
    public ObservableCollection<AudioChoice> Outputs { get; } = [];
    public ObservableCollection<AudioChoice> Inputs { get; } = [];
    public ObservableCollection<AudioChoice> SystemSources { get; } = [];
}
public sealed class EngineSettings
{
    public EngineSettings() { ldac_enabled = lhdc5_enabled = true; }
    // Missing lists in serialized legacy settings retain their original flag-based policy.
    [System.Text.Json.Serialization.JsonConstructor]
    public EngineSettings(List<string>? allowed_codecs) { this.allowed_codecs = allowed_codecs; }
    public string mode { get; set; } = "advanced";
    public string transport { get; set; } = "";
    public string codec { get; set; } = "auto";
    public List<string>? allowed_codecs { get; set; } = ["sbc", "aac", "aptx", "aptx_hd", "ldac", "lhdc5"];
    public Dictionary<string, CodecParameters> codec_parameters { get; set; } = [];
    public string connection_policy { get; set; } = "";
    public string media_mode { get; set; } = "mix";
    public string name { get; set; } = "BlueHead PC";
    public int buffer_ms { get; set; } = 60;
    public int call_buffer_ms { get; set; } = 30;
    public int maximum_devices { get; set; } = 3;
    public int? output_device { get; set; }
    public int? input_device { get; set; }
    public int? system_device { get; set; }
    public string? output_endpoint_id { get; set; }
    public string? input_endpoint_id { get; set; }
    public string? system_endpoint_id { get; set; }
    public bool calls { get; set; } = true;
    public bool voice_single_device { get; set; } = true;
    public bool auto_reconnect { get; set; }
    public bool ldac_enabled { get; set; }
    public bool lhdc5_enabled { get; set; }
    public bool le_audio_enabled { get; set; }
    public bool microphone_muted { get; set; }
    public double playback_gain { get; set; } = 1;
    public double microphone_gain { get; set; } = 1;
    public double system_gain { get; set; } = 1;
    public bool system_audio_enabled { get; set; }
    public Dictionary<string, DeviceVolumes> device_volumes { get; set; } = [];
}
public sealed class CodecParameters
{
    public int rate { get; set; }
    public int depth { get; set; }
    public int bitrate { get; set; }
    public string quality { get; set; } = "auto";
    public CodecParameters Copy() => new() { rate = rate, depth = depth, bitrate = bitrate, quality = quality };
    public static Dictionary<string, CodecParameters> CopyAll(Dictionary<string, CodecParameters> values) => values.ToDictionary(item => item.Key, item => item.Value.Copy());
}
public sealed class DeviceVolumes
{
    public double down { get; set; } = 1;
    public double up { get; set; } = 1;
}
public sealed class UiSettings
{
    public bool Tray { get; set; } = true;
    public bool AutoStart { get; set; }
    public bool WindowsMediaKeys { get; set; } = true;
}
