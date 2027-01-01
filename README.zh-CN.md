# Voicemeeter Volume Guard

**中文说明** | [English](./README.md)

一款轻量、事件驱动的 Windows 托盘音量守护工具，专门拦截因 **HDMI/显示器开关重枚举、远程桌面重连、睡眠唤醒或 Voicemeeter 引擎重启**导致的音量突然飙升至 `100%` 的问题，同时可选地将 Windows 默认播放设备音量/静音单向同步到 Voicemeeter 的指定 Strip / Bus。

> 本项目是从零编写的 .NET 8 轻量替代品，用于解决已停更的 Node/pkg 版 `voicemeeter-windows-volume` 体积臃肿、先记 `100%` 再回滚的竞态 Bug、100ms 轮询抖动及中文系统唤醒重启兼容问题。

## 界面预览

![Voicemeeter Volume Guard 设置界面（简体中文）](./docs/images/settings-zh-cn.png)

**下载使用**：前往 [GitHub Releases](https://github.com/Healway/voicemeeter-volume-guard/releases/latest) 获取最新版 — **`selfcontained`**（约 68 MB，开箱即用免装运行时）或 **`lite`**（约 350 KB，需预装 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)）。

## 核心特性

- **纯事件驱动 WASAPI 监听**：采用 `IAudioEndpointVolumeCallback` + `IMMNotificationClient` 取代 100ms 轮询；回调线程仅向队列投递事件，由单一专用工作线程串行执行所有 COM 与 Voicemeeter DLL 调用，彻底杜绝回调重入死锁。
- **原子化防 100% 飙升三层防线**：
  1. **专属 `EventContext` GUID 隔离**：程序自身回滚写入时打上专属 GUID，回调收到后直接忽略，根绝回声死循环。
  2. **单跳阶跃拦截（Step-Jump Guard）**：正常小步进调音（如长按音量加键）更新安全记忆值；突然单跳直冲高音量区（如 `34% → 100%`）**先拦截回滚，严禁覆写安全记忆**。
  3. **宽限期 + 可选硬上限天花板**：启动、切换默认播放设备与系统唤醒后自动进入保护宽限期；默认开启温和的 **80% 硬上限天花板**（日常 30–60% 无感，托盘右键可一键临时解锁至 100% 或自由切换预设/关闭）。
- **零推子绑定为一等公民**：`SyncedStrips` / `SyncedBuses` 留空时，不碰任何 Voicemeeter 推子，纯防 100% 守护照常工作。
- **原生中英双语设置面板（简体中文 / English）**：双击托盘图标，或在后台常驻时双击桌面快捷方式即可呼出图形设置窗口。默认 `auto` 自动跟随系统语言，也可随时手动切换 `简体中文` / `English`。
- **每次启动强制恢复记忆音量**：默认同时开启 `RememberVolume` 与 `ApplyInitialVolumeOnStartup`，确保开机或重启工具后音量严格恢复为上次调好的数值（即使系统开机音量仅轻微偏移、未达到 20% 飙升阈值也会精准拉回）。
- **内置 `audiodg.exe` 防震颤/爆音守护**：默认开启。以管理员权限运行（例如高权限登录自启任务）时，自动将 Windows 音频引擎 `audiodg.exe` 锁定到单颗非 0 号逻辑核心（默认 Core 2，避开承担系统中断的物理 Core 0 及其超线程兄弟）并设为 `High` 高优先级，有效防止长跑后 WDM 缓冲失步导致的震颤与爆音；即使 `audiodg.exe` 后台重启换了 PID 也会自动重锁；非管理员权限下优雅降级（仅告警一次，不影响防 100% 守护），托盘取消勾选后自动恢复系统默认。
- **原生电源与开屏事件监听**：直接监听 Win32 `WM_POWERBROADCAST`（带唤醒消息去重防抖）及 `GUID_CONSOLE_DISPLAY_STATE` 屏幕熄灭→点亮事件，与系统语言完全无关。
- **开屏、音响/HDMI 重连与睡眠唤醒稳态防抖自动重启引擎 + 日志降噪（`v0.2.3`）**：检测到屏幕重新点亮、物理播放设备（排除 Voicemeeter 自身虚拟端点及黑名单）重新上线或系统从睡眠唤醒后，自动防抖重启一次 Voicemeeter 音频引擎：常规开屏/重连使用 2.5 秒防抖；睡眠唤醒音频重绑完成后的 30 秒窗口内自动切至 **12 秒稳态防抖**（单轮连续抖动从首次排队起最多顺延 25 秒封顶，避免饿死），15 秒冷却期内的晚到重连改为**合并排队补发**而非直接丢弃，且自动重启失败时最多自动重试 3 次（间隔 3 秒），彻底解决 USB/HDMI 设备未就绪时抢跑重启导致的震颤；同时对持续重复的飙升拦截日志按 60 秒窗口聚合汇总，避免刷屏。
- **物理输出设备防意外静音守护（`v0.2.4`）**：在启动、连接 Voicemeeter、设备重连、开屏/系统唤醒、引擎重启复核及后台巡检时，自动检测并解除 Voicemeeter 物理输出端点（`A1–A5` 及可选关键词匹配设备）被意外置位的 Windows 端点静音（`Mute=True`）；不改动设备音量，且在默认播放设备处于静音时自动让位不干预。内置按设备限流与退避（3 秒冷却，60 秒内连续解除 5 次后退避 60 秒），避免与用户手动静音拉扯。
- **稳态启动与健康检查**：异步等待 Voicemeeter 及 `VoicemeeterRemote64.dll` 就绪（不阻塞 WASAPI 防护立即生效），可选启动时重启一次引擎并做二次音量复核，每 8 秒轻量检查连接存活。
- **零侵入 Voicemeeter 配置**：绝不读写或修改 Voicemeeter 的 XML 配置文件。
- **单实例互斥锁、原子落盘与滚动日志**：配置位于 `%APPDATA%\VoicemeeterVolumeGuard\config.json`，运行记忆音量位于 `%APPDATA%\VoicemeeterVolumeGuard\state.json`，日志位于 `%LOCALAPPDATA%\VoicemeeterVolumeGuard\logs\guard.log`（2 MB 自动轮转）。
- **平滑迁移旧配置**：支持直接导入旧版 `settings.json`（正确处理 `toggles[]` 优先于顶层字段的覆盖规则）。

## 快速开始

### 从源码构建

需要 Windows (x64) 与 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)：

