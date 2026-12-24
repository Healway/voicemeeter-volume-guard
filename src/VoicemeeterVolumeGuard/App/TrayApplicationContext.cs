using System.Diagnostics;
using System.Globalization;
using VoicemeeterVolumeGuard.Core.Config;

namespace VoicemeeterVolumeGuard.App;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly GuardEngine _engine;
    private readonly Control _uiControl;
    private readonly PowerEventWindow _powerWindow;
    private readonly ContextMenuStrip _menu;
    private readonly NotifyIcon _notifyIcon;
    private readonly bool _isZh;

    private readonly Icon _iconActive;
    private readonly Icon _iconWarn;
    private readonly Icon _iconPaused;

    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _deviceItem;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly ToolStripMenuItem _ceilingEnableItem;
    private readonly ToolStripMenuItem _ceilingUnlockItem;
    private readonly ToolStripMenuItem[] _ceilingPresetItems;
    private readonly ToolStripMenuItem _audiodgFixItem;

    private static readonly int[] CeilingPresets = [50, 60, 70, 80, 90];

    public TrayApplicationContext(GuardEngine engine)
    {
        _engine = engine;
        _isZh = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

        // Hidden WinForms control guarantees a valid message-loop handle for BeginInvoke
        // regardless of whether SynchronizationContext.Current was installed yet.
        _uiControl = new Control();
        _ = _uiControl.Handle;

        _iconActive = TrayIconFactory.CreateIcon(TrayIconState.Active);
        _iconWarn = TrayIconFactory.CreateIcon(TrayIconState.UnlockedOrWaiting);
        _iconPaused = TrayIconFactory.CreateIcon(TrayIconState.Paused);

        _menu = new ContextMenuStrip();

        _statusItem = new ToolStripMenuItem { Enabled = false };
        _deviceItem = new ToolStripMenuItem { Enabled = false };
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(_deviceItem);
        _menu.Items.Add(new ToolStripSeparator());

        _pauseItem = new ToolStripMenuItem(_isZh ? "暂停防飙升守护" : "Pause Spike Guard", null, (_, _) =>
        {
            _engine.RequestTogglePaused();
        });
        _menu.Items.Add(_pauseItem);

        var ceilingMenu = new ToolStripMenuItem(_isZh ? "硬上限天花板" : "Hard Volume Ceiling");
        _ceilingEnableItem = new ToolStripMenuItem(_isZh ? "启用硬上限" : "Enable Hard Ceiling", null, (_, _) =>
        {
            _engine.RequestToggleHardCeiling();
        });
        _ceilingUnlockItem = new ToolStripMenuItem(_isZh ? "临时解锁（允许到 100%）" : "Temporary Unlock (Allow 100%)", null, (_, _) =>
        {
            _engine.RequestToggleCeilingUnlocked();
        });
        ceilingMenu.DropDownItems.Add(_ceilingEnableItem);
        ceilingMenu.DropDownItems.Add(_ceilingUnlockItem);
        ceilingMenu.DropDownItems.Add(new ToolStripSeparator());

        _ceilingPresetItems = CeilingPresets.Select(preset =>
        {
            var item = new ToolStripMenuItem($"{preset}%", null, (_, _) =>
            {
                _engine.RequestSetHardCeilingPreset(preset);
            });
            ceilingMenu.DropDownItems.Add(item);
            return item;
        }).ToArray();

        _menu.Items.Add(ceilingMenu);

        _audiodgFixItem = new ToolStripMenuItem(
            _isZh ? "防震颤/爆音守护 (audiodg 高优锁单核)" : "Anti-Crackle Guard (audiodg High + Single Core)",
            null,
            (_, _) => _engine.RequestToggleAudiodgCrackleFix());
        _menu.Items.Add(_audiodgFixItem);

        _menu.Items.Add(new ToolStripMenuItem(_isZh ? "重启 Voicemeeter 音频引擎" : "Restart Voicemeeter Audio Engine", null, (_, _) =>
        {
            _engine.RequestManualRestartEngine();
        }));

        _menu.Items.Add(new ToolStripSeparator());

        _menu.Items.Add(new ToolStripMenuItem(_isZh ? "重载配置 (config.json)" : "Reload config.json", null, (_, _) =>
        {
            _engine.RequestReloadConfig();
        }));

        _menu.Items.Add(new ToolStripMenuItem(_isZh ? "导入旧版 VMWV settings.json..." : "Import Legacy VMWV settings.json...", null, (_, _) =>
        {
            ImportLegacyConfig();
        }));

        _menu.Items.Add(new ToolStripMenuItem(_isZh ? "打开配置目录" : "Open Config Folder", null, (_, _) =>
        {
            OpenFolder(_engine.ConfigStore.ConfigDirectory);
        }));

        _menu.Items.Add(new ToolStripMenuItem(_isZh ? "打开日志目录" : "Open Log Folder", null, (_, _) =>
        {
            OpenFolder(Path.GetDirectoryName(_engine.Logger.LogFilePath) ?? ConfigStore.GetDefaultLogDirectory());
        }));

        _menu.Items.Add(new ToolStripMenuItem(_isZh ? "检查更新 (GitHub Release)" : "Check for Updates", null, async (_, _) =>
        {
            var cfg = _engine.CurrentConfigSnapshot;
            var result = await UpdateChecker.CheckLatestReleaseAsync(cfg.GitHubRepo, _isZh);
            if (result.HasUpdate && !string.IsNullOrWhiteSpace(result.ReleaseUrl))
            {
                var answer = MessageBox.Show(result.Message, "Voicemeeter Volume Guard", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (answer == DialogResult.Yes)
                {
                    TryOpenUrl(result.ReleaseUrl);
                }
            }
            else
            {
                MessageBox.Show(result.Message, "Voicemeeter Volume Guard", MessageBoxButtons.OK,
                    result.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
        }));

        _menu.Items.Add(new ToolStripSeparator());

        _menu.Items.Add(new ToolStripMenuItem(_isZh ? "退出" : "Exit", null, (_, _) =>
        {
            ExitThread();
        }));

        _notifyIcon = new NotifyIcon
        {
            Icon = _iconWarn,
            ContextMenuStrip = _menu,
            Visible = true,
            Text = "Voicemeeter Volume Guard"
        };

        _engine.StatusChanged += OnStatusChanged;
        _engine.LegacyImportCompleted += OnLegacyImportCompleted;
        _powerWindow = new PowerEventWindow(() => _engine.NotifySystemResume());

        ApplySnapshotToUi(_engine.LatestStatus);
        _engine.Start();
    }

    private void OnStatusChanged(GuardStatusSnapshot snapshot)
    {
        PostToUi(() => ApplySnapshotToUi(snapshot));
    }

    private void OnLegacyImportCompleted(bool ok, string payload)
    {
        PostToUi(() =>
        {
            if (ok)
            {
                var parts = payload.Split('|');
                var initial = parts.Length > 0 ? parts[0] : "?";
                var hasFaders = parts.Length > 1 && parts[1] == "1";
                MessageBox.Show(
                    _isZh
                        ? $"已导入旧版配置（初始音量 {initial}，推子同步 {(hasFaders ? "已启用" : "纯防飙升")}）。"
                        : $"Legacy settings imported (initial volume {initial}, fader sync {(hasFaders ? "enabled" : "off")}).",
                    "Voicemeeter Volume Guard",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            else
            {
                MessageBox.Show(
                    _isZh ? $"导入失败：{payload}" : $"Import failed: {payload}",
                    "Voicemeeter Volume Guard",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        });
    }

    private void PostToUi(Action action)
    {
        try
        {
            if (_uiControl.IsDisposed || !_uiControl.IsHandleCreated) return;
            _uiControl.BeginInvoke(action);
        }
        catch
        {
            // Ignore shutdown races when control handle is tearing down.
        }
    }

    private void ApplySnapshotToUi(GuardStatusSnapshot s)
    {
        var modeText = s.IsPaused
            ? (_isZh ? "已暂停" : "Paused")
            : s.CeilingTemporarilyUnlocked
                ? (_isZh ? "已临时解锁" : "Unlocked")
                : (_isZh ? "守护中" : "Guarding");

        var vmText = s.VoicemeeterConnected ? "VM: OK" : (_isZh ? "VM: 等待" : "VM: Wait");
        var audiodgText = s.AudiodgState switch
        {
            AudiodgGuardState.Applied => _isZh ? $"锁核C{s.AudiodgCpuCoreIndex}" : $"Core{s.AudiodgCpuCoreIndex}",
            AudiodgGuardState.AccessDenied => _isZh ? "锁核需提权" : "Cap:Admin",
            AudiodgGuardState.NotRunning => _isZh ? "锁核待机" : "DG:Wait",
            AudiodgGuardState.Disabled => _isZh ? "锁核关" : "DG:Off",
            _ => _isZh ? "锁核异常" : "DG:Err"
        };
        var ceilingText = !s.EnableHardCeiling
            ? (_isZh ? "无上限" : "No cap")
            : s.CeilingTemporarilyUnlocked
                ? (_isZh ? $"{s.HardCeilingPercent}%(已解锁)" : $"{s.HardCeilingPercent}%(unlocked)")
                : $"{s.HardCeilingPercent}%";

        _statusItem.Text = _isZh
            ? $"{modeText} | 音量 {s.CurrentVolumePercent}% (记忆 {s.LastSafeVolumePercent}%) | 上限 {ceilingText} | 已拦 {s.BlockedSpikeCount} | {audiodgText} | {vmText}"
            : $"{modeText} | Vol {s.CurrentVolumePercent}% (Safe {s.LastSafeVolumePercent}%) | Cap {ceilingText} | Blocked {s.BlockedSpikeCount} | {audiodgText} | {vmText}";

        var devLabel = string.IsNullOrWhiteSpace(s.DeviceName) ? (_isZh ? "未检测到" : "None") : s.DeviceName;
        var guardLabel = s.DeviceGuarded ? (_isZh ? "守护" : "guarded") : (_isZh ? "忽略" : "ignored");
        _deviceItem.Text = $"{devLabel} ({guardLabel})";

        _pauseItem.Checked = s.IsPaused;
        _audiodgFixItem.Checked = s.EnableAudiodgCrackleFix;
        _ceilingEnableItem.Checked = s.EnableHardCeiling;
        _ceilingUnlockItem.Checked = s.CeilingTemporarilyUnlocked;
        _ceilingUnlockItem.Enabled = s.EnableHardCeiling;

        for (var i = 0; i < CeilingPresets.Length; i++)
        {
            _ceilingPresetItems[i].Checked = s.EnableHardCeiling && s.HardCeilingPercent == CeilingPresets[i];
        }

        _notifyIcon.Icon = s.IsPaused
            ? _iconPaused
            : (!s.VoicemeeterConnected || s.CeilingTemporarilyUnlocked)
                ? _iconWarn
                : _iconActive;

        // NotifyIcon.Text limit is 63 chars on older shells; truncate safely.
        var tooltip = $"VM Volume Guard: {modeText} {s.CurrentVolumePercent}% (cap {ceilingText})";
        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
    }

    private void ImportLegacyConfig()
    {
        using var dialog = new OpenFileDialog
        {
            Title = _isZh ? "选择旧版 Voicemeeter Windows Volume 的 settings.json" : "Select legacy settings.json",
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog() != DialogResult.OK) return;

        // Serialized through GuardEngine worker thread to prevent concurrent config.json races.
        _engine.RequestImportLegacyConfig(dialog.FileName);
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch errors.
        }
    }

    private static void TryOpenUrl(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
            {
                Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
            }
        }
        catch
        {
            // Ignore shell launch errors.
        }
    }

    protected override void ExitThreadCore()
    {
        _engine.StatusChanged -= OnStatusChanged;
        _engine.LegacyImportCompleted -= OnLegacyImportCompleted;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _powerWindow.Dispose();
        _engine.Dispose();

        _iconActive.Dispose();
        _iconWarn.Dispose();
        _iconPaused.Dispose();
        _uiControl.Dispose();

        base.ExitThreadCore();
    }
}
