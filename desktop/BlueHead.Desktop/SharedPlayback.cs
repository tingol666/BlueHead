using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Brushes = System.Windows.Media.Brushes;

namespace BlueHead.Desktop;

public sealed record SharedSource(string Key, string Name, string State, string Detail, bool Selected = false, bool? WindowsConnected = null)
{
    public string Suffix { get; init; } = "";
    public bool Open => State == "connected";
    public string Action => State switch
    {
        "connected" => "停止接收此设备",
        "connecting" => "正在连接…",
        "failed" => "重试连接",
        _ when Selected => "连接音频",
        _ => "接收此设备的音频"
    };
    public override string ToString() => Name + Suffix + " · " + (WindowsConnected switch
    { true => "Windows 已连接", false => "Windows 未连接", _ => "Windows 状态待确认" }) + " · " + (State switch
    {
        "connected" => "音频已连接", "connecting" => "正在连接",
        "failed" => "音频连接失败", "waiting" or "listening" => "等待音频连接", "selected" => "已记住选择",
        "blocked" => "暂时等待", _ => Selected ? "已记住选择" : "未选择"
    });
}

public partial class MainWindow
{
    private bool updatingShared;
    private string? sharedModeSeen;
    private string? pendingSharedConnect;
    private string? sharedFocus;
    private const string SharedFirstUse = "① 点击本栏右上角“Windows 蓝牙设置”，在电脑上添加并连接手机或平板。\n② 回到这里点“重新检测”，选择设备，点“接收此设备的音频”即可自动开始接收。\n③ 在设备上播放音乐或视频。";
    private bool sharedServiceReady;
    private string sharedStatus = "";
    private List<SharedSource> sharedSources = [];
    private string? dedicatedIdentityHint;
    private Task<bool> ScanSharedSources() => Send(new { command = "shared_scan" });
    private static bool? WindowsConnected(JsonElement item) => item.TryGetProperty("windows_connected", out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
    private void BindSharedSources(string? key = null)
    {
        key ??= (SharedSourcePicker.SelectedItem as SharedSource)?.Key ?? sharedFocus;
        // Remembered choices stay reachable for revocation while disconnected.
        // The extra switch reveals only the remaining offline paired records.
        var labelled = sharedSources.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .SelectMany(group => group.Count() == 1 ? group.AsEnumerable() :
                group.OrderBy(item => item.Key, StringComparer.Ordinal).Select((item, index) =>
                    item with { Suffix = $"（同名 {index + 1}）" }));
        var visible = labelled.Where(item => item.WindowsConnected == true || item.Selected || SharedShowDisconnected.IsChecked == true)
            .OrderByDescending(item => item.WindowsConnected == true).ThenByDescending(item => item.Selected).ThenBy(item => item.Name).ToList();
        // If a chosen device disappears just before a click, never redirect
        // the operation to whichever device now sorts first.
        var choice = key == null ? visible.FirstOrDefault() : visible.FirstOrDefault(item => item.Key == key);
        sharedFocus = choice?.Key ?? key;
        updatingShared = true;
        SharedSourcePicker.ItemsSource = visible;
        SharedSourcePicker.SelectedItem = choice;
        updatingShared = false;
    }
    private void SharedFilterChanged(object sender, RoutedEventArgs e)
    { if (SharedSourcePicker == null) return; BindSharedSources(); UpdateSharedControls(); }

    private void UpdateSharedControls()
    {
        if (SharedPlaybackPanel == null) return;
        var shared = settings.mode == "native";
        var showPicker = shared && (running || ReceptionGuide.Ready);
        SharedPlaybackPanel.Visibility = showPicker ? Visibility.Visible : Visibility.Collapsed;
        if (!shared)
        {
            sharedModeSeen = pendingSharedConnect = sharedFocus = null;
            sharedServiceReady = false; sharedStatus = "";
            return;
        }
        var scope = settings.mode;
        if (sharedModeSeen != scope)
        {
            sharedModeSeen = scope; sharedSources.Clear();
            SharedSourcePicker.ItemsSource = null;
            if (!offline) _ = ScanSharedSources();
        }
        var choice = SharedSourcePicker.SelectedItem as SharedSource;
        bool waiting = pendingSharedConnect != null;
        var ready = showPicker && choice != null && !waiting && !starting && !stopping && !closing && !driverBusy && !driverChecking;
        SharedConnectButton.Content = waiting ? "正在准备…" : choice?.Action ?? "接收此设备的音频";
        SharedConnectButton.IsEnabled = ready && choice?.State != "connecting";
        SharedStopButton.Visibility = choice is { Selected: true, Open: false } ? Visibility.Visible : Visibility.Collapsed;
        SharedStopButton.IsEnabled = ready;
        var hasOptions = SharedSourcePicker.Items.Count != 0;
        SharedSourcePicker.IsEnabled = hasOptions && !waiting && !starting && !stopping && !driverBusy;
        SharedPlaceholder.Visibility = choice == null ? Visibility.Visible : Visibility.Collapsed;
        SharedPlaceholder.Text = hasOptions ? "请选择要接收的设备" : sharedStatus.Length > 0 ? "暂时无法读取设备列表" :
            SharedShowDisconnected.IsChecked == true ? "未找到已配对的音频设备" : "未找到已连接的音频设备";
        SharedConnectButton.Visibility = hasOptions ? Visibility.Visible : Visibility.Collapsed;
        SharedRecheckButton.IsEnabled = !driverBusy && !driverChecking && !closing;
        SharedSelectionTitle.Text = SharedShowDisconnected.IsChecked == true || sharedSources.Any(item => item.Selected && item.WindowsConnected != true)
            ? "选择 Windows 已配对的设备" : "选择 Windows 已连接的设备";
        var chosen = sharedSources.Count(item => item.Selected);
        var open = sharedSources.Count(item => item.Open);
        DeviceCount.Text = open == 0 ? "" : $"{open} 台音频已连接";
        if (running && !stopping && (!starting || sharedServiceReady))
        {
            // A ready service may have no open audio connection. The header
            // describes the whole receiver, the next step the selected source.
            var connecting = waiting || sharedSources.Any(item => item.State == "connecting");
            var failed = sharedSources.Any(item => item.State == "failed");
            StatusTitle.Text = open > 0 ? "音频已连接" : !sharedServiceReady ? "正在准备" :
                connecting ? "正在连接" : failed ? "连接未成功" : "等待连接";
            StatusDot.Fill = open > 0 ? Brushes.SeaGreen : !sharedServiceReady || connecting
                ? Brushes.SteelBlue : failed ? Brushes.DarkOrange : Brushes.SlateGray;
            HomeNextStep.Text = choice switch
            {
                _ when !sharedServiceReady => "正在准备 Windows 音频服务，请稍候。",
                null => "",
                { Open: true } => "请在所选设备播放音乐或视频。若没有声音，请在设备的音频输出菜单中选择这台电脑。",
                { State: "connecting" } => "正在连接所选设备的音频，请稍候。",
                { State: "failed" } => string.IsNullOrWhiteSpace(choice.Detail)
                    ? "请确认设备已连接到 Windows，再点“重试连接”。" : choice.Detail,
                { State: "listening" or "waiting" or "blocked", Detail.Length: > 0 } => choice.Detail,
                { Selected: true } => "已记住此设备。点“连接音频”，再在设备上播放音乐或视频。",
                _ => "点“接收此设备的音频”，再在所选设备上播放音乐或视频。"
            };
            StatusDetail.Text = open > 0 ? $"已有 {open} 台设备连接音频。播放设备和音量由 Windows 管理。" : HomeNextStep.Text;
        }
        else if (!running)
        {
            HomeNextStep.Text = choice == null ? SharedFirstUse :
                $"点“{choice.Action}”即可自动开始接收，再在所选设备上播放音乐或视频。";
        }
        if (choice == null && !starting && !stopping)
            HomeNextStep.Text = hasOptions ? "刚才的设备已不在列表中。请重新选择要接收的设备。"
                : sharedSources.Count > 0 ? "已有配对记录。请在手机或平板的蓝牙设置中连接这台电脑，再点“重新检测”。也可勾选“显示未连接设备”选择已配对的设备。"
                : SharedFirstUse;
        SharedSelectionCount.Text = $"已选择 {chosen} 台";
        SharedSelectionCount.ToolTip = "仅接收你选择的设备。停止接收此设备会取消记住的选择，保留 Windows 配对。播放设备与音量由 Windows 管理。";
        SharedPlaybackHint.Text = sharedStatus.Length != 0 ? sharedStatus
            : choice is { Selected: true } ? "“停止接收此设备”会取消记住的选择，保留 Windows 配对。"
            : choice is { Suffix.Length: > 0 } ? "两台以上设备同名时，可先断开其他同名设备，再点“重新检测”确认。"
            : choice is { WindowsConnected: not true } ? "Windows 尚未确认连接。可先允许接收，再在设备的蓝牙设置中连接这台电脑。"
            : "";
        SharedNextStep.Visibility = sharedStatus.Length == 0 || choice != null ? Visibility.Visible : Visibility.Collapsed;
        SharedPlaybackHint.Visibility = SharedPlaybackHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // This panel already supplies the first-use steps and waiting state.
        EmptyState.Visibility = Visibility.Collapsed;
    }

    private bool ApplySharedMessage(string kind, JsonElement message)
    {
        if (kind == "pairing_required")
        {
            ShowNotice(message.Text("message"));
            UpdateSetupState();
            return true;
        }
        if (kind == "bluetooth_identity")
        {
            dedicatedIdentityHint = message.Flag("separated")
                ? $"专用蓝牙使用独立身份。首次使用时，在设备蓝牙列表选择“{settings.name}”并重新配对；Windows 配对保留。"
                : message.Text("reason") == "not_prepared"
                    ? "此适配器尚未准备独立身份。先停止接收，在“蓝牙驱动设置”点击“修复专用蓝牙”，再开始接收。"
                    : "此控制器暂未接受独立地址。两种方式可能仍显示为同一设备；切换后连接失败时，请忽略旧记录并重新配对。";
            if (settings.mode != "native") PairingHint.Text = dedicatedIdentityHint;
            return true;
        }
        if (kind is not ("shared_devices" or "shared_ready" or "shared_status")) return false;
        if (settings.mode != "native") return true;
        if (stopping || (kind == "shared_ready" && !running)) return true;
        if (message.TryGetProperty("running", out _) && message.Flag("running") != running) return true;
        if (kind == "shared_devices")
        {
            sharedStatus = "";
            var selected = (SharedSourcePicker.SelectedItem as SharedSource)?.Key;
            sharedSources = message.GetProperty("devices").EnumerateArray()
                .Select(item => new SharedSource(item.Text("key"), item.Text("name", "已配对设备"), item.Text("state"), item.Text("detail"), item.Flag("selected"), WindowsConnected(item))).ToList();
            BindSharedSources(selected);
        }
        else if (kind == "shared_status")
        {
            // Discovery failures are transient and may arrive while a manual
            // request is waiting for the first successful discovery.
            sharedStatus = message.Text("message");
        }
        else
        {
            sharedServiceReady = true;
            sharedStatus = "";
            if (pendingSharedConnect is { } key)
            {
                pendingSharedConnect = null;
                _ = Send(new { command = "device_action", action = "shared_connect", key });
            }
        }
        UpdateSharedControls();
        return true;
    }

    private void SharedSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingShared) return;
        sharedFocus = (SharedSourcePicker.SelectedItem as SharedSource)?.Key;
        UpdateSharedControls();
    }

    private async void SharedConnectClick(object sender, RoutedEventArgs e)
    {
        if (!SharedConnectButton.IsEnabled || SharedSourcePicker.SelectedItem is not SharedSource choice) return;
        if (choice.Open)
        { await Send(new { command = "device_action", action = "disconnect", key = choice.Key }); return; }
        if (!running || !sharedServiceReady)
        {
            pendingSharedConnect = choice.Key;
            UpdateSharedControls();
            if (running) return;
            try { await StartReception(automatic: false); }
            finally
            {
                if (!running) pendingSharedConnect = null;
                UpdateSharedControls();
            }
        }
        else await Send(new { command = "device_action", action = "shared_connect", key = choice.Key });
    }

    private async void SharedStopClick(object sender, RoutedEventArgs e)
    {
        if (!SharedStopButton.IsEnabled || SharedSourcePicker.SelectedItem is not SharedSource { Selected: true } choice) return;
        if (pendingSharedConnect == choice.Key) pendingSharedConnect = null;
        await Send(new { command = "device_action", action = "disconnect", key = choice.Key });
    }

    private void ResetSharedSession()
    {
        pendingSharedConnect = null;
        sharedServiceReady = false;
        sharedStatus = "";
        var selected = (SharedSourcePicker.SelectedItem as SharedSource)?.Key;
        sharedSources = sharedSources.Select(item => item with { State = item.Selected ? "selected" : "available",
            Detail = item.Selected ? "已记住这台设备。点击“连接音频”开始接收，或停止接收此设备以取消选择。"
                : "点击“接收此设备的音频”，然后在这台设备上播放音乐或视频。" }).ToList();
        BindSharedSources(selected);
        UpdateSharedControls();
    }
}