```powershell
dotnet test VoicemeeterVolumeGuard.sln -c Release

# 自包含单文件版（约 68 MB，无需目标机器预装 .NET 8 桌面运行时）
dotnet publish src/VoicemeeterVolumeGuard/VoicemeeterVolumeGuard.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -o dist

# 轻量框架依赖单文件版（约 350 KB，需预装 .NET 8 Desktop Runtime）
dotnet publish src/VoicemeeterVolumeGuard/VoicemeeterVolumeGuard.csproj `
  -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:DebugType=none -o dist-lite
```

### 命令行参数

- `--settings`：启动时直接打开设置窗口（若已在后台运行，则唤醒已有实例的设置窗口）。
- `--silent`：静默启动到托盘（首个实例默认即为静默驻留）。
- `--self-test`：输出 JSON 自检信息（当前默认输出设备、音量/静音、Voicemeeter DLL 路径及登录状态、`audiodg` 状态、配置路径）并退出。
- `--migrate-legacy <旧版settings.json路径>`：导入旧版配置至 `config.json` 并退出。
- `--config <自定义配置文件路径>`：指定替代的 `config.json`。

## 主要配置项（`config.json`）

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `EnableSpikeGuard` | `true` | 启用原子化防飙升保护 |
| `SpikeThresholdPercent` | `98` | 高音量飙升靶区阈值（%） |
| `StepJumpThresholdPercent` | `20` | 飙升/宽限期内触发拦截的最小单跳跨度（%） |
| `LargeJumpThresholdPercent` | `35` | 非宽限期内且落点 ≥ 80% 时拦截的大阶跃跨度（%） |
| `EnableHardCeiling` | `true` | 硬上限天花板开关（托盘菜单可一键切换或临时解锁） |
| `HardCeilingPercent` | `80` | 开启硬上限时的最高允许音量（%） |
| `EnableAudiodgCrackleFix` | `true` | 自动将 `audiodg.exe` 锁单核并设为高优先级防震颤/爆音（需提权，否则优雅降级） |
| `AudiodgCpuCoreIndex` | `2` | 锁定给 `audiodg.exe` 的 0 起始逻辑核编号（默认 `2` 避开物理 Core 0 及其超线程兄弟） |
| `AudiodgHighPriority` | `true` | 防震颤开启时是否将 `audiodg.exe` 设为 `High` 高优先级 |
| `InitialVolumePercent` | `40` | 尚无记忆音量时的默认安全音量（%） |
| `RememberVolume` | `true` | 跨重启记忆最后安全音量（独立保存在 `state.json`） |
| `ApplyInitialVolumeOnStartup` | `true` | 每次启动时强制将音量恢复为上次记忆值（或初始保底音量） |
| `Language` | `"auto"` | 界面语言：`"auto"`（跟随系统语言）、`"zh-CN"` 或 `"en-US"` |
| `StartupGraceSeconds` | `10` | 启动及引擎重启后的保护宽限期（秒） |
| `DeviceChangeGraceSeconds` | `8` | 默认播放设备切换后的保护宽限期（秒） |
| `ResumeGraceSeconds` | `10` | 睡眠/休眠唤醒后的保护宽限期（秒） |
| `RestartAudioEngineOnAppLaunch` | `true` | Voicemeeter 就绪后自动重启一次音频引擎 |
| `RestartAudioEngineOnResume` | `true` | 系统唤醒后经 12 秒稳态防抖自动重启音频引擎（新安装默认开启；从旧版升级的用户请在设置面板手动勾选） |
| `RestartAudioEngineOnDisplayWake` | `true` | 屏幕从熄灭重新点亮时自动防抖重启引擎（防震颤） |
| `RestartAudioEngineOnAudioDeviceReconnect` | `true` | 物理音响/HDMI 播放设备重新上线时自动防抖重启引擎 |
| `GuardOutputEndpointsAgainstMute` | `true` | 默认播放设备未静音时，自动解除 Voicemeeter 物理输出端点（`A1–A5`）的意外静音 |
| `OutputEndpointMuteGuardKeywords` | `[]` | 可选关键词列表；用于额外指定需要防意外静音的物理输出设备名称片段（也适合为 KS/ASIO 或特殊命名设备兜底匹配） |
| `SyncedStrips` / `SyncedBuses` | `[]` | 需同步的 0 起始编号（`0..7`）；留空为纯防飙升模式 |
| `SyncMute` | `true` | 将 Windows 默认输出静音状态单向同步至已勾选推子 |
| `LimitDbGainTo0` | `false` | 将 Voicemeeter 同步上限限制在 `0 dB` |
| `LinearVolumeScale` | `false` | 使用线性 dB 映射（默认对数响度曲线） |
| `DeviceBlacklist` | `["Microsoft Streaming Service Proxy", "Volume", "Xvd"]` | 切换默认设备时忽略的关键词 |
| `DeviceWhitelistKeywords` | `[]` | 可选白名单关键词；非空时仅守护匹配的端点 |
| `GitHubRepo` | `""` | 可选 `owner/repo`，仅在托盘手动点击「检查更新」时请求 |

## 安全与隐私

- 全程本地运行，无任何遥测或后台联网请求。
- 检查更新仅在你于托盘菜单手动点击且配置了 `GitHubRepo` 时才会发起一次只读 API 请求。
- 绝不修改 Voicemeeter 的 XML 配置文件，也不删除旧版工具。

## 许可证

MIT — 详见 [LICENSE](./LICENSE)。
