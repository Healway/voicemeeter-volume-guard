using System.Threading.Channels;
using VoicemeeterVolumeGuard.Audio;
using VoicemeeterVolumeGuard.Core.Audio;
using VoicemeeterVolumeGuard.Core.Config;
using VoicemeeterVolumeGuard.Core.Logging;
using VoicemeeterVolumeGuard.Core.StateMachine;
using VoicemeeterVolumeGuard.Voicemeeter;

namespace VoicemeeterVolumeGuard.App;

/// <summary>
/// Serializes all WASAPI COM calls, config I/O, state-machine decisions, and Voicemeeter Remote DLL calls
/// onto a single dedicated MTA background thread with non-blocking timers and bounded queuing.
/// </summary>
internal sealed class GuardEngine : IDisposable
{
    private const int ChannelCapacity = 512;

    private readonly ConfigStore _configStore;
    private readonly RotatingFileLogger _logger;
    private readonly Channel<GuardWorkItem> _queue;
    private readonly CancellationTokenSource _cts = new();

    private GuardConfig _config;
    private volatile GuardConfig _configSnapshot;
    private volatile GuardStatusSnapshot _statusSnapshot;
    private GuardState _state;
    private VolumeGuardStateMachine _sm;
    private WasapiVolumeMonitor? _wasapi;
    private VoicemeeterRemoteClient? _vm;
    private readonly AudiodgOptimizer _audiodg;
    private readonly SpikeLogAggregator _spikeLogAggregator = new(windowSeconds: 60);
    private AudiodgGuardState _audiodgState = AudiodgGuardState.Disabled;
    private Thread? _workerThread;
    private System.Threading.Timer? _healthTimer;

    private readonly AutoRestartScheduler _autoRestartScheduler = new();
    private readonly OutputMuteGuardPolicy _outputMutePolicy = new();
    private long _unmutedOutputCount;
    private IReadOnlyList<string> _cachedVmHardwareOutputs = [];
    private long _pendingDelayedOutputMuteRecheckTickMs = long.MaxValue;
    private string _pendingDelayedOutputMuteRecheckReason = string.Empty;
    private long _pendingRetryOutputMuteRecheckTickMs = long.MaxValue;
    private string _pendingRetryOutputMuteRecheckReason = string.Empty;

    private bool _vmLaunchHandled;
    private bool _vmProcessSeen;
    private long _vmStartupBufferUntilTickMs;
    private long _vmWaitDeadlineTickMs;
    private long _nextRevertAllowedTickMs;
    private bool _pendingDeferredRecheck;
    private bool _lastReportedNoDevice;

    private long _activeEndpointGeneration;
    private bool _deviceGuarded;
    private string _currentDeviceId = string.Empty;
    private string _currentDeviceName = string.Empty;
    private int _currentVolumePercent;
    private bool _currentMuted;
    private bool _stateDirty;
    private long _nextStateFlushTickMs = long.MaxValue;
    private bool _disposed;

    public event Action<GuardStatusSnapshot>? StatusChanged;
    public event Action<bool, string>? LegacyImportCompleted;

    public GuardConfig CurrentConfigSnapshot => _configSnapshot.Clone();
    public GuardStatusSnapshot LatestStatus => _statusSnapshot;
    public ConfigStore ConfigStore => _configStore;
    public RotatingFileLogger Logger => _logger;

