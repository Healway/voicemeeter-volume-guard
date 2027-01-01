using VoicemeeterVolumeGuard.Core.Config;

namespace VoicemeeterVolumeGuard.App;

internal enum GuardWorkKind
{
    VolumeChanged,
    DefaultDeviceChanged,
    AudioDeviceReconnected,
    SystemResume,
    DisplayWake,
    HealthTick,
    ManualRestartEngine,
    PostRestartRecheck,
    OutputMuteRecheck,
    TogglePaused,
    ToggleHardCeiling,
    SetHardCeilingPreset,
    ToggleCeilingUnlocked,
    ToggleAudiodgCrackleFix,
    ToggleGuardOutputEndpointsAgainstMute,
    ToggleRememberAndRestoreVolume,
    SetLanguage,
    SaveFullConfig,
    ReloadConfig,
    ImportLegacyConfig,
    Shutdown
}

public enum AudiodgGuardState
{
    Disabled,
    Applied,
    NotRunning,
    AccessDenied,
    Error
}

internal readonly record struct GuardWorkItem(
    GuardWorkKind Kind,
    long Generation = 0,
    int VolumePercent = 0,
    bool IsMuted = false,
    Guid EventContext = default,
    string? StringValue = null,
    int IntValue = 0,
    GuardConfig? ConfigPayload = null);

public sealed record GuardStatusSnapshot(
    bool IsPaused,
    bool EnableSpikeGuard,
    bool EnableHardCeiling,
    int HardCeilingPercent,
    bool CeilingTemporarilyUnlocked,
    bool VoicemeeterConnected,
    int VoicemeeterType,
    bool DeviceGuarded,
    string DeviceName,
    int CurrentVolumePercent,
    int LastSafeVolumePercent,
    bool IsMuted,
    long BlockedSpikeCount,
    bool HasFaderSyncTargets,
    bool EnableAudiodgCrackleFix,
    int AudiodgCpuCoreIndex,
    AudiodgGuardState AudiodgState,
    bool GuardOutputEndpointsAgainstMute,
    long UnmutedOutputCount,
    bool RememberVolume,
    bool ApplyInitialVolumeOnStartup,
    string Language);
