using System.Runtime.InteropServices;
using VoicemeeterVolumeGuard.Core.Logging;
using VoicemeeterVolumeGuard.Core.StateMachine;

namespace VoicemeeterVolumeGuard.Audio;

internal sealed record EndpointSnapshot(
    long Generation,
    string DeviceId,
    string DeviceName,
    int VolumePercent,
    bool IsMuted,
    bool VolumeReadSucceeded);

/// <summary>
/// Owns all WASAPI COM objects. Must be accessed exclusively from a single MTA worker thread.
/// Callbacks only emit lightweight events without touching COM setters or Voicemeeter DLL.
/// </summary>
internal sealed class WasapiVolumeMonitor : IDisposable
{
    private readonly RotatingFileLogger _logger;
    private readonly Action<long, int, bool, Guid> _onVolumeChanged;
    private readonly Action<string?> _onDefaultDeviceChanged;
    private readonly Action<string>? _onAudioDeviceReconnected;

    private IMMDeviceEnumerator? _enumerator;
    private IMMNotificationClient? _notificationClient;
    private IMMDevice? _currentDevice;
    private IAudioEndpointVolume? _endpointVolume;
    private IAudioEndpointVolumeCallback? _volumeCallback;
    private long _endpointGeneration;
    private bool _disposed;

    public bool NotificationCallbackRegistered { get; private set; }
    public long EndpointGeneration => _endpointGeneration;
    public string CurrentDeviceId { get; private set; } = string.Empty;
    public string CurrentDeviceName { get; private set; } = string.Empty;

    public WasapiVolumeMonitor(
        RotatingFileLogger logger,
        Action<long, int, bool, Guid> onVolumeChanged,
        Action<string?> onDefaultDeviceChanged,
        Action<string>? onAudioDeviceReconnected = null)
    {
        _logger = logger;
        _onVolumeChanged = onVolumeChanged;
        _onDefaultDeviceChanged = onDefaultDeviceChanged;
        _onAudioDeviceReconnected = onAudioDeviceReconnected;
    }

    public EndpointSnapshot? InitializeAndBindDefault()
    {
        ThrowIfDisposed();

        if (_enumerator is null)
        {
            var type = Type.GetTypeFromCLSID(CoreAudioGuids.MMDeviceEnumeratorClsid, throwOnError: true)!;
            _enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(type)!;
            _notificationClient = new NotificationClientSink(_onDefaultDeviceChanged, _onAudioDeviceReconnected);
            var hr = _enumerator.RegisterEndpointNotificationCallback(_notificationClient);
            NotificationCallbackRegistered = hr == 0;
            if (!NotificationCallbackRegistered)
            {
                _logger.Warn($"RegisterEndpointNotificationCallback failed: 0x{hr:X8}");
            }
        }

        return RebindDefaultEndpoint();
    }

    public string? TryGetCurrentDefaultDeviceId()
    {
        if (_disposed || _enumerator is null) return null;
        IMMDevice? device = null;
        try
        {
            var hr = _enumerator.GetDefaultAudioEndpoint(EDataFlow.ERender, ERole.EConsole, out device);
            if (hr != 0 || device is null) return null;
            return device.GetId(out var id) == 0 ? id : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseCom(device);
        }
    }

    /// <summary>
    /// Resolves a device ID to its friendly name only if it is an audio render (playback) endpoint.
    /// Returns null for capture devices, unknown IDs, or COM errors. Must be called on the MTA worker thread.
    /// </summary>
    public string? TryGetRenderDeviceFriendlyName(string deviceId)
    {
        if (_disposed || _enumerator is null || string.IsNullOrWhiteSpace(deviceId)) return null;
        IMMDevice? device = null;
        try
        {
            var hr = _enumerator.GetDevice(deviceId, out device);
            if (hr != 0 || device is null) return null;

            if (device is not IMMEndpoint endpoint) return null;
            hr = endpoint.GetDataFlow(out var flow);
            if (hr != 0 || flow != EDataFlow.ERender) return null;

            var name = ReadFriendlyName(device);
            // Return null if friendly name cannot be read so virtual Voicemeeter endpoints can't bypass filtering.
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseCom(device);
        }
    }

