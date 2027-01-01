# Voicemeeter Volume Guard

[中文说明](./README.zh-CN.md) | **English**

A lightweight, event-driven Windows system tray utility that prevents unexpected **100% volume spikes** (common with HDMI/display re-enumeration, remote desktop reconnects, or Voicemeeter engine restarts) and optionally syncs Windows default output volume/mute to Voicemeeter Strips and Buses.

> Built as a clean-room .NET 8 replacement for the unmaintained Node/pkg-based `voicemeeter-windows-volume` (which suffers from race conditions that remember `100%` before reverting, polling overhead, and Windows locale issues on engine restart).

## Screenshot

![Voicemeeter Volume Guard Settings (English)](./docs/images/settings-en.png)

**Download**: Grab the latest build from [GitHub Releases](https://github.com/Healway/voicemeeter-volume-guard/releases/latest) — choose **`selfcontained`** (~68 MB, zero dependencies) or **`lite`** (~350 KB, requires [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)).

## Features

- **Event-driven WASAPI monitoring** — Uses `IAudioEndpointVolumeCallback` + `IMMNotificationClient` instead of 100 ms polling. All callbacks enqueue onto a single dedicated worker thread to prevent COM re-entrancy deadlocks.
- **Atomic 100% spike guard (three-layer defense)**
  1. **Self-write isolation (`EventContext` GUID)**: Writes performed by the guard carry a dedicated GUID so callbacks immediately ignore self-triggered echoes.
  2. **Step-jump guard**: Normal gradual adjustments (e.g., volume key holds) update the remembered safe volume. Sudden single-step jumps (e.g., `34% -> 100%`) are reverted **before** touching the remembered value.
  3. **Grace periods & optional hard ceiling**: Startup, device-change, and system-resume grace windows block abrupt jumps. An optional hard ceiling (default `80%`, one-click unlock in tray) prevents volume from exceeding a safe cap even by accident.
- **Zero-fader mode as a first-class citizen** — Leaving `SyncedStrips` and `SyncedBuses` empty keeps pure spike protection active without touching any Voicemeeter fader.
- **Native bilingual settings UI (English / 简体中文)** — Double-click the tray icon or launch the desktop shortcut while running in the background to open the clean settings window. Automatically follows your Windows display language (`auto`), or switch manually between `English` and `简体中文`.
- **Guaranteed startup volume restore** — Both `RememberVolume` and `ApplyInitialVolumeOnStartup` are enabled by default, ensuring every launch restores your last saved volume level even if Windows drifted slightly below the step-jump threshold.
- **Built-in `audiodg.exe` anti-crackle guard** — Enabled by default. When running elevated (e.g., via scheduled logon task), automatically pins `audiodg.exe` to a single non-zero logical CPU core (default Core 2, avoiding physical Core 0 and its hyper-threading sibling) and raises its priority to `High`, eliminating WDM buffer drift/robotic crackling after long uptimes. Automatically re-applies if `audiodg.exe` restarts in the background; degrades gracefully with a single warning when running without admin privileges, and restores defaults if toggled off in the tray menu.
- **Native power event handling** — Listens to `WM_POWERBROADCAST` directly (locale-independent on non-English Windows) with resume debouncing, plus `GUID_CONSOLE_DISPLAY_STATE` display-wake (`OFF -> ON`) detection.
- **Display-wake, playback reconnect & post-resume stabilization auto-restart (`v0.2.3`)** — Automatically triggers a debounced Voicemeeter audio engine restart when your monitor wakes from off, a physical speaker/HDMI playback endpoint reconnects, or Windows resumes from sleep. Uses a 2.5 s debounce for normal wake/reconnect events, automatically switches to a 12 s stabilization delay (anchored after post-wake audio rebind completes, capped at 25 s max deferral from first queue per wake cycle) during the 30 s window after sleep resume so USB/HDMI devices finish settling before restarting, queues late reconnect events behind the 15 s cooldown instead of dropping them, and retries failed auto-restarts up to 3 times (3 s apart). Ignores Voicemeeter's own virtual endpoints and blacklisted devices, and aggregates repeated identical spike warnings into 60-second summaries so logs stay clean.
- **Physical output endpoint unexpected-mute guard (`v0.2.4`)** — Detects and clears unexpected Windows-layer `Mute=True` flags on Voicemeeter hardware outputs (`A1–A5`, plus optional keyword matches) during startup, Voicemeeter connect, device reconnect, display/system wake, post-restart rechecks, and periodic health ticks—without changing endpoint volume or fighting intentional system-wide mute on the default playback device. Uses per-device cooldown (3 s) and backoff (60 s after 5 unmutes within 60 s) to avoid interfering with manual mutes.
- **Safe Voicemeeter lifecycle** — Waits asynchronously for Voicemeeter and `VoicemeeterRemote64.dll` to come online without delaying WASAPI protection, runs an optional single engine restart on launch, and monitors health every 8 seconds.
- **Zero modification to Voicemeeter XML** — Never edits your Voicemeeter configuration files.
- **Single-instance Mutex, atomic config/state persistence, rotating logs** — Config lives in `%APPDATA%\VoicemeeterVolumeGuard\config.json`, runtime remembered volume in `%APPDATA%\VoicemeeterVolumeGuard\state.json`, and logs in `%LOCALAPPDATA%\VoicemeeterVolumeGuard\logs\guard.log`.
- **Legacy migration** — Smoothly imports key settings (including `toggles[]` overrides) from legacy `settings.json`.

## Quick Start

### Build from source

Requires [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows (x64):

```powershell
dotnet test VoicemeeterVolumeGuard.sln -c Release

# Self-contained single-file (~68 MB, no .NET 8 Desktop Runtime required)
dotnet publish src/VoicemeeterVolumeGuard/VoicemeeterVolumeGuard.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -o dist

# Framework-dependent single-file (~350 KB, requires .NET 8 Desktop Runtime)
dotnet publish src/VoicemeeterVolumeGuard/VoicemeeterVolumeGuard.csproj `
  -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:DebugType=none -o dist-lite
```

### CLI Options

- `--settings` — Opens the settings window on startup (or wakes the already-running instance's settings window).
- `--silent` — Keeps startup silent in the tray (default behavior when launching the first instance).
- `--self-test` — Prints a JSON diagnostic report (default output device, volume/mute, Voicemeeter DLL detection and login status, `audiodg` guard state, config path) and exits.
- `--migrate-legacy <path-to-old-settings.json>` — Imports legacy settings into `config.json` and exits.
- `--config <custom-config-path>` — Uses an alternate `config.json` path.

## Key Configuration Fields (`config.json`)

| Field | Default | Description |
| --- | --- | --- |
| `EnableSpikeGuard` | `true` | Enable atomic spike protection |
| `SpikeThresholdPercent` | `98` | Target high-volume zone treated as a spike |
| `StepJumpThresholdPercent` | `20` | Minimum single-step jump (%) to block during spike/grace checks |
| `LargeJumpThresholdPercent` | `35` | Large single-step jump (%) blocked outside grace windows when landing ≥ 80% |
| `EnableHardCeiling` | `true` | Enable hard volume ceiling (toggle or temporarily unlock via tray menu) |
| `HardCeilingPercent` | `80` | Maximum allowed volume (%) when hard ceiling is enabled |
| `EnableAudiodgCrackleFix` | `true` | Pin `audiodg.exe` to one CPU core + High priority (requires admin; degrades gracefully) |
| `AudiodgCpuCoreIndex` | `2` | 0-based logical core index for `audiodg.exe` (default `2` avoids physical Core 0 and its hyper-threading sibling) |
| `AudiodgHighPriority` | `true` | Raise `audiodg.exe` priority class to `High` when anti-crackle guard is active |
| `InitialVolumePercent` | `40` | Fallback safe volume (%) before a user level is recorded |
| `RememberVolume` | `true` | Persist last safe volume across restarts in `state.json` |
| `ApplyInitialVolumeOnStartup` | `true` | Force-restore the remembered/initial safe volume on every launch |
| `Language` | `"auto"` | UI language: `"auto"` (follow Windows display language), `"en-US"`, or `"zh-CN"` |
| `StartupGraceSeconds` | `10` | Grace window after launch/engine restart |
| `DeviceChangeGraceSeconds` | `8` | Grace window after default output device changes |
| `ResumeGraceSeconds` | `10` | Grace window after waking from sleep/hibernation |
| `RestartAudioEngineOnAppLaunch` | `true` | Trigger `Command.Restart` once after Voicemeeter is ready |
| `RestartAudioEngineOnResume` | `true` | Auto-restart engine after system wake with a 12 s stabilization debounce (enabled by default on fresh installs; existing users upgrading from earlier versions can enable it in Settings) |
| `RestartAudioEngineOnDisplayWake` | `true` | Auto-restart engine (debounced) when console display transitions `OFF -> ON` |
| `RestartAudioEngineOnAudioDeviceReconnect` | `true` | Auto-restart engine (debounced) when a physical playback device reconnects |
| `GuardOutputEndpointsAgainstMute` | `true` | Auto-unmute Voicemeeter physical outputs (`A1–A5`) if unexpectedly muted while default output is unmuted |
| `OutputEndpointMuteGuardKeywords` | `[]` | Optional substrings for additional physical output endpoints (also useful as a fallback for KS/ASIO or localized names that differ from Windows endpoint labels) |
| `SyncedStrips` / `SyncedBuses` | `[]` | 0-based indices (`0..7`) to sync; empty = pure spike-guard mode |
| `SyncMute` | `true` | One-way mute sync from Windows default render device to synced faders |
| `LimitDbGainTo0` | `false` | Clamp synced Voicemeeter gain ceiling to `0 dB` |
| `LinearVolumeScale` | `false` | Use linear mapping instead of logarithmic loudness curve |
| `DeviceBlacklist` | `["Microsoft Streaming Service Proxy", "Volume", "Xvd"]` | Substrings ignored when switching default device |
| `DeviceWhitelistKeywords` | `[]` | Optional keywords; when non-empty, only matching endpoints are guarded |
| `GitHubRepo` | `""` | Optional `owner/repo` for manual GitHub Release update checks |

## Safety & Privacy

- All data stays 100% local. No telemetry or background network calls.
- GitHub Release update checks only run when manually triggered from the tray menu and only if `GitHubRepo` is configured.
- This project never modifies Voicemeeter XML files or deletes legacy tool installations.

## License

MIT — see [LICENSE](./LICENSE).
