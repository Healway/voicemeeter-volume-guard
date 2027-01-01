using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using VoicemeeterVolumeGuard.Core.Audio;
using VoicemeeterVolumeGuard.Core.Config;
using VoicemeeterVolumeGuard.Core.Logging;

namespace VoicemeeterVolumeGuard.Voicemeeter;

/// <summary>
/// Dynamically loads and calls VoicemeeterRemote64.dll.
/// Must be called exclusively from the dedicated guard worker thread.
/// </summary>
internal sealed class VoicemeeterRemoteClient : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int VbvmrLoginDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int VbvmrLogoutDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int VbvmrGetTypeDelegate(out int pType);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int VbvmrIsDirtyDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int VbvmrSetParameterFloatDelegate([MarshalAs(UnmanagedType.LPStr)] string szParamName, float value);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int VbvmrGetParameterStringWDelegate(
        [MarshalAs(UnmanagedType.LPStr)] string szParamName,
        [MarshalAs(UnmanagedType.LPWStr)] StringBuilder szString);

    private readonly RotatingFileLogger _logger;
    private IntPtr _dllHandle;
    private VbvmrLoginDelegate? _login;
    private VbvmrLogoutDelegate? _logout;
    private VbvmrGetTypeDelegate? _getType;
    private VbvmrIsDirtyDelegate? _isDirty;
    private VbvmrSetParameterFloatDelegate? _setFloat;
    private VbvmrGetParameterStringWDelegate? _getStringW;
    private bool _loggedIn;
    private int _lastLoginCode = int.MinValue;
    private bool _disposed;

    public string? DllPath { get; private set; }
    public bool IsConnected { get; private set; }
    public int VoicemeeterType { get; private set; }

    public VoicemeeterRemoteClient(RotatingFileLogger logger)
    {
        _logger = logger;
    }

    public static bool IsVoicemeeterProcessRunning()
    {
        Process[]? processes = null;
        var found = false;
        try
        {
            processes = Process.GetProcesses();
            foreach (var p in processes)
            {
                try
                {
                    if (p.ProcessName.StartsWith("voicemeeter", StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                        break;
                    }
                }
                catch
                {
                    // Skip inaccessible/exited processes.
                }
            }
        }
        catch
        {
            // Ignore transient process enumeration failures.
        }
        finally
        {
            if (processes is not null)
            {
                foreach (var p in processes)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }
        return found;
    }

    public static string? LocateRemoteDll()
    {
        var candidates = new List<string>();

        foreach (var root in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, root);
                using var uninstall = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;

                foreach (var subName in uninstall.GetSubKeyNames())
                {
                    if (!subName.StartsWith("VB:Voicemeeter", StringComparison.OrdinalIgnoreCase)) continue;
                    using var sub = uninstall.OpenSubKey(subName);
                    var installLocation = sub?.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrWhiteSpace(installLocation))
                    {
                        candidates.Add(Path.Combine(installLocation.Trim().Trim('"'), "VoicemeeterRemote64.dll"));
                    }

                    var rawUninstall = sub?.GetValue("UninstallString") as string;
                    var exePath = ExtractExecutablePath(rawUninstall);
                    if (!string.IsNullOrWhiteSpace(exePath) &&
                        !Path.GetFileName(exePath).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        var dir = Path.GetDirectoryName(exePath);
                        if (!string.IsNullOrWhiteSpace(dir))
                        {
                            candidates.Add(Path.Combine(dir, "VoicemeeterRemote64.dll"));
                        }
                    }
                }
            }
            catch
            {
                // Ignore inaccessible registry hives.
            }
        }

        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(pf86))
        {
            candidates.Add(Path.Combine(pf86, "VB", "Voicemeeter", "VoicemeeterRemote64.dll"));
        }
        if (!string.IsNullOrWhiteSpace(pf))
        {
            candidates.Add(Path.Combine(pf, "VB", "Voicemeeter", "VoicemeeterRemote64.dll"));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    public bool EnsureConnected()
    {
        if (_disposed) return false;
        if (!EnsureDllLoaded()) return false;

        if (!_loggedIn)
        {
            var code = _login!();
            // 0 = OK (connected), 1 = OK (Voicemeeter app not running), -1 = error, -2 = already logged in
            if (code is 0 or 1)
            {
                _loggedIn = true;
                IsConnected = code == 0;
                if (IsConnected && _getType is not null && _getType(out var vmType) == 0)
                {
                    VoicemeeterType = vmType;
                }
                if (code != _lastLoginCode)
                {
                    _lastLoginCode = code;
                    _logger.Info($"Voicemeeter login result={code}, connected={IsConnected}, type={VoicemeeterType}, dll={DllPath}");
                }
                return IsConnected;
            }

            if (code == -2)
            {
                _loggedIn = true;
                var probe = _isDirty?.Invoke() ?? -1;
                IsConnected = probe >= 0;
                if (IsConnected && _getType is not null && _getType(out var vmType) == 0)
                {
                    VoicemeeterType = vmType;
                }
                return IsConnected;
            }

            if (code != _lastLoginCode)
            {
                _lastLoginCode = code;
                _logger.Warn($"VBVMR_Login returned {code}");
            }
            IsConnected = false;
            return false;
        }

        // Lightweight health probe.
        var dirty = _isDirty?.Invoke() ?? -1;
        if (dirty >= 0)
        {
            var wasConnected = IsConnected;
            IsConnected = true;
            if (!wasConnected)
            {
                if (_getType is not null && _getType(out var vmType) == 0)
                {
                    VoicemeeterType = vmType;
                }
                _logger.Info($"Voicemeeter connected (type={VoicemeeterType}).");
            }
            return true;
        }

        // Remote reports disconnected or not running; allow subsequent relogin cleanly.
        if (IsConnected)
        {
            _logger.Warn($"Voicemeeter health check disconnected (rc={dirty}). Will retry.");
        }
        IsConnected = false;
        VoicemeeterType = 0;

        if (dirty < 0)
        {
            try { _ = _logout?.Invoke(); } catch { }
            _loggedIn = false;
        }
        return false;
    }

    public bool RestartAudioEngine()
    {
        if (!EnsureConnected() || _setFloat is null) return false;
        var rc = _setFloat("Command.Restart", 1.0f);
        _logger.Info($"Command.Restart sent (rc={rc}).");
        if (rc < 0)
        {
            IsConnected = false;
        }
        return rc == 0;
    }

    public bool TryGetHardwareOutputDeviceNames(out IReadOnlyList<string> names)
    {
        var list = new List<string>();
        names = list;
        if (!IsConnected || _getStringW is null) return false;

        // Refresh Voicemeeter shared-memory cache before reading string parameters.
        var dirty = _isDirty?.Invoke() ?? -1;
        if (dirty < 0)
        {
            IsConnected = false;
            return false;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var busCount = OutputMuteGuardPolicy.GetHardwareBusCount(VoicemeeterType);
        for (var i = 0; i < busCount; i++)
        {
            var sb = new StringBuilder(512);
            var rc = _getStringW($"Bus[{i}].device.name", sb);
            if (rc != 0) continue;

            var name = sb.ToString().Trim();
            if (string.IsNullOrEmpty(name) || name == "-") continue;
            if (seen.Add(name))
            {
                list.Add(name);
            }
        }
        return true;
    }

    public void SyncFaders(int volumePercent, bool isMuted, GuardConfig config)
    {
        if (!config.HasFaderSyncTargets) return;
        if (!EnsureConnected() || _setFloat is null) return;

        var gainDb = (float)VolumeCurve.PercentToGainDb(
            volumePercent,
            config.GainMinDb,
            config.GainMaxDb,
            config.LimitDbGainTo0,
            config.LinearVolumeScale);

        foreach (var strip in config.SyncedStrips)
        {
            if (!TrySetFloatChecked($"Strip[{strip}].Gain", gainDb)) return;
            if (config.SyncMute && !TrySetFloatChecked($"Strip[{strip}].Mute", isMuted ? 1.0f : 0.0f)) return;
        }

        foreach (var bus in config.SyncedBuses)
        {
            if (!TrySetFloatChecked($"Bus[{bus}].Gain", gainDb)) return;
            if (config.SyncMute && !TrySetFloatChecked($"Bus[{bus}].Mute", isMuted ? 1.0f : 0.0f)) return;
        }
    }

    private bool TrySetFloatChecked(string paramName, float value)
    {
        var rc = _setFloat!(paramName, value);
        if (rc < 0)
        {
            _logger.Warn($"VBVMR_SetParameterFloat('{paramName}') failed (rc={rc}); marking disconnected.");
            IsConnected = false;
            return false;
        }
        return true;
    }

    private bool EnsureDllLoaded()
    {
        if (_dllHandle != IntPtr.Zero) return true;

        DllPath = LocateRemoteDll();
        if (string.IsNullOrWhiteSpace(DllPath))
        {
            return false;
        }

        if (!NativeLibrary.TryLoad(DllPath, out var handle))
        {
            _logger.Warn($"Failed to load {DllPath}");
            return false;
        }

        if (!TryBindExport(handle, "VBVMR_Login", out VbvmrLoginDelegate? login) ||
            !TryBindExport(handle, "VBVMR_Logout", out VbvmrLogoutDelegate? logout) ||
            !TryBindExport(handle, "VBVMR_GetVoicemeeterType", out VbvmrGetTypeDelegate? getType) ||
            !TryBindExport(handle, "VBVMR_IsParametersDirty", out VbvmrIsDirtyDelegate? isDirty) ||
            !TryBindExport(handle, "VBVMR_SetParameterFloat", out VbvmrSetParameterFloatDelegate? setFloat))
        {
            _logger.Warn($"Missing required exports in {DllPath}");
            NativeLibrary.Free(handle);
            return false;
        }

        if (!TryBindExport(handle, "VBVMR_GetParameterStringW", out VbvmrGetParameterStringWDelegate? getStringW))
        {
            _logger.Warn($"Optional export VBVMR_GetParameterStringW not found in {DllPath}; output mute guard will rely on configured keywords only.");
        }

        _login = login;
        _logout = logout;
        _getType = getType;
        _isDirty = isDirty;
        _setFloat = setFloat;
        _getStringW = getStringW;
        _dllHandle = handle;
        return true;
    }

    private static string? ExtractExecutablePath(string? rawCommand)
    {
        if (string.IsNullOrWhiteSpace(rawCommand)) return null;
        var s = rawCommand.Trim();
        if (s.StartsWith('"'))
        {
            var endQuote = s.IndexOf('"', 1);
            return endQuote > 1 ? s[1..endQuote] : s.Trim('"');
        }
        var exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx >= 0)
        {
            return s[..(exeIdx + 4)];
        }
        return s;
    }

    private static bool TryBindExport<T>(IntPtr handle, string exportName, out T? fn) where T : Delegate
    {
        fn = null;
        if (!NativeLibrary.TryGetExport(handle, exportName, out var proc))
        {
            return false;
        }
        fn = Marshal.GetDelegateForFunctionPointer<T>(proc);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_loggedIn && _logout is not null)
        {
            try { _ = _logout(); } catch { }
        }
        _loggedIn = false;
        IsConnected = false;

        _login = null;
        _logout = null;
        _getType = null;
        _isDirty = null;
        _setFloat = null;
        _getStringW = null;

        if (_dllHandle != IntPtr.Zero)
        {
            try { NativeLibrary.Free(_dllHandle); } catch { }
            _dllHandle = IntPtr.Zero;
        }
    }
}
