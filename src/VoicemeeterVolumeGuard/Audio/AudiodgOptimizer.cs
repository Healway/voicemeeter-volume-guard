using System.ComponentModel;
using System.Diagnostics;
using VoicemeeterVolumeGuard.App;
using VoicemeeterVolumeGuard.Core.Audio;
using VoicemeeterVolumeGuard.Core.Config;
using VoicemeeterVolumeGuard.Core.Logging;

namespace VoicemeeterVolumeGuard.Audio;

/// <summary>
/// Automatically pins Windows audio engine process (audiodg.exe) to a single non-zero CPU core
/// and optionally raises its priority to High to prevent WDM buffer drift/crackling over long uptimes.
/// Requires administrator privileges because audiodg.exe runs as LOCAL SERVICE; degrades gracefully otherwise.
/// </summary>
internal sealed class AudiodgOptimizer
{
    private readonly RotatingFileLogger _logger;
    private bool _stickyAccessDenied;
    private bool _appliedOnce;

    public AudiodgOptimizer(RotatingFileLogger logger)
    {
        _logger = logger;
    }

    public void ResetAccessDeniedFlag()
    {
        _stickyAccessDenied = false;
    }

    public AudiodgGuardState EnsureOptimized(GuardConfig config)
    {
        if (!config.EnableAudiodgCrackleFix)
        {
            if (_appliedOnce && !_stickyAccessDenied)
            {
                TryRestoreDefault();
            }
            _appliedOnce = false;
            return AudiodgGuardState.Disabled;
        }

        if (_stickyAccessDenied)
        {
            return AudiodgGuardState.AccessDenied;
        }

        Process[]? processes = null;
        try
        {
            processes = Process.GetProcessesByName("audiodg");
            if (processes.Length == 0)
            {
                return AudiodgGuardState.NotRunning;
            }

            var targetMask = AudiodgAffinityHelper.CalculateSingleCoreMask(
                config.AudiodgCpuCoreIndex,
                Environment.ProcessorCount);
            var effectiveCore = AudiodgAffinityHelper.CoreIndexFromLegacyMask(targetMask.ToInt64(), 0);
            var anyApplied = false;
            var anyError = false;

            foreach (var proc in processes)
            {
                try
                {
                    var currentMask = proc.ProcessorAffinity;
                    var currentPriority = proc.PriorityClass;
                    var needAffinity = currentMask != targetMask;
                    var needPriority = config.AudiodgHighPriority && currentPriority != ProcessPriorityClass.High;

                    if (needAffinity || needPriority)
                    {
                        if (needAffinity)
                        {
                            proc.ProcessorAffinity = targetMask;
                        }
                        if (needPriority)
                        {
                            proc.PriorityClass = ProcessPriorityClass.High;
                        }

                        _appliedOnce = true;
                        _logger.Info(
                            $"audiodg.exe anti-crackle applied (pid={proc.Id}, core={effectiveCore}, mask=0x{targetMask.ToInt64():X}, highPriority={config.AudiodgHighPriority}).");
                    }
                    else
                    {
                        _appliedOnce = true;
                    }

                    anyApplied = true;
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
                {
                    _stickyAccessDenied = true;
                    _logger.Warn("audiodg.exe anti-crackle requires administrator privileges (Access Denied); continuing with volume spike guard only.");
                    return AudiodgGuardState.AccessDenied;
                }
                catch (InvalidOperationException)
                {
                    // Process exited between enumeration and access; retry on next tick.
                }
                catch (Exception ex)
                {
                    anyError = true;
                    _logger.Warn($"audiodg.exe anti-crackle failed for pid={proc.Id}: {ex.Message}");
                }
            }

            if (anyApplied) return AudiodgGuardState.Applied;
            return anyError ? AudiodgGuardState.Error : AudiodgGuardState.NotRunning;
        }
        catch (Exception ex)
        {
            _logger.Warn($"audiodg.exe enumeration failed: {ex.Message}");
            return AudiodgGuardState.Error;
        }
        finally
        {
            DisposeAll(processes);
        }
    }

    public static AudiodgGuardState ProbeReadOnly(GuardConfig config)
    {
        if (!config.EnableAudiodgCrackleFix)
        {
            return AudiodgGuardState.Disabled;
        }

        Process[]? processes = null;
        try
        {
            processes = Process.GetProcessesByName("audiodg");
            if (processes.Length == 0)
            {
                return AudiodgGuardState.NotRunning;
            }

            var targetMask = AudiodgAffinityHelper.CalculateSingleCoreMask(
                config.AudiodgCpuCoreIndex,
                Environment.ProcessorCount);

            foreach (var proc in processes)
            {
                try
                {
                    var currentMask = proc.ProcessorAffinity;
                    var currentPriority = proc.PriorityClass;
                    var maskOk = currentMask == targetMask;
                    var prioOk = !config.AudiodgHighPriority || currentPriority == ProcessPriorityClass.High;
                    return (maskOk && prioOk) ? AudiodgGuardState.Applied : AudiodgGuardState.NotRunning;
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
                {
                    return AudiodgGuardState.AccessDenied;
                }
                catch (InvalidOperationException)
                {
                    // Process exited.
                }
            }

            return AudiodgGuardState.NotRunning;
        }
        catch
        {
            return AudiodgGuardState.Error;
        }
        finally
        {
            DisposeAll(processes);
        }
    }

    private void TryRestoreDefault()
    {
        Process[]? processes = null;
        try
        {
            processes = Process.GetProcessesByName("audiodg");
            if (processes.Length == 0) return;

            var allMask = AudiodgAffinityHelper.CalculateAllCoresMask(Environment.ProcessorCount);
            foreach (var proc in processes)
            {
                try
                {
                    if (proc.ProcessorAffinity != allMask)
                    {
                        proc.ProcessorAffinity = allMask;
                    }
                    if (proc.PriorityClass != ProcessPriorityClass.Normal)
                    {
                        proc.PriorityClass = ProcessPriorityClass.Normal;
                    }
                    _logger.Info($"audiodg.exe restored to default priority/affinity (pid={proc.Id}, mask=0x{allMask.ToInt64():X}).");
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
                {
                    _stickyAccessDenied = true;
                    return;
                }
                catch
                {
                    // Best-effort restore.
                }
            }
        }
        catch
        {
            // Ignore restore failures.
        }
        finally
        {
            DisposeAll(processes);
        }
    }

    private static void DisposeAll(Process[]? processes)
    {
        if (processes is null) return;
        foreach (var p in processes)
        {
            try { p.Dispose(); } catch { }
        }
    }
}
