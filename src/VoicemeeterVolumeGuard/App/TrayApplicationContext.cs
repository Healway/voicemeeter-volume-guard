using System.Diagnostics;
using VoicemeeterVolumeGuard.Core.Config;

namespace VoicemeeterVolumeGuard.App;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly GuardEngine _engine;
    private readonly Control _uiControl;
    private readonly PowerEventWindow _powerWindow;
    private readonly ContextMenuStrip _menu;
    private readonly NotifyIcon _notifyIcon;

    private readonly Icon _iconActive;
    private readonly Icon _iconWarn;
    private readonly Icon _iconPaused;

    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _deviceItem;
    private readonly ToolStripMenuItem _openSettingsItem;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly ToolStripMenuItem _rememberRestoreItem;
    private readonly ToolStripMenuItem _ceilingMenu;
    private readonly ToolStripMenuItem _ceilingEnableItem;
    private readonly ToolStripMenuItem _ceilingUnlockItem;
    private readonly ToolStripMenuItem[] _ceilingPresetItems;
    private readonly ToolStripMenuItem _audiodgFixItem;
    private readonly ToolStripMenuItem _guardOutputMuteItem;
    private readonly ToolStripMenuItem _restartEngineItem;
    private readonly ToolStripMenuItem _languageMenu;
    private readonly ToolStripMenuItem _langAutoItem;
    private readonly ToolStripMenuItem _langZhItem;
    private readonly ToolStripMenuItem _langEnItem;
    private readonly ToolStripMenuItem _reloadItem;
    private readonly ToolStripMenuItem _importItem;
    private readonly ToolStripMenuItem _openConfigItem;
    private readonly ToolStripMenuItem _openLogItem;
    private readonly ToolStripMenuItem _checkUpdatesItem;
    private readonly ToolStripMenuItem _exitItem;

    private static readonly int[] CeilingPresets = [50, 60, 70, 80, 90];
    private SettingsForm? _settingsForm;
    private string _activeLanguage;

    public TrayApplicationContext(GuardEngine engine)
    {
        _engine = engine;
        _activeLanguage = GuardConfig.NormalizeLanguage(_engine.CurrentConfigSnapshot.Language);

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

        _openSettingsItem = new ToolStripMenuItem(string.Empty, null, (_, _) => ShowSettingsWindow())
        {
            Font = new Font(SystemFonts.MenuFont ?? SystemFonts.DefaultFont, FontStyle.Bold)
        };
        _menu.Items.Add(_openSettingsItem);
        _menu.Items.Add(new ToolStripSeparator());

        _pauseItem = new ToolStripMenuItem(string.Empty, null, (_, _) => _engine.RequestTogglePaused());
        _menu.Items.Add(_pauseItem);

        _rememberRestoreItem = new ToolStripMenuItem(string.Empty, null, (_, _) => _engine.RequestToggleRememberAndRestoreVolume());
        _menu.Items.Add(_rememberRestoreItem);

        _ceilingMenu = new ToolStripMenuItem();
        _ceilingEnableItem = new ToolStripMenuItem(string.Empty, null, (_, _) => _engine.RequestToggleHardCeiling());
        _ceilingUnlockItem = new ToolStripMenuItem(string.Empty, null, (_, _) => _engine.RequestToggleCeilingUnlocked());
        _ceilingMenu.DropDownItems.Add(_ceilingEnableItem);
        _ceilingMenu.DropDownItems.Add(_ceilingUnlockItem);
        _ceilingMenu.DropDownItems.Add(new ToolStripSeparator());

        _ceilingPresetItems = CeilingPresets.Select(preset =>
        {
            var item = new ToolStripMenuItem($"{preset}%", null, (_, _) => _engine.RequestSetHardCeilingPreset(preset));
            _ceilingMenu.DropDownItems.Add(item);
            return item;
        }).ToArray();
        _menu.Items.Add(_ceilingMenu);

        _audiodgFixItem = new ToolStripMenuItem(string.Empty, null, (_, _) => _engine.RequestToggleAudiodgCrackleFix());
        _menu.Items.Add(_audiodgFixItem);

        _guardOutputMuteItem = new ToolStripMenuItem(string.Empty, null, (_, _) => _engine.RequestToggleGuardOutputEndpointsAgainstMute());
        _menu.Items.Add(_guardOutputMuteItem);

        _restartEngineItem = new ToolStripMenuItem(string.Empty, null, (_, _) => _engine.RequestManualRestartEngine());
        _menu.Items.Add(_restartEngineItem);

        _menu.Items.Add(new ToolStripSeparator());

        _languageMenu = new ToolStripMenuItem();
        _langAutoItem = new ToolStripMenuItem(string.Empty, null, (_, _) => _engine.RequestSetLanguage("auto"));
        _langZhItem = new ToolStripMenuItem(string.Empty, null, (_, _) => _engine.RequestSetLanguage("zh-CN"));
        _langEnItem = new ToolStripMenuItem(string.Empty, null, (_, _) => _engine.RequestSetLanguage("en-US"));
        _languageMenu.DropDownItems.Add(_langAutoItem);
        _languageMenu.DropDownItems.Add(_langZhItem);
        _languageMenu.DropDownItems.Add(_langEnItem);
        _menu.Items.Add(_languageMenu);

        _reloadItem = new ToolStripMenuItem(string.Empty, null, (_, _) => _engine.RequestReloadConfig());
        _menu.Items.Add(_reloadItem);

        _importItem = new ToolStripMenuItem(string.Empty, null, (_, _) => ImportLegacyConfig());
        _menu.Items.Add(_importItem);

        _openConfigItem = new ToolStripMenuItem(string.Empty, null, (_, _) => OpenFolder(_engine.ConfigStore.ConfigDirectory));
        _menu.Items.Add(_openConfigItem);

        _openLogItem = new ToolStripMenuItem(string.Empty, null, (_, _) =>
            OpenFolder(Path.GetDirectoryName(_engine.Logger.LogFilePath) ?? ConfigStore.GetDefaultLogDirectory()));
        _menu.Items.Add(_openLogItem);

        _checkUpdatesItem = new ToolStripMenuItem(string.Empty, null, async (_, _) =>
        {
            var cfg = _engine.CurrentConfigSnapshot;
            var ui = UiStrings.For(cfg.Language);
            var result = await UpdateChecker.CheckLatestReleaseAsync(cfg.GitHubRepo, ui.IsZh);
            if (result.HasUpdate && !string.IsNullOrWhiteSpace(result.ReleaseUrl))
            {
                var answer = MessageBox.Show(result.Message, ui.AppTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (answer == DialogResult.Yes)
                {
                    TryOpenUrl(result.ReleaseUrl);
                }
            }
            else
            {
                MessageBox.Show(result.Message, ui.AppTitle, MessageBoxButtons.OK,
                    result.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
        });
        _menu.Items.Add(_checkUpdatesItem);

        _menu.Items.Add(new ToolStripSeparator());

        _exitItem = new ToolStripMenuItem(string.Empty, null, (_, _) => ExitThread());
        _menu.Items.Add(_exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _iconWarn,
            ContextMenuStrip = _menu,
            Visible = true,
            Text = "Voicemeeter Volume Guard"
        };
        _notifyIcon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ShowSettingsWindow();
            }
        };

        _engine.StatusChanged += OnStatusChanged;
        _engine.LegacyImportCompleted += OnLegacyImportCompleted;
        _powerWindow = new PowerEventWindow(
            onResume: () => _engine.NotifySystemResume(),
            onDisplayWake: () => _engine.NotifyDisplayWake(),
            onWarning: msg => _engine.Logger.Warn(msg));

        ApplyLanguageTexts(_activeLanguage);
        ApplySnapshotToUi(_engine.LatestStatus);
        _engine.Start();
    }

    public void ShowSettingsFromExternalSignal()
    {
        PostToUi(ShowSettingsWindow);
    }

    private void ShowSettingsWindow()
    {
        if (_settingsForm is { IsDisposed: false })
        {
            if (_settingsForm.WindowState == FormWindowState.Minimized)
            {
                _settingsForm.WindowState = FormWindowState.Normal;
            }
            _settingsForm.Show();
            _settingsForm.Activate();
            _settingsForm.BringToFront();
            return;
        }

        _settingsForm = new SettingsForm(
            _engine.CurrentConfigSnapshot,
            _engine.LatestStatus,
            _iconActive,
            onSave: cfg => _engine.RequestSaveFullConfig(cfg),
            onRestartEngine: () => _engine.RequestManualRestartEngine(),
            onOpenLogs: () => OpenFolder(Path.GetDirectoryName(_engine.Logger.LogFilePath) ?? ConfigStore.GetDefaultLogDirectory()),
            onLanguageChanged: lang => _engine.RequestSetLanguage(lang));
        _settingsForm.FormClosed += (_, _) =>
        {
            _settingsForm?.Dispose();
            _settingsForm = null;
        };
        _settingsForm.Show();
        _settingsForm.Activate();
    }

    private void OnStatusChanged(GuardStatusSnapshot snapshot)
    {
        PostToUi(() => ApplySnapshotToUi(snapshot));
    }

    private void OnLegacyImportCompleted(bool ok, string payload)
    {
        PostToUi(() =>
        {
            var ui = UiStrings.For(_activeLanguage);
            if (ok)
            {
                var parts = payload.Split('|');
                var initial = parts.Length > 0 ? parts[0] : "?";
                var hasFaders = parts.Length > 1 && parts[1] == "1";
                var msg = ui.IsZh
                    ? $"已导入旧版配置（初始音量 {initial}，推子同步 {(hasFaders ? "已启用" : "纯防飙升")}）。"
                    : $"Legacy settings imported (initial volume {initial}, fader sync {(hasFaders ? "enabled" : "off")}).";
                MessageBox.Show(msg, ui.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                var msg = ui.IsZh ? $"导入失败：{payload}" : $"Import failed: {payload}";
                MessageBox.Show(msg, ui.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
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

    private void ApplyLanguageTexts(string language)
    {
        var ui = UiStrings.For(language);
        _openSettingsItem.Text = ui.OpenSettingsMenu;
        _pauseItem.Text = ui.PauseGuardMenu;
        _rememberRestoreItem.Text = ui.RememberRestoreMenu;
        _ceilingMenu.Text = ui.HardCeilingMenu;
        _ceilingEnableItem.Text = ui.HardCeilingEnableMenu;
        _ceilingUnlockItem.Text = ui.HardCeilingUnlockMenu;
        _audiodgFixItem.Text = ui.AntiCrackleMenu;
        _guardOutputMuteItem.Text = ui.GuardOutputMuteMenu;
        _restartEngineItem.Text = ui.RestartEngineMenu;
        _languageMenu.Text = ui.LanguageMenu;
        _langAutoItem.Text = ui.LanguageAuto;
        _langZhItem.Text = ui.LanguageZh;
        _langEnItem.Text = ui.LanguageEn;
        _reloadItem.Text = ui.ReloadConfigMenu;
        _importItem.Text = ui.ImportLegacyMenu;
        _openConfigItem.Text = ui.OpenConfigFolderMenu;
        _openLogItem.Text = ui.OpenLogFolderMenu;
        _checkUpdatesItem.Text = ui.CheckUpdatesMenu;
        _exitItem.Text = ui.ExitMenu;

        var norm = GuardConfig.NormalizeLanguage(language);
        _langAutoItem.Checked = norm == "auto";
        _langZhItem.Checked = norm == "zh-CN";
        _langEnItem.Checked = norm == "en-US";
    }

    private void ApplySnapshotToUi(GuardStatusSnapshot s)
    {
        var normalizedLang = GuardConfig.NormalizeLanguage(s.Language);
        if (!string.Equals(normalizedLang, _activeLanguage, StringComparison.Ordinal))
        {
            _activeLanguage = normalizedLang;
            ApplyLanguageTexts(_activeLanguage);
            _settingsForm?.SyncLanguage(_activeLanguage);
        }

        var ui = UiStrings.For(_activeLanguage);
        var modeText = s.IsPaused
            ? ui.ModePaused
            : s.CeilingTemporarilyUnlocked
                ? ui.ModeUnlocked
                : ui.ModeGuarding;

        var vmText = s.VoicemeeterConnected ? ui.VmOk : ui.VmWait;
        var audiodgText = s.AudiodgState switch
        {
            AudiodgGuardState.Applied => string.Format(ui.AudiodgAppliedFormat, s.AudiodgCpuCoreIndex),
            AudiodgGuardState.AccessDenied => ui.AudiodgAccessDenied,
            AudiodgGuardState.NotRunning => ui.AudiodgNotRunning,
            AudiodgGuardState.Disabled => ui.AudiodgDisabled,
            _ => ui.AudiodgError
        };
        var ceilingText = !s.EnableHardCeiling
            ? ui.NoCap
            : s.CeilingTemporarilyUnlocked
                ? $"{s.HardCeilingPercent}%({ui.UnlockedSuffix})"
                : $"{s.HardCeilingPercent}%";

        _statusItem.Text = string.Format(
            ui.StatusMenuFormat,
            modeText,
            s.CurrentVolumePercent,
            s.LastSafeVolumePercent,
            ceilingText,
            s.BlockedSpikeCount,
            audiodgText,
            vmText);

        var devLabel = string.IsNullOrWhiteSpace(s.DeviceName) ? ui.NoDevice : s.DeviceName;
        var safeDevLabel = devLabel.Replace("&", "&&");
        var guardLabel = s.DeviceGuarded ? ui.GuardedLabel : ui.IgnoredLabel;
        _deviceItem.Text = $"{safeDevLabel} ({guardLabel})";

        _pauseItem.Checked = s.IsPaused;
        _rememberRestoreItem.Checked = s.RememberVolume && s.ApplyInitialVolumeOnStartup;
        _audiodgFixItem.Checked = s.EnableAudiodgCrackleFix;
        _guardOutputMuteItem.Checked = s.GuardOutputEndpointsAgainstMute;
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
        var tooltip = ui.IsZh
            ? $"VM 音量守护: {modeText} {s.CurrentVolumePercent}% (上限 {ceilingText})"
            : $"VM Volume Guard: {modeText} {s.CurrentVolumePercent}% (cap {ceilingText})";
        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;

        _settingsForm?.UpdateStatus(s);
    }

    private void ImportLegacyConfig()
    {
        var ui = UiStrings.For(_activeLanguage);
        using var dialog = new OpenFileDialog
        {
            Title = ui.IsZh ? "选择旧版 settings.json" : "Select legacy settings.json",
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

        var form = _settingsForm;
        _settingsForm = null;
        if (form is { IsDisposed: false })
        {
            form.Close();
            if (!form.IsDisposed)
            {
                form.Dispose();
            }
        }

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        var boldFont = _openSettingsItem.Font;
        _menu.Dispose();
        boldFont?.Dispose();
        _powerWindow.Dispose();
        _engine.Dispose();

        _iconActive.Dispose();
        _iconWarn.Dispose();
        _iconPaused.Dispose();
        _uiControl.Dispose();

        base.ExitThreadCore();
    }
}
