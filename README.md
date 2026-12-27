# BlueHead

**把 Windows 电脑变成蓝牙耳机：收听设备声音，把电脑麦克风发送回去。**

Free, open-source Bluetooth audio for Windows, with a native C/C++ audio engine, LHDC 5.0 and optional experimental LE Audio / LC3. No shared Wi-Fi or mobile companion app required.

[下载 2.1.6](https://github.com/tingol666/BlueHead/releases/latest) · [使用指南](docs/UI_GUIDE.md) · [协议与兼容性](docs/COMPATIBILITY.md) · [源码构建](docs/BUILDING.md) · [反馈问题](https://github.com/tingol666/BlueHead/issues)

![音频中心；设备和曲目为界面演示数据](docs/images/home-demo.png)

## 功能

- **媒体与双向语音**：在电脑听手机、平板等设备的音乐和视频；在支持蓝牙麦克风的通话、录音或录像应用中使用电脑麦克风。
- **多设备**：同时连接多个设备并混合播放，或一次听一台，停止传音后自动接替另一台正在播放的设备。
- **独立音量**：每台设备的播放与麦克风发送分别调节 0%–200%，另有设备声音、电脑麦克风、电脑声音三个总控，各自支持静音。
- **声音设备热切换**：接收中更换电脑耳机、扬声器、麦克风；默认输入输出自动跟随 Windows，不需要重新连接蓝牙。
- **电脑声音混合**：把其他应用声音与电脑麦克风合并发送。默认在系统采集阶段排除 BlueHead；也可选择独立的播放设备作为来源，并检查是否会返送设备声音。
- 专用蓝牙支持 **Windows 媒体键**。播放器提供曲目信息时，Windows 媒体面板会显示曲名、艺人和专辑。可以用键盘播放、暂停或切歌，关闭窗口并留在托盘时也能控制。多台设备同时播放时，各自拥有独立控件。支持 AVRCP 标准设备音量同步。
- **实时音频详情**：查看实际编码、采样率、码率、声道模式与协商的样本位数；协议未提供位深时明确显示“未单独协商”。
- **LE Audio 与广播（实验功能）**：LC3 单播和附近音频广播接收、密码与节目选择；默认关闭，按适配器实际能力开放对应功能。
- **驱动管理**：程序内备份、切换、修复和恢复蓝牙驱动；状态提示给出具体操作，不在后台突然请求管理员授权。

## 为什么使用原生音频核心

BlueHead 的持续音频链路已从 Python 迁至 **C/C++**。Python 仍负责蓝牙信令与控制，实时 PCM 不再经过 Python 回调。

| 设计 | 作用 |
|---|---|
| 单一 USB/HCI 所有者 | 一个原生后台统一持有控制器、ACL/SCO/ISO、发送信用及节拍，避免多个模块竞争蓝牙设备 |
| 统一时间线，分方向时钟 | 接收、播放、麦克风与电脑声音各自匹配时钟；自适应缓冲、有界补偿和平滑恢复共同处理短缺口 |
| 原采样率、浮点 PCM | 保留解码细节；96 kHz LDAC、192 kHz LHDC 可到同率输出，必要 SRC 与微小漂移匹配合并，减少重复重采样和量化 |
| 有界实时工作 | 端点准备与提交在控制线程，回调不打开设备、不做磁盘操作或无界搜索；已建立的音频流可跨越 Python 阻塞 |
| 故障隔离与过期保护 | 每台设备的 LDAC / LHDC 解码独立运行。暂停后按原格式恢复时复用隔离进程，清除上一段解码历史。迟到的分片无法串入新连接 |
| 音质与连续性共同验证 | 使用逐样本／频率参考、静音与弱信号对照、原生线程阻塞、抖动丢包及独立时钟模型验证软件行为 |

程序不会通过悄悄降低已选编码质量或无限增加缓冲掩盖传输问题。软件处理延迟、缓冲配置和无线端到端延迟是不同指标。设计见 [架构](docs/ARCHITECTURE.md)、[音质契约](docs/AUDIO_FIDELITY.md)、[异常恢复](docs/RECOVERY.md)。

## 第一次使用

运行环境：**Windows 10 / 11 x64**，.NET Framework 4.8 / 4.8.1。完整包包含控制后台及原生依赖，无需另装 Python 或现代 .NET Desktop Runtime。电脑声音混合要求 Windows build 20348+，通常使用 Windows 11。

1. 从 [Releases](https://github.com/tingol666/BlueHead/releases/latest) 下载安装版或绿色版。绿色版完整解压到新文件夹，运行根目录 `BlueHead.exe`，不要只复制一个 EXE。
2. 首页选择 **蓝牙使用方式**：

   | 方式 | 适合的用途 | 影响 |
   |---|---|---|
   | **Windows 共用（基础）** | 只收听设备媒体，保留系统蓝牙键鼠、耳机 | 沿用 Windows 驱动；不提供 BlueHead 的麦克风、编码选择和专用混音 |
   | **BlueHead 专用（进阶）** | 电脑麦克风、多设备、高级媒体编码、LE Audio 和广播 | 所选适配器切换为 WinUSB，由 BlueHead 独占；它原有的系统蓝牙连接会断开 |

3. 选择进阶模式后，按 **蓝牙驱动设置** 页从上到下选择电脑蓝牙设备、查看影响，在页底右侧点击 **备份并启用专用蓝牙**。操作完成才保存新方式；取消不会只改变选项，完成后也不会自动开始接收。
4. **进阶模式**：回音频中心点右上角 **开始接收**，再在手机／平板的蓝牙设置中连接界面显示的电脑耳机名称。**基础模式**：先在电脑 Windows 蓝牙设置中添加并配对设备，回 BlueHead 在 **选择 Windows 已连接的设备** 中选中它，点 **接收此设备的音频**（会自动开始接收），再在该设备播放媒体。未列出时可勾选 **显示未连接设备** 查看已配对记录。共用模式的播放耳机和音量由 Windows 管理。
5. 点击底部音量块调音量和选择声音设备。设备卡片显示实际协议、采样率、码率；“实时详情”查看实际接收速率、缓冲和恢复计数。

**专用模式会使所选适配器不再提供 Windows 蓝牙；若没有其它系统适配器，Windows 蓝牙开关会消失。** 需要保留蓝牙键鼠时，使用基础模式或单独准备一个受支持的 USB 蓝牙适配器。恢复时在同一页点击 **恢复 Windows 蓝牙**。

关闭窗口默认留在托盘；单击托盘图标显示窗口，完全退出请右键托盘 → **退出**。更多操作见 [界面指南](docs/UI_GUIDE.md) 和 [音量、采集与实时详情](docs/AUDIO_CONTROLS.md)。

## 协议与兼容范围

| 项目 | 已实现范围 |
|---|---|
| 经典媒体 A2DP | SBC、AAC、aptX、aptX HD；自动模式优先协商已启用的高清编码 |
| LDAC | 实验性独立解码器，44.1/48/88.2/96 kHz |
| LHDC 5.0 | 原生 44.1/48/96/192 kHz、16/24-bit 立体声解码，每设备进程隔离 |
| HFP 语音 | CVSD 8 kHz、mSBC 16 kHz、LC3-SWB 32 kHz；双向麦克风、录音／录像应用路由 |
| LE Audio / LC3（实验功能） | BAP 单播接收与麦克风端点；7.5/10 ms、单／双声道接收；PACS、ASCS、CAS、VCS、MICS；双向互通仍有兼容性限制 |
| 音频广播接收 | BAP 广播、BASS/PAST、公开／带密码广播、节目选择、单 BIS 或分离立体声 |
| 标准平台音频 | iPhone/iPad 的 AAC/SBC、HFP 和 AVRCP；Android、HarmonyOS、Windows 等以实际开放的协议和应用路由为准 |

首页媒体编码右侧的齿轮打开 **连接与编码**，管理**允许的经典编码**和**首选编码**。每种经典编码旁的小齿轮可设置采样率，以及该编码支持的位深、码率或质量上限；设置自动保存并适用于之后的设备连接。实际格式仍由双方协商，不会通过升采样伪装成更高传输音质。修改后，在设备的蓝牙设置中断开电脑耳机再重新连接。首页提示尚待重连生效的修改，设备卡片显示实际协议、码率与回退原因。详见 [编码与连接策略](docs/CODEC_POLICY.md)。

**LE Audio 默认关闭**。如需尝试，在 **设置 → 高级音频设置** 开启；开启后才显示侧栏“音频广播”以及“连接与编码”中的 LE 开关、连接偏好和配对指南。修改连接偏好后，先 **停止接收 → 开始接收**，再重新连接设备。手机没有 LE Audio 选项时，按内置 **LE 配对指南** 重新配对并检查 Android 许可名单设置；以设备卡片实际显示的 LC3 为准。部分组合仍可能反复重连、麦克风上行无声或触发适配器复位，LE 双向语音目前不作为稳定兼容承诺，详见 [LE Audio / LHDC](docs/LE_AUDIO.md)。

蓝牙版本号不能保证 ISO、LE Audio 或特定编码能力。实际可用功能由适配器、USB 传输、固件和对端共同决定；未支持的方向不会被伪报为可用。多路高清媒体可能超过无线带宽，需要时可手动选 AAC 或单设备自动接替。

同一时间向一个设备发送电脑麦克风，默认通话／语音保护会在使用麦克风时暂时限制其它连接。应用须支持并选择蓝牙麦克风。当前不提供广播发送、LC3plus/HR、aptX Adaptive/Lossless、LHDC 可选无损／AR／JAS／META 扩展或全部可选 GAF 应用角色，也不声明 Bluetooth 或编解码器产品认证。HFP LC3-SWB 与 LE Audio 是不同路径。

首次安装默认启用全部可用的**经典媒体编码**；可在 **连接与编码** 中分别关闭或调整。LE Audio 和软件主动回连默认关闭；关闭主动回连仍接受手机／平板自行连接。升级保留已有用户保存的选择。编码下拉项只显示名称，设备卡片显示实际接收码率。检测到持续传输异常时，首页会提示调整编码或码率并重新连接，软件不会自动降低协商音质。

## 技术栈与上游基础

BlueHead 是 Windows 桌面程序、原生运行时及蓝牙控制服务的组合。它基于下列开源组件构建，并为桌面蓝牙耳机场景实现传输所有权、会话生命周期、实时音频调度、混音、恢复及驱动工作流。

| 组件 | 在 BlueHead 中的用途与工作 |
|---|---|
| **C# / WPF、[WPF UI](https://github.com/lepoco/wpfui)** | 紧凑桌面界面、托盘、设备与驱动管理；目标 .NET Framework 4.8 |
| **Python / [Google Bumble](https://github.com/google/bumble)** | 配对、服务发现、A2DP/HFP/AVRCP 与 LE 信令；持续音频改由原生后台处理 |
| **C/C++ / [libusb](https://github.com/libusb/libusb)** | 唯一 USB/HCI 所有者、ACL/SCO/ISO、原生期限与信用控制 |
| **[miniaudio](https://github.com/mackron/miniaudio) / WASAPI** | 仅构建 Windows 设备 I/O；BlueHead 自有浮点混音、热切换、时钟与采集桥接 |
| **[FFmpeg](https://ffmpeg.org/)、[Google liblc3](https://github.com/google/liblc3)** | 裁剪的音频编解码库，以及原生 HFP LC3-SWB / LE LC3 |
| **[libldacdec](https://github.com/hegdi/libldacdec)** | 有界浮点解码与进程隔离，修正静音尺度和精细反量化，保留原采样率 |
| **[LHDC-V5-Decoder](https://github.com/WillyBilly06/LHDC-V5-Decoder)** | 固定上游数学解码源码；增加完整帧校验、窗口／幅度校准、坏包恢复和每设备隔离 |
| **[SpeexDSP](https://gitlab.xiph.org/xiph/speexdsp)、[PipeWire](https://github.com/PipeWire/pipewire)、[SpanDSP](https://github.com/freeswitch/spandsp)** | 有状态 SRC、蓝牙时钟控制参考和可替换的语音丢包补偿 |
| **[libwdi](https://github.com/pbatard/libwdi)、Windows SetupAPI** | 精确设备实例、原驱动备份、WinUSB 切换、恢复与需要重启的状态处理 |

运行包不使用 PyAV、NumPy、sounddevice 或现代 .NET 自包含运行时。上游固定修订、原始摘要、修改说明和许可证保存在 `vendor/`、`licenses/` 与 [第三方说明](THIRD_PARTY_NOTICES.txt)，不会把第三方项目的算法宣称为原创。

## 源码与构建

```text
bluehead/    蓝牙信令、会话与应用控制，原生 RPC 接口
native/      原生传输、编解码、时间线、PCM、Windows 适配和产品诊断
desktop/     WPF 桌面、系统接口与独立驱动工具
vendor/      固定版本上游源码、摘要及构建适配记录
tools/       构建、依赖清点、打包与源码边界检查
docs/        使用、兼容性与设计说明
installer/   安装与卸载
licenses/    第三方许可证
```

按 [BUILDING](docs/BUILDING.md) 可从干净检出生成完整安装包。GitHub 与 Source ZIP 使用同一份公开源码清单，包含构建所需完整代码、资源和依赖材料；本地回归测试、开发探针、个人配对、设置、驱动备份、日志、工具链和构建缓存不进入公开树。内置离线诊断随产品保留，见 [诊断](docs/DIAGNOSTICS.md) 和 [验证方法](docs/TESTING.md)。

## 数据、恢复与许可

音频在本机处理，默认不录音、不上传；广播密码不持久保存。显式启用的底层诊断抓包可能包含音频和配对资料，详见 [诊断](docs/DIAGNOSTICS.md)。程序不附带厂商固件镜像，按需验证获取或从原厂驱动包提取，缓存后可离线使用。按物理适配器识别和检测能力，不依赖某个厂商型号。见 [固件与启动](docs/FIRMWARE.md)。

临时异常会自动多次复查，也可在首页或 **蓝牙驱动设置** 点击 **重新检测**。仍不可用时，在驱动页底部右侧点击 **修复 Windows 蓝牙** 或 **修复专用蓝牙**；先尝试软件重开与设备级恢复，只有确认仍需系统重启时才提示 **“驱动恢复完成，请重启电脑”**。独立恢复入口：`BlueHead.exe --recovery`。

支持运行时改址的控制器会为专用方式保存固定独立地址，恢复 Windows 驱动前还原原地址，不写入固件。首次使用新专用身份需重新配对；两种方式的配对记录分别保存。不支持改址时界面会说明实际状态。

## 如何更新

先在系统托盘右键 BlueHead，点击 **退出**。升级前建议备份数据，保留原驱动备份和固件缓存。

- **安装版** 运行新版安装程序，选原安装目录并确认更新。程序会核对已登记的 BlueHead 2 安装和文件清单，保留 `%LocalAppData%\BlueHead\data` 下的配对和设置。目录里有额外文件或程序被改动时，会保留旧目录并提示处理。
- **绿色版** 将新压缩包完整解压到新目录，只把旧版的 `data/` 文件夹复制过去，再从新目录启动。请勿将两版程序文件混在一起。

反馈问题时，请附版本、实际协商编码及复现步骤。请勿公开配对密钥或真实设备地址。

BlueHead 使用 [Apache-2.0](LICENSE)，第三方组件遵循各自许可。本项目与 Microsoft、Google、Apple、Sony、Qualcomm 等公司无隶属或产品认证关系。