    public EndpointSnapshot? RebindDefaultEndpoint()
    {
        ThrowIfDisposed();
        ReleaseCurrentEndpoint();

        if (_enumerator is null) return null;

        var hr = _enumerator.GetDefaultAudioEndpoint(EDataFlow.ERender, ERole.EConsole, out var device);
        if (hr != 0 || device is null)
        {
            if (hr != CoreAudioGuids.E_NOTFOUND)
            {
                _logger.Warn($"GetDefaultAudioEndpoint failed: 0x{hr:X8}");
            }
            return null;
        }

        IMMDevice? localDevice = device;
        object? rawVolObj = null;
        IAudioEndpointVolume? localEndpointVolume = null;
        try
        {
            localDevice.GetId(out var deviceId);
            var friendlyName = ReadFriendlyName(localDevice);
            var iid = CoreAudioGuids.IAudioEndpointVolumeIid;
            hr = localDevice.Activate(ref iid, ClsCtx.All, IntPtr.Zero, out rawVolObj);
            if (hr != 0 || rawVolObj is not IAudioEndpointVolume endpointVolume)
            {
                _logger.Warn($"IMMDevice.Activate(IAudioEndpointVolume) failed: 0x{hr:X8}");
                return null;
            }

            localEndpointVolume = endpointVolume;
            rawVolObj = null;

            var generation = Interlocked.Increment(ref _endpointGeneration);
            var callback = new EndpointVolumeCallbackSink(generation, _onVolumeChanged);
            hr = localEndpointVolume.RegisterControlChangeNotify(callback);
            if (hr != 0)
            {
                _logger.Warn($"RegisterControlChangeNotify failed: 0x{hr:X8}");
                return null;
            }

            // Transfer ownership to instance fields atomically.
            _currentDevice = localDevice;
            localDevice = null;
            _endpointVolume = localEndpointVolume;
            localEndpointVolume = null;
            _volumeCallback = callback;

            CurrentDeviceId = deviceId ?? string.Empty;
            CurrentDeviceName = string.IsNullOrWhiteSpace(friendlyName) ? CurrentDeviceId : friendlyName;

            var snap = ReadCurrentVolumeInternal();
            if (snap is null)
            {
                return new EndpointSnapshot(generation, CurrentDeviceId, CurrentDeviceName, 0, false, VolumeReadSucceeded: false);
            }

            return new EndpointSnapshot(generation, CurrentDeviceId, CurrentDeviceName, snap.Value.percent, snap.Value.muted, VolumeReadSucceeded: true);
        }
        catch (Exception ex)
        {
            _logger.Error("RebindDefaultEndpoint failed", ex);
            ReleaseCurrentEndpoint();
            return null;
        }
        finally
        {
            ReleaseCom(rawVolObj);
            ReleaseCom(localEndpointVolume);
            ReleaseCom(localDevice);
        }
    }

    public (int percent, bool muted)? TryReadVolume()
    {
        if (_disposed || _endpointVolume is null) return null;
        return ReadCurrentVolumeInternal();
    }

    public bool TrySetVolumePercent(int percent, out bool deviceInvalidated)
    {
        deviceInvalidated = false;
        if (_disposed || _endpointVolume is null) return false;

        var scalar = Math.Clamp(percent, 0, 100) / 100.0f;
        var ctx = VolumeGuardStateMachine.SelfEventContext;
        try
        {
            var hr = _endpointVolume.SetMasterVolumeLevelScalar(scalar, ref ctx);
            if (hr == CoreAudioGuids.AUDCLNT_E_DEVICE_INVALIDATED)
            {
                deviceInvalidated = true;
                return false;
            }
            if (hr != 0)
            {
                _logger.Warn($"SetMasterVolumeLevelScalar({percent}%) failed: 0x{hr:X8}");
                return false;
            }
            return true;
        }
        catch (COMException ex)
        {
            if (ex.ErrorCode == CoreAudioGuids.AUDCLNT_E_DEVICE_INVALIDATED)
            {
                deviceInvalidated = true;
            }
            _logger.Warn($"SetMasterVolumeLevelScalar COMException: 0x{ex.ErrorCode:X8}");
            return false;
        }
    }

    private (int percent, bool muted)? ReadCurrentVolumeInternal()
    {
        if (_endpointVolume is null) return null;
        try
        {
            var hrVol = _endpointVolume.GetMasterVolumeLevelScalar(out var scalar);
            var hrMute = _endpointVolume.GetMute(out var muted);
            if (hrVol != 0)
            {
                _logger.Warn($"GetMasterVolumeLevelScalar failed: 0x{hrVol:X8}");
                return null;
            }

            var pct = (int)Math.Round(Math.Clamp(scalar, 0f, 1f) * 100.0, MidpointRounding.AwayFromZero);
            return (pct, hrMute == 0 && muted);
        }
        catch (COMException ex)
        {
            _logger.Warn($"ReadCurrentVolumeInternal COMException: 0x{ex.ErrorCode:X8}");
            return null;
        }
    }

