using System.Drawing;
using VoicemeeterVolumeGuard.Core.Config;

namespace VoicemeeterVolumeGuard.App;

internal sealed class SettingsForm : Form
{
    private readonly Action<GuardConfig> _onSave;
    private readonly Action _onRestartEngine;
    private readonly Action _onOpenLogs;
    private readonly Action<string> _onLanguageChanged;

    private GuardConfig _workingConfig;
    private GuardStatusSnapshot _latestSnapshot;

    private readonly GroupBox _statusGroup;
    private readonly Label _statusLabel;

    private readonly GroupBox _coreGroup;
    private readonly CheckBox _chkSpikeGuard;
    private readonly CheckBox _chkRememberRestore;
    private readonly Label _lblFallback;
    private readonly NumericUpDown _numFallback;
    private readonly CheckBox _chkHardCeiling;
    private readonly Label _lblCeiling;
    private readonly NumericUpDown _numCeiling;
    private readonly CheckBox _chkAudiodg;
    private readonly Label _lblCore;
    private readonly NumericUpDown _numCore;

    private readonly GroupBox _engineGroup;
    private readonly CheckBox _chkRestartLaunch;
    private readonly CheckBox _chkRestartResume;
    private readonly CheckBox _chkRestartDisplayOrDevice;
    private readonly CheckBox _chkGuardOutputMute;
    private readonly Label _lblFaderHint;
    private readonly CheckBox[] _chkStrips = new CheckBox[8];
    private readonly CheckBox[] _chkBuses = new CheckBox[8];
    private readonly CheckBox _chkSyncMute;
    private readonly CheckBox _chkLimit0Db;

    private readonly Label _lblLang;
    private readonly ComboBox _cmbLang;
    private readonly Button _btnRestart;
    private readonly Button _btnLogs;
    private readonly Button _btnSave;
    private readonly Button _btnClose;
    private readonly Label _lblSavedFeedback;

    private static readonly Size BaseClientSize = new(770, 622);

    private bool _suppressLanguageEvent;
    private bool _initialDisplayOrDeviceChecked;
    private Font? _ownedFont;
    private readonly Icon? _ownedIcon;
    private readonly Panel _scrollHost;
    private readonly TableLayoutPanel _root;