    public GuardEngine(ConfigStore configStore, RotatingFileLogger logger)
    {
        _configStore = configStore;
        _logger = logger;
        _audiodg = new AudiodgOptimizer(_logger);
        _config = _configStore.LoadConfig(msg => _logger.Warn(msg));
        _configSnapshot = _config.Clone();
        _state = _configStore.LoadState(_config.InitialVolumePercent);
        var initialSafe = _config.RememberVolume ? _state.LastSafeVolumePercent : _config.InitialVolumePercent;
        _sm = new VolumeGuardStateMachine(_config, initialSafe);
        _audiodgState = _config.EnableAudiodgCrackleFix ? AudiodgGuardState.NotRunning : AudiodgGuardState.Disabled;
        _statusSnapshot = BuildSnapshotUnsafe();

        _queue = Channel.CreateBounded<GuardWorkItem>(new BoundedChannelOptions(ChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
    }

    public void Start()
    {
        if (_workerThread is not null) return;

        _vmWaitDeadlineTickMs = Environment.TickCount64 + (_config.VoicemeeterWaitTimeoutSeconds * 1000L);
        _workerThread = new Thread(WorkerMain)
        {
            Name = "VMVolumeGuardWorker",
            IsBackground = true
        };
        _workerThread.SetApartmentState(ApartmentState.MTA);
        _workerThread.Start();

        var intervalMs = Math.Max(2000, _config.HealthCheckIntervalSeconds * 1000);
        _healthTimer = new System.Threading.Timer(_ =>
        {
            Enqueue(new GuardWorkItem(GuardWorkKind.HealthTick));
        }, null, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(intervalMs));
    }

    public void NotifySystemResume() => Enqueue(new GuardWorkItem(GuardWorkKind.SystemResume));
    public void NotifyDisplayWake() => Enqueue(new GuardWorkItem(GuardWorkKind.DisplayWake));
    public void RequestManualRestartEngine() => Enqueue(new GuardWorkItem(GuardWorkKind.ManualRestartEngine));
    public void RequestTogglePaused() => Enqueue(new GuardWorkItem(GuardWorkKind.TogglePaused));
    public void RequestToggleHardCeiling() => Enqueue(new GuardWorkItem(GuardWorkKind.ToggleHardCeiling));
    public void RequestSetHardCeilingPreset(int percent) => Enqueue(new GuardWorkItem(GuardWorkKind.SetHardCeilingPreset, IntValue: percent));
    public void RequestToggleCeilingUnlocked() => Enqueue(new GuardWorkItem(GuardWorkKind.ToggleCeilingUnlocked));
    public void RequestToggleAudiodgCrackleFix() => Enqueue(new GuardWorkItem(GuardWorkKind.ToggleAudiodgCrackleFix));
    public void RequestToggleGuardOutputEndpointsAgainstMute() => Enqueue(new GuardWorkItem(GuardWorkKind.ToggleGuardOutputEndpointsAgainstMute));
    public void RequestToggleRememberAndRestoreVolume() => Enqueue(new GuardWorkItem(GuardWorkKind.ToggleRememberAndRestoreVolume));
    public void RequestSetLanguage(string language) => Enqueue(new GuardWorkItem(GuardWorkKind.SetLanguage, StringValue: language));
    public void RequestSaveFullConfig(GuardConfig updatedConfig) => Enqueue(new GuardWorkItem(GuardWorkKind.SaveFullConfig, ConfigPayload: updatedConfig.Clone()));
    public void RequestReloadConfig() => Enqueue(new GuardWorkItem(GuardWorkKind.ReloadConfig));
    public void RequestImportLegacyConfig(string filePath) => Enqueue(new GuardWorkItem(GuardWorkKind.ImportLegacyConfig, StringValue: filePath));

    private void Enqueue(GuardWorkItem item)
    {
        if (!_disposed)
        {
            _queue.Writer.TryWrite(item);
        }
    }

    private static DateTimeOffset MonotonicNow() =>
        DateTimeOffset.FromUnixTimeMilliseconds(Environment.TickCount64);

    private GuardStatusSnapshot BuildSnapshotUnsafe()
    {
        return new GuardStatusSnapshot(
            IsPaused: _sm.IsPaused,
            EnableSpikeGuard: _config.EnableSpikeGuard,
            EnableHardCeiling: _config.EnableHardCeiling,
            HardCeilingPercent: _config.HardCeilingPercent,
            CeilingTemporarilyUnlocked: _sm.CeilingTemporarilyUnlocked,
            VoicemeeterConnected: _vm?.IsConnected ?? false,
            VoicemeeterType: _vm?.VoicemeeterType ?? 0,
            DeviceGuarded: _deviceGuarded,
            DeviceName: _currentDeviceName,
            CurrentVolumePercent: _currentVolumePercent,
            LastSafeVolumePercent: _sm.LastSafeVolumePercent,
            IsMuted: _currentMuted,
            BlockedSpikeCount: _sm.BlockedSpikeCount,
            HasFaderSyncTargets: _config.HasFaderSyncTargets,
            EnableAudiodgCrackleFix: _config.EnableAudiodgCrackleFix,
            AudiodgCpuCoreIndex: _config.AudiodgCpuCoreIndex,
            AudiodgState: _audiodgState,
            GuardOutputEndpointsAgainstMute: _config.GuardOutputEndpointsAgainstMute,
            UnmutedOutputCount: _unmutedOutputCount,
            RememberVolume: _config.RememberVolume,
            ApplyInitialVolumeOnStartup: _config.ApplyInitialVolumeOnStartup,
            Language: _config.Language);
    }

    private void WorkerMain()
    {
        try
        {
            _logger.Info($"GuardEngine starting. Config={_configStore.ConfigPath}, State={_configStore.StatePath}, HardCeiling={_config.EnableHardCeiling}({_config.HardCeilingPercent}%), FaderSync={_config.HasFaderSyncTargets}");

            _wasapi = new WasapiVolumeMonitor(
                _logger,
                onVolumeChanged: (gen, pct, muted, ctx) =>
                {
                    Enqueue(new GuardWorkItem(GuardWorkKind.VolumeChanged, Generation: gen, VolumePercent: pct, IsMuted: muted, EventContext: ctx));
                },
                onDefaultDeviceChanged: devId =>
                {
                    Enqueue(new GuardWorkItem(GuardWorkKind.DefaultDeviceChanged, StringValue: devId));
                },
                onAudioDeviceReconnected: devId =>
                {
                    Enqueue(new GuardWorkItem(GuardWorkKind.AudioDeviceReconnected, StringValue: devId));
                });

            _vm = new VoicemeeterRemoteClient(_logger);

            try
            {
                _audiodgState = _audiodg.EnsureOptimized(_config);
            }
            catch (Exception ex)
            {
                _logger.Warn($"Initial audiodg anti-crackle check failed: {ex.Message}");
            }

            try
            {
                BindAndEvaluateStartup();
            }
            catch (Exception ex)
            {
                _logger.Error("Startup audio binding failed; will retry on health ticks.", ex);
            }
            PublishStatus();

            try
            {
                TryHandleVoicemeeterStartupAndHealth(isStartupAttempt: true);
            }
            catch (Exception ex)
            {
                _logger.Error("Startup Voicemeeter check failed; will retry on health ticks.", ex);
            }
            PublishStatus();

            var reader = _queue.Reader;
            while (!_cts.IsCancellationRequested)
            {
                if (!reader.TryRead(out var item))
                {
                    RunPeriodicMaintenance();
                    if (_cts.Token.WaitHandle.WaitOne(250))
                    {
                        break;
                    }
                    continue;
                }

                if (item.Kind == GuardWorkKind.Shutdown)
                {
                    break;
                }

                try
                {
                    HandleWorkItem(item);
                }
                catch (Exception ex)
                {
                    _logger.Error($"Unhandled error handling work item {item.Kind}", ex);
                }

                RunPeriodicMaintenance();
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Fatal error in GuardEngine worker loop", ex);
        }
        finally
        {
            var pendingSummary = _spikeLogAggregator.FlushIfDue(Environment.TickCount64, force: true);
            if (!string.IsNullOrEmpty(pendingSummary))
            {
                _logger.Warn(pendingSummary);
            }
            FlushDirtyStateIfDue(force: true);
            _vm?.Dispose();
            _wasapi?.Dispose();
            _logger.Info("GuardEngine stopped.");
        }
    }

    private void RunPeriodicMaintenance()
    {
        var nowTick = Environment.TickCount64;
        FlushDirtyStateIfDue(force: false);

        var spikeSummary = _spikeLogAggregator.FlushIfDue(nowTick, force: false);
        if (!string.IsNullOrEmpty(spikeSummary))
        {
            _logger.Warn(spikeSummary);
        }

        if (!_sm.IsPaused)
        {
            if (_autoRestartScheduler.TryConsumeDue(nowTick, out var reason, out var deferredByCooldown))
            {
                try
                {
                    PerformEngineRestartWithRecheck(reason, allowRetry: true);
                    PublishStatus();
                }
                catch (Exception ex)
                {
                    _logger.Error($"Deferred auto engine restart ({reason}) failed", ex);
                }
            }
            else if (deferredByCooldown)
            {
                _logger.Info("Deferred pending auto engine restart until active cooldown ends.");
            }
        }

        if (_pendingDeferredRecheck && nowTick >= _nextRevertAllowedTickMs)
        {
            _pendingDeferredRecheck = false;
            try { ReevaluateCurrentVolume(); } catch (Exception ex) { _logger.Error("Deferred recheck failed", ex); }
        }

        if (!_sm.IsPaused)
        {
            var delayedDue = _pendingDelayedOutputMuteRecheckTickMs != long.MaxValue && nowTick >= _pendingDelayedOutputMuteRecheckTickMs;
            var retryDue = _pendingRetryOutputMuteRecheckTickMs != long.MaxValue && nowTick >= _pendingRetryOutputMuteRecheckTickMs;
            if (delayedDue || retryDue)
            {
                var recheckReason = delayedDue && retryDue
                    ? $"{_pendingDelayedOutputMuteRecheckReason}+{_pendingRetryOutputMuteRecheckReason}"
                    : delayedDue
                        ? _pendingDelayedOutputMuteRecheckReason
                        : _pendingRetryOutputMuteRecheckReason;
                if (delayedDue)
                {
                    _pendingDelayedOutputMuteRecheckTickMs = long.MaxValue;
                    _pendingDelayedOutputMuteRecheckReason = string.Empty;
                }
                if (retryDue)
                {
                    _pendingRetryOutputMuteRecheckTickMs = long.MaxValue;
                    _pendingRetryOutputMuteRecheckReason = string.Empty;
                }
                try
                {
                    if (CheckOutputEndpointsUnmute(recheckReason))
                    {
                        PublishStatus();
                    }
                }
                catch (Exception ex)
                {
                    _logger.Error($"Delayed output mute recheck ({recheckReason}) failed", ex);
                }
            }
        }

        if (!_vmLaunchHandled && _vmProcessSeen && _vmStartupBufferUntilTickMs > 0 && nowTick >= _vmStartupBufferUntilTickMs)
        {
            _vmStartupBufferUntilTickMs = 0;
            try { TryHandleVoicemeeterStartupAndHealth(isStartupAttempt: false); } catch (Exception ex) { _logger.Error("Buffered Voicemeeter startup failed", ex); }
            PublishStatus();
        }
    }

    private void BindAndEvaluateStartup()
    {
        var snap = _wasapi!.InitializeAndBindDefault();
        if (snap is null)
        {
            ResetDeviceStateUnsafe();
            _lastReportedNoDevice = true;
            _logger.Warn("No default render audio device available at startup.");
            return;
        }

        _lastReportedNoDevice = false;
        ApplyEndpointSnapshotUnsafe(snap);

        if (!snap.VolumeReadSucceeded)
        {
            _logger.Warn($"Bound default device '{snap.DeviceName}', but initial volume read failed.");
            return;
        }

        _logger.Info($"Bound default device: '{snap.DeviceName}', vol={snap.VolumePercent}%, muted={snap.IsMuted}, guarded={_deviceGuarded}");

        if (_deviceGuarded)
        {
            var decision = _sm.OnStartupReady(snap.VolumePercent, snap.IsMuted, MonotonicNow());
            ApplyDecision(decision, snap.VolumePercent, snap.IsMuted, skipEngineRestart: true);
        }

        CheckOutputEndpointsUnmute("startup");
    }

    private void HandleWorkItem(GuardWorkItem item)
    {
        switch (item.Kind)
        {
            case GuardWorkKind.VolumeChanged:
                HandleVolumeChanged(item.Generation, item.VolumePercent, item.IsMuted, item.EventContext);
                break;

            case GuardWorkKind.DefaultDeviceChanged:
                HandleDefaultDeviceChanged();
                break;

            case GuardWorkKind.AudioDeviceReconnected:
                HandleAudioDeviceReconnected(item.StringValue);
                break;

            case GuardWorkKind.SystemResume:
                HandleSystemResume();
                break;

            case GuardWorkKind.DisplayWake:
                HandleDisplayWake();
                break;

            case GuardWorkKind.HealthTick:
                HandleHealthTick();
                break;

            case GuardWorkKind.ManualRestartEngine:
                PerformEngineRestartWithRecheck("manual");
                break;

            case GuardWorkKind.PostRestartRecheck:
                HandlePostRestartRecheck();
                break;

            case GuardWorkKind.OutputMuteRecheck:
                CheckOutputEndpointsUnmute(item.StringValue ?? "recheck");
                PublishStatus();
                break;

            case GuardWorkKind.TogglePaused:
                var nextPaused = !_sm.IsPaused;
                _sm.SetPaused(nextPaused);
                if (nextPaused)
                {
                    _autoRestartScheduler.ClearPending();
                    ClearPendingOutputMuteRecheck();
                }
                _logger.Info(nextPaused ? "Guard paused by user." : "Guard resumed by user.");
                if (!nextPaused)
                {
                    ReevaluateCurrentVolume();
                    CheckOutputEndpointsUnmute("guard-resumed");
                }
                PublishStatus();
                break;

            case GuardWorkKind.ToggleHardCeiling:
                ApplyHardCeilingUpdate(!_config.EnableHardCeiling, _config.HardCeilingPercent);
                break;

            case GuardWorkKind.SetHardCeilingPreset:
                ApplyHardCeilingUpdate(true, item.IntValue);
                break;

            case GuardWorkKind.ToggleCeilingUnlocked:
                var nextUnlocked = !_sm.CeilingTemporarilyUnlocked;
                var persistOnLock = _sm.SetCeilingTemporarilyUnlocked(nextUnlocked);
                if (persistOnLock.HasValue)
                {
                    MarkStateDirty(persistOnLock.Value);
                }
                _logger.Info(nextUnlocked ? "Hard ceiling temporarily unlocked by user." : "Hard ceiling re-locked by user.");
                if (!nextUnlocked)
                {
                    ReevaluateCurrentVolume();
                }
                PublishStatus();
                break;

            case GuardWorkKind.ToggleAudiodgCrackleFix:
                ApplyAudiodgCrackleFixUpdate(!_config.EnableAudiodgCrackleFix);
                break;

            case GuardWorkKind.ToggleGuardOutputEndpointsAgainstMute:
                ApplyGuardOutputMuteUpdate(!_config.GuardOutputEndpointsAgainstMute);
                break;

            case GuardWorkKind.ToggleRememberAndRestoreVolume:
                ApplyRememberAndRestoreUpdate(!(_config.RememberVolume && _config.ApplyInitialVolumeOnStartup));
                break;

            case GuardWorkKind.SetLanguage:
                ApplyLanguageUpdate(item.StringValue);
                break;

            case GuardWorkKind.SaveFullConfig:
                if (item.ConfigPayload is not null)
                {
                    ApplyFullConfigUpdate(item.ConfigPayload);
                }
                break;

            case GuardWorkKind.ReloadConfig:
                HandleReloadConfig();
                break;

            case GuardWorkKind.ImportLegacyConfig:
                HandleImportLegacyConfig(item.StringValue);
                break;
        }
    }

    private void ApplyHardCeilingUpdate(bool enabled, int percent)
    {
        var updated = _config.Clone();
        updated.EnableHardCeiling = enabled;
        updated.HardCeilingPercent = Math.Clamp(percent, 10, 100);
        updated.Normalize();

        try
        {
            _configStore.SaveConfig(updated);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to save config.json for hard ceiling change", ex);
        }

        _config = updated;
        _configSnapshot = updated.Clone();
        var persist = _sm.UpdateConfig(_config);
        if (enabled)
        {
            var lockPersist = _sm.SetCeilingTemporarilyUnlocked(false);
            persist = lockPersist ?? persist;
        }
        if (persist.HasValue)
        {
            MarkStateDirty(persist.Value);
        }

        _logger.Info($"Hard ceiling updated: enabled={_config.EnableHardCeiling}, limit={_config.HardCeilingPercent}%");
        ReevaluateCurrentVolume();
        PublishStatus();
    }

    private void ApplyAudiodgCrackleFixUpdate(bool enabled)
    {
        var updated = _config.Clone();
        updated.EnableAudiodgCrackleFix = enabled;
        updated.Normalize();

        try
        {
            _configStore.SaveConfig(updated);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to save config.json for audiodg anti-crackle change", ex);
        }

        _config = updated;
        _configSnapshot = updated.Clone();
        if (enabled)
        {
            _audiodg.ResetAccessDeniedFlag();
        }
        _audiodgState = _audiodg.EnsureOptimized(_config);
        _logger.Info($"audiodg anti-crackle toggled: enabled={enabled}, state={_audiodgState}");
        PublishStatus();
    }

    private void ApplyGuardOutputMuteUpdate(bool enabled)
    {
        var updated = _config.Clone();
        updated.GuardOutputEndpointsAgainstMute = enabled;
        updated.Normalize();

        try
        {
            _configStore.SaveConfig(updated);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to save config.json for output mute guard change", ex);
        }

        _config = updated;
        _configSnapshot = updated.Clone();
        _outputMutePolicy.Reset();
        _logger.Info($"Output endpoint mute guard toggled: enabled={enabled}");
        if (enabled)
        {
            CheckOutputEndpointsUnmute("toggled-on");
        }
        else
        {
            ClearPendingOutputMuteRecheck();
        }
        PublishStatus();
    }

    private void ApplyRememberAndRestoreUpdate(bool enabled)
    {
        var updated = _config.Clone();
        updated.RememberVolume = enabled;
        updated.ApplyInitialVolumeOnStartup = enabled;
        updated.Normalize();

        try
        {
            _configStore.SaveConfig(updated);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to save config.json for remember/restore change", ex);
        }

        _config = updated;
        _configSnapshot = updated.Clone();
        var persist = _sm.UpdateConfig(_config);
        if (persist.HasValue)
        {
            MarkStateDirty(persist.Value);
        }
        _logger.Info($"Remember & restore on startup toggled: enabled={enabled}");
        PublishStatus();
    }

    private void ApplyLanguageUpdate(string? language)
    {
        var updated = _config.Clone();
        updated.Language = GuardConfig.NormalizeLanguage(language);
        updated.Normalize();

        try
        {
            _configStore.SaveConfig(updated);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to save config.json for language change", ex);
        }

        _config = updated;
        _configSnapshot = updated.Clone();
        _logger.Info($"UI language updated: {updated.Language}");
        PublishStatus();
    }

    private void ApplyFullConfigUpdate(GuardConfig incoming)
    {
        var updated = incoming.Clone();
        updated.Normalize();

        try
        {
            _configStore.SaveConfig(updated);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to save config.json from settings window", ex);
        }

        _config = updated;
        _configSnapshot = updated.Clone();
        var persist = _sm.UpdateConfig(_config);
        if (persist.HasValue)
        {
            MarkStateDirty(persist.Value);
        }
        _deviceGuarded = DeviceFilter.ShouldGuardDevice(_currentDeviceName, _config);
        if (!HasAnyAutoRestartEnabled(_config))
        {
            _autoRestartScheduler.ClearPending();
        }
        _audiodg.ResetAccessDeniedFlag();
        _audiodgState = _audiodg.EnsureOptimized(_config);
        _outputMutePolicy.Reset();
        if (!_config.GuardOutputEndpointsAgainstMute)
        {
            ClearPendingOutputMuteRecheck();
        }
        _logger.Info($"Config saved via settings UI: Spike={_config.EnableSpikeGuard}, Remember={_config.RememberVolume}, ApplyOnStart={_config.ApplyInitialVolumeOnStartup}, Ceiling={_config.EnableHardCeiling}({_config.HardCeilingPercent}%), Audiodg={_config.EnableAudiodgCrackleFix}(C{_config.AudiodgCpuCoreIndex},{_audiodgState}), ResumeRestart={_config.RestartAudioEngineOnResume}, DisplayWakeRestart={_config.RestartAudioEngineOnDisplayWake}, DeviceReconnectRestart={_config.RestartAudioEngineOnAudioDeviceReconnect}, OutputMuteGuard={_config.GuardOutputEndpointsAgainstMute}, Lang={_config.Language}");
        ReevaluateCurrentVolume();
        CheckOutputEndpointsUnmute("config-updated");
        PublishStatus();
    }

    private void HandleReloadConfig()
    {
        var loaded = _configStore.LoadConfig(msg => _logger.Warn(msg), fallbackConfig: _config);
        _config = loaded;
        _configSnapshot = loaded.Clone();
        var persist = _sm.UpdateConfig(_config);
        if (persist.HasValue)
        {
            MarkStateDirty(persist.Value);
        }
        _deviceGuarded = DeviceFilter.ShouldGuardDevice(_currentDeviceName, _config);
        if (!HasAnyAutoRestartEnabled(_config))
        {
            _autoRestartScheduler.ClearPending();
        }
        _audiodg.ResetAccessDeniedFlag();
        _audiodgState = _audiodg.EnsureOptimized(_config);
        _outputMutePolicy.Reset();
        if (!_config.GuardOutputEndpointsAgainstMute)
        {
            ClearPendingOutputMuteRecheck();
        }
        _logger.Info($"Config reloaded: HardCeiling={_config.EnableHardCeiling}({_config.HardCeilingPercent}%), SpikeGuard={_config.EnableSpikeGuard}, FaderSync={_config.HasFaderSyncTargets}, AudiodgFix={_config.EnableAudiodgCrackleFix}({_audiodgState}), OutputMuteGuard={_config.GuardOutputEndpointsAgainstMute}");
        ReevaluateCurrentVolume();
        CheckOutputEndpointsUnmute("config-updated");
        PublishStatus();
    }

    private void HandleImportLegacyConfig(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            var migrated = LegacySettingsMigrator.MigrateFromFile(filePath, _config);
            _configStore.SaveConfig(migrated);
            _config = migrated;
            _configSnapshot = migrated.Clone();
            var persist = _sm.UpdateConfig(_config);
            if (persist.HasValue)
            {
                MarkStateDirty(persist.Value);
            }
            _deviceGuarded = DeviceFilter.ShouldGuardDevice(_currentDeviceName, _config);
            _audiodg.ResetAccessDeniedFlag();
            _audiodgState = _audiodg.EnsureOptimized(_config);
            _logger.Info($"Imported legacy settings from '{filePath}': initial={migrated.InitialVolumePercent}%, faderSync={migrated.HasFaderSyncTargets}, audiodgFix={migrated.EnableAudiodgCrackleFix}({_audiodgState})");
            ReevaluateCurrentVolume();
            PublishStatus();
            LegacyImportCompleted?.Invoke(true, $"{migrated.InitialVolumePercent}%|{(migrated.HasFaderSyncTargets ? "1" : "0")}");
        }
        catch (Exception ex)
        {
            _logger.Error($"Failed to import legacy settings from '{filePath}'", ex);
            LegacyImportCompleted?.Invoke(false, ex.Message);
        }
    }

    private void HandleHealthTick()
    {
        _audiodgState = _audiodg.EnsureOptimized(_config);

        if (_wasapi is not null)
        {
            if (string.IsNullOrEmpty(_currentDeviceName))
            {
                HandleDefaultDeviceChanged();
            }
            else if (!_wasapi.NotificationCallbackRegistered)
            {
                var currentDefaultId = _wasapi.TryGetCurrentDefaultDeviceId();
                if (!string.Equals(currentDefaultId ?? string.Empty, _currentDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.Info("Detected default device change via fallback poll.");
                    HandleDefaultDeviceChanged();
                }
            }
        }

        TryHandleVoicemeeterStartupAndHealth(isStartupAttempt: false);
        CheckOutputEndpointsUnmute("health-tick");
        PublishStatus();
    }

    private void HandleVolumeChanged(long generation, int percent, bool muted, Guid eventContext)
    {
        if (eventContext == VolumeGuardStateMachine.SelfEventContext)
        {
            return;
        }

        // Drop stale callbacks from previously bound endpoints.
        if (generation != 0 && generation != _activeEndpointGeneration)
        {
            return;
        }

        _currentVolumePercent = percent;
        _currentMuted = muted;

        if (!_deviceGuarded)
        {
            PublishStatus();
            return;
        }

        var decision = _sm.OnVolumeNotification(percent, muted, eventContext, MonotonicNow());
        ApplyDecision(decision, percent, muted, skipEngineRestart: false);
        PublishStatus();
    }

    private void HandleDefaultDeviceChanged()
    {
        var snap = _wasapi!.RebindDefaultEndpoint();
        if (snap is null)
        {
            ResetDeviceStateUnsafe();
            if (!_lastReportedNoDevice)
            {
                _lastReportedNoDevice = true;
                _logger.Warn("Default render device changed to none / unavailable.");
            }
            PublishStatus();
            return;
        }

        _lastReportedNoDevice = false;
        ApplyEndpointSnapshotUnsafe(snap);

        if (!snap.VolumeReadSucceeded)
        {
            _logger.Warn($"Default device changed to '{snap.DeviceName}', but volume read failed.");
            PublishStatus();
            return;
        }

        _logger.Info($"Default device changed: '{snap.DeviceName}', vol={snap.VolumePercent}%, muted={snap.IsMuted}, guarded={_deviceGuarded}");

        if (_deviceGuarded)
        {
            var decision = _sm.OnDeviceChanged(snap.DeviceName, snap.VolumePercent, snap.IsMuted, MonotonicNow());
            ApplyDecision(decision, snap.VolumePercent, snap.IsMuted, skipEngineRestart: false);
        }

        PublishStatus();
    }

    private void HandleSystemResume()
    {
        _logger.Info("WM_POWERBROADCAST resume event received.");
        if (_autoRestartScheduler.RecordSystemResume(Environment.TickCount64))
        {
            _logger.Info("Extended pending Voicemeeter audio engine restart for post-resume stabilization window.");
        }

        try
        {
            _audiodgState = _audiodg.EnsureOptimized(_config);
            var snap = _wasapi!.RebindDefaultEndpoint();
            if (snap is null)
            {
                ResetDeviceStateUnsafe();
                if (!_lastReportedNoDevice)
                {
                    _lastReportedNoDevice = true;
                    _logger.Warn("No default render device available immediately after system resume.");
                }
            }
            else
            {
                _lastReportedNoDevice = false;
                ApplyEndpointSnapshotUnsafe(snap);

                if (_deviceGuarded && snap.VolumeReadSucceeded)
                {
                    var decision = _sm.OnSystemResume(snap.VolumePercent, snap.IsMuted, MonotonicNow());
                    ApplyDecision(decision, snap.VolumePercent, snap.IsMuted, skipEngineRestart: true);
                }
            }
        }
        finally
        {
            if (!_disposed)
            {
                // Re-anchor the post-resume stabilization window after RebindDefaultEndpoint finishes,
                // because S3 wake enumeration can block for several seconds.
                _ = _autoRestartScheduler.RecordSystemResume(Environment.TickCount64);
                if (_config.RestartAudioEngineOnResume)
                {
                    ScheduleDebouncedAutoRestart("system-resume", isSystemResume: true);
                }
                CheckOutputEndpointsUnmute("system-resume");
                ScheduleDelayedOutputMuteRecheck(TimeSpan.FromSeconds(4), "system-resume-delayed");
            }
        }

        PublishStatus();
    }

    private void HandlePostRestartRecheck()
    {
        _audiodgState = _audiodg.EnsureOptimized(_config);
        var read = _wasapi?.TryReadVolume();
        if (read is not null)
        {
            _currentVolumePercent = read.Value.percent;
            _currentMuted = read.Value.muted;

            if (_deviceGuarded)
            {
                var decision = _sm.OnEngineRestarted(read.Value.percent, read.Value.muted, MonotonicNow());
                ApplyDecision(decision, read.Value.percent, read.Value.muted, skipEngineRestart: true);
            }
        }
        CheckOutputEndpointsUnmute("post-restart");
        PublishStatus();
    }

    private void ReevaluateCurrentVolume()
    {
        if (!_deviceGuarded) return;
        var read = _wasapi?.TryReadVolume();
        if (read is null) return;
        _currentVolumePercent = read.Value.percent;
        _currentMuted = read.Value.muted;

        var decision = _sm.OnVolumeNotification(read.Value.percent, read.Value.muted, Guid.Empty, MonotonicNow());
        ApplyDecision(decision, read.Value.percent, read.Value.muted, skipEngineRestart: true);
    }

    private void TryHandleVoicemeeterStartupAndHealth(bool isStartupAttempt)
    {
        if (_vm is null) return;

        if (!_vmLaunchHandled)
        {
            var nowTick = Environment.TickCount64;
            var vmRunning = VoicemeeterRemoteClient.IsVoicemeeterProcessRunning();
            if (!vmRunning && nowTick < _vmWaitDeadlineTickMs)
            {
                if (isStartupAttempt)
                {
                    _logger.Info($"Waiting asynchronously for Voicemeeter process (up to {_config.VoicemeeterWaitTimeoutSeconds}s); WASAPI spike guard is already active.");
                }
                return;
            }

            // Non-blocking startup buffer before first login/restart.
            if (vmRunning && !_vmProcessSeen)
            {
                _vmProcessSeen = true;
                if (_config.StartupBufferSeconds > 0 && !isStartupAttempt)
                {
                    _vmStartupBufferUntilTickMs = nowTick + (_config.StartupBufferSeconds * 1000L);
                    _logger.Info($"Voicemeeter process detected; buffering {_config.StartupBufferSeconds}s non-blockingly before connect.");
                    return;
                }
            }

            if (_vmStartupBufferUntilTickMs > 0 && nowTick < _vmStartupBufferUntilTickMs)
            {
                return;
            }

            if (_vm.EnsureConnected())
            {
                _vmLaunchHandled = true;
                CheckOutputEndpointsUnmute("vm-connected");
                if (_config.RestartAudioEngineOnAppLaunch)
                {
                    PerformEngineRestartWithRecheck("app-launch");
                }
                else if (_config.HasFaderSyncTargets)
                {
                    var safeVol = _pendingDeferredRecheck ? _sm.LastSafeVolumePercent : _currentVolumePercent;
                    _vm.SyncFaders(safeVol, _currentMuted, _config);
                }
                return;
            }

            if (nowTick >= _vmWaitDeadlineTickMs)
            {
                _vmLaunchHandled = true;
                _logger.Warn("Voicemeeter wait timeout reached; continuing with WASAPI spike guard and periodic reconnection.");
            }
            return;
        }

        _ = _vm.EnsureConnected();
    }

    private void HandleDisplayWake()
    {
        _logger.Info("Display power state changed: OFF -> ON.");
        _audiodgState = _audiodg.EnsureOptimized(_config);
        if (_config.RestartAudioEngineOnDisplayWake)
        {
            ScheduleDebouncedAutoRestart("display-wake");
        }
        CheckOutputEndpointsUnmute("display-wake");
        ScheduleDelayedOutputMuteRecheck(TimeSpan.FromSeconds(4), "display-wake-delayed");
        PublishStatus();
    }

    private void HandleAudioDeviceReconnected(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || _wasapi is null) return;
        var name = _wasapi.TryGetRenderDeviceFriendlyName(deviceId);
        if (string.IsNullOrWhiteSpace(name)) return;

        // Ignore blacklisted system proxy devices and Voicemeeter's own virtual endpoints to avoid restart loops.
        if (name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (_config.DeviceBlacklist.Any(b => !string.IsNullOrWhiteSpace(b) && name.Contains(b, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        _logger.Info($"Playback audio device reconnected: '{name}'.");
        _audiodgState = _audiodg.EnsureOptimized(_config);
        if (_config.RestartAudioEngineOnAudioDeviceReconnect)
        {
            ScheduleDebouncedAutoRestart($"device-reconnect({name})");
        }
        CheckOutputEndpointsUnmute($"device-reconnect({name})");
        ScheduleDelayedOutputMuteRecheck(TimeSpan.FromSeconds(4), $"device-reconnect-delayed({name})");
        PublishStatus();
    }

    private bool CheckOutputEndpointsUnmute(string trigger)
    {
        if (_disposed || _sm.IsPaused || !_config.GuardOutputEndpointsAgainstMute || _wasapi is null)
        {
            return false;
        }

        // Read live default endpoint mute state so we never fight an intentional mute key press.
        // Fail safe if default endpoint state cannot be read.
        var defaultRead = _wasapi.TryReadVolume();
        if (defaultRead is null)
        {
            return false;
        }

        _currentVolumePercent = defaultRead.Value.percent;
        _currentMuted = defaultRead.Value.muted;

        if (_currentMuted)
        {
            return false;
        }

        if (_vm is { IsConnected: true } && _vm.TryGetHardwareOutputDeviceNames(out var liveOutputs))
        {
            _cachedVmHardwareOutputs = liveOutputs;
        }

        var anyUnmuted = false;
        var endpoints = _wasapi.EnumerateMutedRenderEndpoints(_currentDeviceId);
        foreach (var ep in endpoints)
        {
            if (!OutputMuteGuardPolicy.ShouldGuardOutputEndpoint(
                    ep.DeviceName,
                    ep.DeviceId,
                    _currentDeviceId,
                    _cachedVmHardwareOutputs,
                    _config))
            {
                continue;
            }

            var nowTick = Environment.TickCount64;
            var attempt = _outputMutePolicy.EvaluateAttempt(ep.DeviceId, nowTick);
            if (!attempt.ShouldUnmute)
            {
                if (attempt.ShouldLogBackoffWarning)
                {
                    _logger.Warn($"Output mute guard entering backoff for '{ep.DeviceName}' after repeated unexpected mutes (trigger={trigger}).");
                }
                continue;
            }

            if (_wasapi.TryUnmuteRenderEndpoint(ep.DeviceId, out var hr))
            {
                _outputMutePolicy.RecordUnmuteAttempt(ep.DeviceId, nowTick);
                _unmutedOutputCount++;
                anyUnmuted = true;
                var volLabel = ep.VolumePercent >= 0 ? $"{ep.VolumePercent}%" : "N/A";
                _logger.Warn($"Auto-unmuted Voicemeeter output endpoint '{ep.DeviceName}' (trigger={trigger}, vol={volLabel}, total={_unmutedOutputCount}).");
            }
            else
            {
                _outputMutePolicy.RecordFailedAttempt(ep.DeviceId, nowTick);
                _logger.Warn($"Failed to auto-unmute output endpoint '{ep.DeviceName}' (trigger={trigger}, hr=0x{hr:X8}).");
                ScheduleRetryOutputMuteRecheck(
                    TimeSpan.FromMilliseconds(OutputMuteGuardPolicy.DefaultFailedRetryIntervalMs),
                    $"retry-failed({ep.DeviceName})");
            }
        }

        return anyUnmuted;
    }

    private void ScheduleDelayedOutputMuteRecheck(TimeSpan delay, string reason)
    {
        if (_disposed || _sm.IsPaused || !_config.GuardOutputEndpointsAgainstMute)
        {
            return;
        }

        // Dedicated slot for wake/reconnect/resume fallback rechecks; independent from failed-attempt retries.
        _pendingDelayedOutputMuteRecheckTickMs = Environment.TickCount64 + (long)delay.TotalMilliseconds;
        _pendingDelayedOutputMuteRecheckReason = reason;
    }

    private void ScheduleRetryOutputMuteRecheck(TimeSpan delay, string reason)
    {
        if (_disposed || _sm.IsPaused || !_config.GuardOutputEndpointsAgainstMute)
        {
            return;
        }

        var targetTick = Environment.TickCount64 + (long)delay.TotalMilliseconds;
        if (targetTick < _pendingRetryOutputMuteRecheckTickMs)
        {
            _pendingRetryOutputMuteRecheckTickMs = targetTick;
            _pendingRetryOutputMuteRecheckReason = reason;
        }
    }

    private void ClearPendingOutputMuteRecheck()
    {
        _pendingDelayedOutputMuteRecheckTickMs = long.MaxValue;
        _pendingDelayedOutputMuteRecheckReason = string.Empty;
        _pendingRetryOutputMuteRecheckTickMs = long.MaxValue;
        _pendingRetryOutputMuteRecheckReason = string.Empty;
    }

    private static bool HasAnyAutoRestartEnabled(GuardConfig config) =>
        config.RestartAudioEngineOnResume ||
        config.RestartAudioEngineOnDisplayWake ||
        config.RestartAudioEngineOnAudioDeviceReconnect;

    private void ScheduleDebouncedAutoRestart(string reason, bool isSystemResume = false)
    {
        if (!_vmLaunchHandled || _vm is null)
        {
            _logger.Info($"Skipping auto engine restart ({reason}): Voicemeeter startup not yet initialized.");
            return;
        }
        var scheduled = _autoRestartScheduler.Schedule(Environment.TickCount64, reason, isSystemResume);
        _logger.Info($"Queued Voicemeeter audio engine restart ({reason}) in {scheduled.DelayMs}ms (postResume={scheduled.UsedPostResumeDelay}, cooldownDefer={scheduled.DeferredByCooldown}).");
    }

    private void PerformEngineRestartWithRecheck(string reason, bool allowRetry = false)
    {
        if (_vm is null) return;
        _logger.Info($"Triggering Voicemeeter audio engine restart ({reason}).");
        var ok = _vm.RestartAudioEngine();
        if (ok)
        {
            _autoRestartScheduler.RecordEngineRestarted(Environment.TickCount64, clearPending: true);
            ScheduleDelayedRecheck(TimeSpan.FromSeconds(2));
            ScheduleDelayedRecheck(TimeSpan.FromSeconds(6));
        }
        else if (allowRetry && _autoRestartScheduler.TryScheduleRetry(Environment.TickCount64, reason, out var retryDelayMs, out var attempt))
        {
            _logger.Warn($"Voicemeeter audio engine restart ({reason}) failed; retrying in {retryDelayMs}ms (attempt {attempt}/{AutoRestartScheduler.DefaultMaxRetryCount}).");
        }
        else
        {
            _logger.Warn($"Voicemeeter audio engine restart ({reason}) did not succeed; cooldown not consumed.");
        }
    }

    private void ScheduleDelayedRecheck(TimeSpan delay)
    {
        CancellationToken token;
        try
        {
            if (_disposed) return;
            token = _cts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _ = Task.Delay(delay, token).ContinueWith(_ =>
        {
            if (!token.IsCancellationRequested)
            {
                Enqueue(new GuardWorkItem(GuardWorkKind.PostRestartRecheck));
            }
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    private void ApplyDecision(GuardDecision decision, int observedPercent, bool isMuted, bool skipEngineRestart)
    {
        if (decision.Ignored) return;

        if (!string.IsNullOrEmpty(decision.LogMessage))
        {
            if (decision.BlockedSpike)
            {
                var aggKey = $"{decision.LogMessage}|{_currentDeviceId}";
                var (summary, msg) = _spikeLogAggregator.Record(aggKey, decision.LogMessage, Environment.TickCount64);
                if (!string.IsNullOrEmpty(summary)) _logger.Warn(summary);
                if (!string.IsNullOrEmpty(msg)) _logger.Warn(msg);
            }
            else
            {
                _logger.Info(decision.LogMessage);
            }
        }

        var effectivePercent = observedPercent;
        var allowFaderSync = decision.SyncVoicemeeter;

        if (decision.RevertToPercent.HasValue)
        {
            var target = decision.RevertToPercent.Value;
            // NEVER forward an un-reverted spike (e.g. 100%) to Voicemeeter faders.
            effectivePercent = target;

            if (_wasapi is not null)
            {
                var nowTick = Environment.TickCount64;
                if (decision.ThrottledDelayMs > 0 && nowTick < _nextRevertAllowedTickMs)
                {
                    // Non-blocking throttle: defer repeated writes until cooldown expires.
                    _pendingDeferredRecheck = true;
                    allowFaderSync = false;
                }
                else
                {
                    if (_wasapi.TrySetVolumePercent(target, out var invalidated))
                    {
                        _currentVolumePercent = target;
                    }
                    else
                    {
                        allowFaderSync = false;
                        // Retry on subsequent maintenance tick even before backoff threshold is reached.
                        _pendingDeferredRecheck = true;
                        if (invalidated)
                        {
                            _logger.Warn("Endpoint invalidated during revert; queuing rebind.");
                            Enqueue(new GuardWorkItem(GuardWorkKind.DefaultDeviceChanged));
                        }
                    }

                    if (decision.ThrottledDelayMs > 0)
                    {
                        _nextRevertAllowedTickMs = nowTick + decision.ThrottledDelayMs;
                        _pendingDeferredRecheck = true;
                    }
                }
            }
            else
            {
                allowFaderSync = false;
            }
        }

        if (decision.PersistVolumePercent.HasValue)
        {
            MarkStateDirty(decision.PersistVolumePercent.Value);
        }

        if (allowFaderSync && _vm is not null && _vm.IsConnected)
        {
            _vm.SyncFaders(effectivePercent, isMuted, _config);
        }

        if (decision.RestartAudioEngine && !skipEngineRestart)
        {
            PerformEngineRestartWithRecheck("state-machine");
        }
    }

    private void ApplyEndpointSnapshotUnsafe(EndpointSnapshot snap)
    {
        _activeEndpointGeneration = snap.Generation;
        _currentDeviceId = snap.DeviceId;
        _currentDeviceName = snap.DeviceName;
        if (snap.VolumeReadSucceeded)
        {
            _currentVolumePercent = snap.VolumePercent;
            _currentMuted = snap.IsMuted;
        }
        _deviceGuarded = DeviceFilter.ShouldGuardDevice(snap.DeviceName, _config);
    }

    private void ResetDeviceStateUnsafe()
    {
        _activeEndpointGeneration = 0;
        _currentDeviceId = string.Empty;
        _currentDeviceName = string.Empty;
        _currentVolumePercent = 0;
        _currentMuted = false;
        _deviceGuarded = false;
    }

    private void MarkStateDirty(int safePercent)
    {
        _state.LastSafeVolumePercent = safePercent;
        _stateDirty = true;
        _nextStateFlushTickMs = Environment.TickCount64 + 1500;
    }

    private void FlushDirtyStateIfDue(bool force)
    {
        if (!_stateDirty) return;
        if (!force && Environment.TickCount64 < _nextStateFlushTickMs) return;

        try
        {
            _configStore.SaveState(_state);
            _stateDirty = false;
            _nextStateFlushTickMs = long.MaxValue;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Failed to persist state.json: {ex.Message}");
        }
    }

    private void PublishStatus()
    {
        var snap = BuildSnapshotUnsafe();
        _statusSnapshot = snap;
        try
        {
            StatusChanged?.Invoke(snap);
        }
        catch
        {
            // UI event handler failures must not destabilize worker loop.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _healthTimer?.Dispose();
        _queue.Writer.TryWrite(new GuardWorkItem(GuardWorkKind.Shutdown));
        _cts.Cancel();

        var joined = false;
        try
        {
            joined = _workerThread?.Join(TimeSpan.FromSeconds(5)) ?? true;
        }
        catch
        {
            joined = false;
        }

        if (joined)
        {
            _cts.Dispose();
        }
        else
        {
            _logger.Warn("Worker thread did not exit within 5s; skipping CTS dispose to avoid race.");
        }
    }
}