    private static string ReadFriendlyName(IMMDevice device)
    {
        IPropertyStore? store = null;
        PropVariant pv = default;
        try
        {
            var hr = device.OpenPropertyStore(StorageAccessMode.Read, out store);
            if (hr != 0 || store is null) return string.Empty;

            var key = CoreAudioGuids.PkeyDeviceFriendlyName;
            hr = store.GetValue(ref key, out pv);
            if (hr != 0) return string.Empty;

            return pv.GetStringValue() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            try { pv.Clear(); } catch { }
            ReleaseCom(store);
        }
    }

    private void ReleaseCurrentEndpoint()
    {
        if (_endpointVolume is not null && _volumeCallback is not null)
        {
            try { _ = _endpointVolume.UnregisterControlChangeNotify(_volumeCallback); } catch { }
        }

        _volumeCallback = null;
        ReleaseCom(_endpointVolume);
        _endpointVolume = null;

        ReleaseCom(_currentDevice);
        _currentDevice = null;

        CurrentDeviceId = string.Empty;
        CurrentDeviceName = string.Empty;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        ReleaseCurrentEndpoint();

        if (_enumerator is not null && _notificationClient is not null)
        {
            try { _ = _enumerator.UnregisterEndpointNotificationCallback(_notificationClient); } catch { }
        }
        _notificationClient = null;
        NotificationCallbackRegistered = false;

        ReleaseCom(_enumerator);
        _enumerator = null;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(WasapiVolumeMonitor));
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is null) return;
        try
        {
            if (Marshal.IsComObject(obj))
            {
                _ = Marshal.FinalReleaseComObject(obj);
            }
        }
        catch
        {
            // Best-effort COM release.
        }
    }

    [ComVisible(true)]
    private sealed class EndpointVolumeCallbackSink(long generation, Action<long, int, bool, Guid> onVolumeChanged) : IAudioEndpointVolumeCallback
    {
        public int OnNotify(IntPtr pNotify)
        {
            if (pNotify == IntPtr.Zero) return 0;
            try
            {
                var data = Marshal.PtrToStructure<AudioVolumeNotificationData>(pNotify);
                var pct = (int)Math.Round(Math.Clamp(data.MasterVolume, 0f, 1f) * 100.0, MidpointRounding.AwayFromZero);
                onVolumeChanged(generation, pct, data.Muted, data.EventContext);
            }
            catch
            {
                // Never propagate exceptions across COM callback boundaries.
            }
            return 0;
        }
    }

    [ComVisible(true)]
    private sealed class NotificationClientSink(
        Action<string?> onDefaultDeviceChanged,
        Action<string>? onAudioDeviceReconnected) : IMMNotificationClient
    {
        private const uint DEVICE_STATE_ACTIVE = 0x00000001;

        public int OnDeviceStateChanged(string? pwstrDeviceId, uint dwNewState)
        {
            if (dwNewState == DEVICE_STATE_ACTIVE && !string.IsNullOrWhiteSpace(pwstrDeviceId))
            {
                try
                {
                    onAudioDeviceReconnected?.Invoke(pwstrDeviceId);
                }
                catch
                {
                    // Never propagate exceptions across COM callback boundaries.
                }
            }
            return 0;
        }

        public int OnDeviceAdded(string? pwstrDeviceId)
        {
            if (!string.IsNullOrWhiteSpace(pwstrDeviceId))
            {
                try
                {
                    onAudioDeviceReconnected?.Invoke(pwstrDeviceId);
                }
                catch
                {
                    // Never propagate exceptions across COM callback boundaries.
                }
            }
            return 0;
        }

        public int OnDeviceRemoved(string? pwstrDeviceId) => 0;
        public int OnPropertyValueChanged(string? pwstrDeviceId, PropertyKey key) => 0;

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? pwstrDefaultDeviceId)
        {
            if (flow == EDataFlow.ERender && role == ERole.EConsole)
            {
                try
                {
                    onDefaultDeviceChanged(pwstrDefaultDeviceId);
                }
                catch
                {
                    // Never propagate exceptions across COM callback boundaries.
                }
            }
            return 0;
        }
    }
}
