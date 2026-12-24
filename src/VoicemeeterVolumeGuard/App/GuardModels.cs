namespace VoicemeeterVolumeGuard.App;

internal enum GuardWorkKind
{
    VolumeChanged,
    DefaultDeviceChanged,
    SystemResume,
    HealthTick,
    ManualRestartEngine,
    PostRestartRecheck,
    TogglePaused,
    ToggleHardCeiling,
    SetHardCeilingPreset,
    ToggleCeilingUnlocked,
    ToggleAudiodgCrackleFix,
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
    int IntValue = 0);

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
    AudiodgGuardState AudiodgState);