    public SettingsForm(
        GuardConfig config,
        GuardStatusSnapshot snapshot,
        Icon appIcon,
        Action<GuardConfig> onSave,
        Action onRestartEngine,
        Action onOpenLogs,
        Action<string> onLanguageChanged)
    {
        _workingConfig = config.Clone();
        _latestSnapshot = snapshot;
        _onSave = onSave;
        _onRestartEngine = onRestartEngine;
        _onOpenLogs = onOpenLogs;
        _onLanguageChanged = onLanguageChanged;

        SuspendLayout();

        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        _ownedIcon = (Icon)appIcon.Clone();
        Icon = _ownedIcon;
        ClientSize = BaseClientSize;
        Padding = new Padding(12);

        _scrollHost = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = false
        };
        Controls.Add(_scrollHost);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4
        };
        _root = root;
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _scrollHost.Controls.Add(root);

        // 1. Live status group
        _statusGroup = new GroupBox
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(10, 8, 10, 10)
        };
        _statusLabel = new Label
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            UseMnemonic = false,
            MaximumSize = new Size(710, 0),
            Margin = new Padding(0, 2, 0, 2)
        };
        _statusGroup.Controls.Add(_statusLabel);
        root.Controls.Add(_statusGroup, 0, 0);

        // 2. Core protection group
        _coreGroup = new GroupBox
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(10, 8, 10, 10),
            Margin = new Padding(0, 8, 0, 0)
        };
        var coreLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 3
        };
        coreLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        coreLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        coreLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _chkSpikeGuard = new CheckBox { AutoSize = true, Margin = new Padding(0, 4, 6, 4) };
        coreLayout.Controls.Add(_chkSpikeGuard, 0, 0);
        coreLayout.SetColumnSpan(_chkSpikeGuard, 3);

        _chkRememberRestore = new CheckBox { AutoSize = true, Margin = new Padding(0, 4, 6, 4) };
        _lblFallback = new Label { AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(6, 7, 4, 4) };
        _numFallback = new NumericUpDown { Minimum = 0, Maximum = 100, Width = 62, Margin = new Padding(0, 4, 0, 4) };
        coreLayout.Controls.Add(_chkRememberRestore, 0, 1);
        coreLayout.Controls.Add(_lblFallback, 1, 1);
        coreLayout.Controls.Add(_numFallback, 2, 1);

        _chkHardCeiling = new CheckBox { AutoSize = true, Margin = new Padding(0, 4, 6, 4) };
        _lblCeiling = new Label { AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(6, 7, 4, 4) };
        _numCeiling = new NumericUpDown { Minimum = 10, Maximum = 100, Width = 62, Margin = new Padding(0, 4, 0, 4) };
        coreLayout.Controls.Add(_chkHardCeiling, 0, 2);
        coreLayout.Controls.Add(_lblCeiling, 1, 2);
        coreLayout.Controls.Add(_numCeiling, 2, 2);

        _chkAudiodg = new CheckBox { AutoSize = true, Margin = new Padding(0, 4, 6, 4) };
        _lblCore = new Label { AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(6, 7, 4, 4) };
        var maxCore = Math.Max(0, Math.Min(63, Environment.ProcessorCount - 1));
        _numCore = new NumericUpDown { Minimum = 0, Maximum = maxCore, Width = 62, Margin = new Padding(0, 4, 0, 4) };
        coreLayout.Controls.Add(_chkAudiodg, 0, 3);
        coreLayout.Controls.Add(_lblCore, 1, 3);
        coreLayout.Controls.Add(_numCore, 2, 3);

        _coreGroup.Controls.Add(coreLayout);
        root.Controls.Add(_coreGroup, 0, 1);

        // 3. Engine & optional fader sync group
        _engineGroup = new GroupBox
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(10, 8, 10, 10),
            Margin = new Padding(0, 8, 0, 0)
        };
        var engLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            AutoSize = true
        };

        _chkRestartLaunch = new CheckBox { AutoSize = true, Margin = new Padding(0, 2, 0, 3) };
        _chkRestartResume = new CheckBox { AutoSize = true, Margin = new Padding(0, 2, 0, 3) };
        _chkRestartDisplayOrDevice = new CheckBox { AutoSize = true, Margin = new Padding(0, 2, 0, 3) };
        _chkGuardOutputMute = new CheckBox { AutoSize = true, Margin = new Padding(0, 2, 0, 5) };
        _lblFaderHint = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(0, 2, 0, 5) };

        var stripsRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 2) };
        for (var i = 0; i < 8; i++)
        {
            _chkStrips[i] = new CheckBox { Text = $"Strip {i}", AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
            stripsRow.Controls.Add(_chkStrips[i]);
        }

        var busesRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 4) };
        for (var i = 0; i < 8; i++)
        {
            _chkBuses[i] = new CheckBox { Text = $"Bus {i}", AutoSize = true, Margin = new Padding(0, 0, 11, 0) };
            busesRow.Controls.Add(_chkBuses[i]);
        }

        var optRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 4, 0, 0) };
        _chkSyncMute = new CheckBox { AutoSize = true, Margin = new Padding(0, 0, 18, 0) };
        _chkLimit0Db = new CheckBox { AutoSize = true };
        optRow.Controls.Add(_chkSyncMute);
        optRow.Controls.Add(_chkLimit0Db);

        engLayout.Controls.Add(_chkRestartLaunch);
        engLayout.Controls.Add(_chkRestartResume);
        engLayout.Controls.Add(_chkRestartDisplayOrDevice);
        engLayout.Controls.Add(_chkGuardOutputMute);
        engLayout.Controls.Add(_lblFaderHint);
        engLayout.Controls.Add(stripsRow);
        engLayout.Controls.Add(busesRow);
        engLayout.Controls.Add(optRow);
        _engineGroup.Controls.Add(engLayout);
        root.Controls.Add(_engineGroup, 0, 2);

        // 4. Bottom action bar
        var bottom = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            ColumnCount = 2,
            AutoSize = true,
            Margin = new Padding(0, 10, 0, 0)
        };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var leftBar = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Left };
        _lblLang = new Label { AutoSize = true, Margin = new Padding(0, 6, 6, 0) };
        _cmbLang = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 148 };
        _lblSavedFeedback = new Label { AutoSize = true, ForeColor = Color.FromArgb(22, 163, 74), Margin = new Padding(10, 6, 0, 0) };
        leftBar.Controls.Add(_lblLang);
        leftBar.Controls.Add(_cmbLang);
        leftBar.Controls.Add(_lblSavedFeedback);

        var rightBar = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right };
        _btnRestart = new Button { AutoSize = true, Padding = new Padding(6, 2, 6, 2) };
        _btnLogs = new Button { AutoSize = true, Padding = new Padding(6, 2, 6, 2) };
        _btnSave = new Button { AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
        _btnClose = new Button { AutoSize = true, Padding = new Padding(6, 2, 6, 2) };
        rightBar.Controls.Add(_btnRestart);
        rightBar.Controls.Add(_btnLogs);
        rightBar.Controls.Add(_btnSave);
        rightBar.Controls.Add(_btnClose);

        bottom.Controls.Add(leftBar, 0, 0);
        bottom.Controls.Add(rightBar, 1, 0);
        root.Controls.Add(bottom, 0, 3);

        // Wire events
        _chkHardCeiling.CheckedChanged += (_, _) => _numCeiling.Enabled = _chkHardCeiling.Checked;
        _chkAudiodg.CheckedChanged += (_, _) => _numCore.Enabled = _chkAudiodg.Checked;
        _cmbLang.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressLanguageEvent) return;
            var code = GetSelectedLanguageCode();
            _workingConfig.Language = code;
            ApplyLanguage(code);
            _onLanguageChanged(code);
        };
        _btnRestart.Click += (_, _) => _onRestartEngine();
        _btnLogs.Click += (_, _) => _onOpenLogs();
        _btnSave.Click += (_, _) => SaveCurrentSettings();
        _btnClose.Click += (_, _) => Close();

        ResumeLayout(false);
        PerformLayout();

        LoadConfigIntoControls(_workingConfig);
        ApplyLanguage(_workingConfig.Language);
        UpdateStatus(_latestSnapshot);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        AdjustLayoutForCurrentDpi();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        AdjustLayoutForCurrentDpi();
    }

    private void AdjustLayoutForCurrentDpi()
    {
        // Never force premature Handle creation during constructor initialization.
        if (!IsHandleCreated) return;

        var scale = Math.Max(0.5f, DeviceDpi / 96f);
        var desiredClientW = (int)Math.Round(BaseClientSize.Width * scale);
        var desiredClientH = (int)Math.Round(BaseClientSize.Height * scale);
        var frameW = Math.Max(0, Width - ClientSize.Width);
        var frameH = Math.Max(0, Height - ClientSize.Height);
        var desiredOuterW = desiredClientW + frameW;
        var desiredOuterH = desiredClientH + frameH;

        var work = Screen.FromControl(this).WorkingArea;
        var maxOuterW = (int)(work.Width * 0.92);
        var maxOuterH = (int)(work.Height * 0.92);
        var targetOuterW = Math.Min(desiredOuterW, maxOuterW);
        var targetOuterH = Math.Min(desiredOuterH, maxOuterH);
        var clamped = desiredOuterW > maxOuterW || desiredOuterH > maxOuterH;

        if (Width != targetOuterW || Height != targetOuterH)
        {
            Size = new Size(targetOuterW, targetOuterH);
        }

        _scrollHost.AutoScroll = clamped;
        if (clamped)
        {
            var innerW = Math.Max(100, desiredClientW - Padding.Horizontal);
            var innerH = Math.Max(100, desiredClientH - Padding.Vertical);
            _root.Dock = DockStyle.None;
            _root.AutoSize = false;
            _root.Location = Point.Empty;
            _root.Size = new Size(innerW, innerH);
        }
        else
        {
            _root.Dock = DockStyle.Fill;
        }

        // Compute wrap width strictly after clamping so status text never clips horizontally.
        var scrollbarMargin = clamped ? SystemInformation.VerticalScrollBarWidth : 0;
        var effectiveWidth = Math.Min(ClientSize.Width, desiredClientW) - scrollbarMargin;
        var maxLabelWidth = Math.Max(200, effectiveWidth - Padding.Horizontal - (int)Math.Round(44 * scale));
        _statusLabel.MaximumSize = new Size(maxLabelWidth, 0);
    }

    public void UpdateStatus(GuardStatusSnapshot snapshot)
    {
        _latestSnapshot = snapshot;
        var ui = UiStrings.For(_workingConfig.Language);

        var modeText = snapshot.IsPaused
            ? ui.ModePaused
            : snapshot.CeilingTemporarilyUnlocked
                ? ui.ModeUnlocked
                : ui.ModeGuarding;

        var devLabel = string.IsNullOrWhiteSpace(snapshot.DeviceName) ? ui.NoDevice : snapshot.DeviceName;
        var guardLabel = snapshot.DeviceGuarded ? ui.GuardedLabel : ui.IgnoredLabel;
        var audiodgText = snapshot.AudiodgState switch
        {
            AudiodgGuardState.Applied => string.Format(ui.AudiodgAppliedFormat, snapshot.AudiodgCpuCoreIndex),
            AudiodgGuardState.AccessDenied => ui.AudiodgAccessDenied,
            AudiodgGuardState.NotRunning => ui.AudiodgNotRunning,
            AudiodgGuardState.Disabled => ui.AudiodgDisabled,
            _ => ui.AudiodgError
        };
        var vmText = snapshot.VoicemeeterConnected ? ui.VmOk : ui.VmWait;

        _statusLabel.Text = string.Format(
            ui.StatusDetailFormat,
            modeText,
            snapshot.CurrentVolumePercent,
            snapshot.LastSafeVolumePercent,
            snapshot.BlockedSpikeCount,
            devLabel,
            guardLabel,
            audiodgText,
            vmText);
    }

    public void SyncLanguage(string language)
    {
        _workingConfig.Language = GuardConfig.NormalizeLanguage(language);
        ApplyLanguage(_workingConfig.Language);
    }

    private void LoadConfigIntoControls(GuardConfig cfg)
    {
        _chkSpikeGuard.Checked = cfg.EnableSpikeGuard;
        _chkRememberRestore.Checked = cfg.RememberVolume && cfg.ApplyInitialVolumeOnStartup;
        _numFallback.Value = Math.Clamp(cfg.InitialVolumePercent, 0, 100);
        _chkHardCeiling.Checked = cfg.EnableHardCeiling;
        _numCeiling.Value = Math.Clamp(cfg.HardCeilingPercent, 10, 100);
        _numCeiling.Enabled = _chkHardCeiling.Checked;
        _chkAudiodg.Checked = cfg.EnableAudiodgCrackleFix;
        _numCore.Value = Math.Clamp(cfg.AudiodgCpuCoreIndex, (int)_numCore.Minimum, (int)_numCore.Maximum);
        _numCore.Enabled = _chkAudiodg.Checked;

        _chkRestartLaunch.Checked = cfg.RestartAudioEngineOnAppLaunch;
        _chkRestartResume.Checked = cfg.RestartAudioEngineOnResume;
        _initialDisplayOrDeviceChecked = cfg.RestartAudioEngineOnDisplayWake || cfg.RestartAudioEngineOnAudioDeviceReconnect;
        _chkRestartDisplayOrDevice.Checked = _initialDisplayOrDeviceChecked;
        _chkGuardOutputMute.Checked = cfg.GuardOutputEndpointsAgainstMute;

        for (var i = 0; i < 8; i++)
        {
            _chkStrips[i].Checked = cfg.SyncedStrips.Contains(i);
            _chkBuses[i].Checked = cfg.SyncedBuses.Contains(i);
        }

        _chkSyncMute.Checked = cfg.SyncMute;
        _chkLimit0Db.Checked = cfg.LimitDbGainTo0;
    }

    private void ApplyLanguage(string language)
    {
        var ui = UiStrings.For(language);
        var fontFamily = ui.IsZh ? "Microsoft YaHei UI" : "Segoe UI";
        var targetFont = new Font(fontFamily, 9f, FontStyle.Regular);
        var prevOwned = _ownedFont;
        _ownedFont = targetFont;
        Font = targetFont;
        prevOwned?.Dispose();

        Text = ui.SettingsTitle;
        _statusGroup.Text = ui.StatusGroupTitle;
        _coreGroup.Text = ui.CoreGroupTitle;
        _chkSpikeGuard.Text = ui.SpikeGuardCheck;
        _chkRememberRestore.Text = ui.RememberRestoreCheck;
        _lblFallback.Text = ui.FallbackVolumeLabel;
        _chkHardCeiling.Text = ui.HardCeilingCheck;
        _lblCeiling.Text = ui.HardCeilingLabel;
        _chkAudiodg.Text = ui.AudiodgCheck;
        _lblCore.Text = ui.AudiodgCoreLabel;
        _engineGroup.Text = ui.EngineGroupTitle;
        _chkRestartLaunch.Text = ui.RestartOnLaunchCheck;
        _chkRestartResume.Text = ui.RestartOnResumeCheck;
        _chkRestartDisplayOrDevice.Text = ui.RestartOnDisplayOrDeviceCheck;
        _chkGuardOutputMute.Text = ui.GuardOutputMuteCheck;
        _lblFaderHint.Text = ui.FaderSyncHint;
        _chkSyncMute.Text = ui.SyncMuteCheck;
        _chkLimit0Db.Text = ui.Limit0DbCheck;
        _lblLang.Text = ui.LanguageLabel;
        _btnRestart.Text = ui.BtnRestartEngine;
        _btnLogs.Text = ui.BtnOpenLogs;
        _btnSave.Text = ui.BtnSaveApply;
        _btnClose.Text = ui.BtnClose;

        _suppressLanguageEvent = true;
        try
        {
            _cmbLang.Items.Clear();
            _cmbLang.Items.Add(ui.LanguageAuto);
            _cmbLang.Items.Add(ui.LanguageZh);
            _cmbLang.Items.Add(ui.LanguageEn);
            _cmbLang.SelectedIndex = GuardConfig.NormalizeLanguage(language) switch
            {
                "zh-CN" => 1,
                "en-US" => 2,
                _ => 0
            };
        }
        finally
        {
            _suppressLanguageEvent = false;
        }

        AdjustLayoutForCurrentDpi();
        UpdateStatus(_latestSnapshot);
    }

    private string GetSelectedLanguageCode()
    {
        return _cmbLang.SelectedIndex switch
        {
            1 => "zh-CN",
            2 => "en-US",
            _ => "auto"
        };
    }

    private void SaveCurrentSettings()
    {
        var updated = _workingConfig.Clone();
        updated.EnableSpikeGuard = _chkSpikeGuard.Checked;
        updated.RememberVolume = _chkRememberRestore.Checked;
        updated.ApplyInitialVolumeOnStartup = _chkRememberRestore.Checked;
        updated.InitialVolumePercent = (int)_numFallback.Value;
        updated.EnableHardCeiling = _chkHardCeiling.Checked;
        updated.HardCeilingPercent = (int)_numCeiling.Value;
        updated.EnableAudiodgCrackleFix = _chkAudiodg.Checked;
        updated.AudiodgCpuCoreIndex = (int)_numCore.Value;
        updated.RestartAudioEngineOnAppLaunch = _chkRestartLaunch.Checked;
        updated.RestartAudioEngineOnResume = _chkRestartResume.Checked;
        // Preserve individual config.json flags if the user didn't toggle the combined checkbox.
        if (_chkRestartDisplayOrDevice.Checked != _initialDisplayOrDeviceChecked)
        {
            updated.RestartAudioEngineOnDisplayWake = _chkRestartDisplayOrDevice.Checked;
            updated.RestartAudioEngineOnAudioDeviceReconnect = _chkRestartDisplayOrDevice.Checked;
            _initialDisplayOrDeviceChecked = _chkRestartDisplayOrDevice.Checked;
        }
        updated.GuardOutputEndpointsAgainstMute = _chkGuardOutputMute.Checked;
        updated.SyncedStrips = Enumerable.Range(0, 8).Where(i => _chkStrips[i].Checked).ToList();
        updated.SyncedBuses = Enumerable.Range(0, 8).Where(i => _chkBuses[i].Checked).ToList();
        updated.SyncMute = _chkSyncMute.Checked;
        updated.LimitDbGainTo0 = _chkLimit0Db.Checked;
        updated.Language = GetSelectedLanguageCode();
        updated.Normalize();

        _workingConfig = updated;
        _onSave(updated);

        var ui = UiStrings.For(updated.Language);
        _lblSavedFeedback.Text = ui.SavedNotice;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            var prevOwned = _ownedFont;
            _ownedFont = null;
            base.Dispose(disposing);
            prevOwned?.Dispose();
            _ownedIcon?.Dispose();
            return;
        }
        base.Dispose(disposing);
    }
}
