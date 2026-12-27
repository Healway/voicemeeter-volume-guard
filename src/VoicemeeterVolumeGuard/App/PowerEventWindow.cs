using System.Runtime.InteropServices;

namespace VoicemeeterVolumeGuard.App;

/// <summary>
/// Hidden top-level Win32 tool window that receives WM_POWERBROADCAST directly
/// (both sleep resume and console display OFF -> ON wake notifications).
/// Unlike message-only (HWND_MESSAGE) windows, top-level invisible windows DO receive
/// system broadcast notifications and are independent of Windows display language.
/// </summary>
internal sealed class PowerEventWindow : NativeWindow, IDisposable
{
    private const int WM_POWERBROADCAST = 0x0218;
    private const int PBT_APMRESUMESUSPEND = 0x0007;
    private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;

    private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
    private static readonly Guid ConsoleDisplayStateGuid = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr handle);

    private readonly Action _onResume;
    private readonly Action? _onDisplayWake;
    private IntPtr _displayNotifyHandle;
    private int _lastDisplayState = -1;
    private long _lastResumeTickMs = long.MinValue / 2;
    private long _lastDisplayWakeTickMs = long.MinValue / 2;
    private bool _disposed;

    public PowerEventWindow(Action onResume, Action? onDisplayWake = null, Action<string>? onWarning = null)
    {
        _onResume = onResume;
        _onDisplayWake = onDisplayWake;
        var cp = new CreateParams
        {
            Caption = "VoicemeeterVolumeGuardPowerSink",
            Parent = IntPtr.Zero,
            Style = WS_POPUP,
            ExStyle = WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            X = 0,
            Y = 0,
            Width = 0,
            Height = 0
        };
        CreateHandle(cp);

        if (_onDisplayWake is not null && Handle != IntPtr.Zero)
        {
            try
            {
                var guid = ConsoleDisplayStateGuid;
                _displayNotifyHandle = RegisterPowerSettingNotification(Handle, ref guid, DEVICE_NOTIFY_WINDOW_HANDLE);
                if (_displayNotifyHandle == IntPtr.Zero)
                {
                    onWarning?.Invoke($"RegisterPowerSettingNotification failed (win32={Marshal.GetLastWin32Error()}); display-wake auto-restart disabled.");
                }
            }
            catch (Exception ex)
            {
                _displayNotifyHandle = IntPtr.Zero;
                onWarning?.Invoke($"RegisterPowerSettingNotification threw: {ex.Message}");
            }
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_POWERBROADCAST)
        {
            var code = m.WParam.ToInt32();
            if (code is PBT_APMRESUMEAUTOMATIC or PBT_APMRESUMESUSPEND)
            {
                var nowTick = Environment.TickCount64;
                // Windows typically sends both AUTOMATIC and SUSPEND within milliseconds.
                if (nowTick - _lastResumeTickMs > 2000)
                {
                    _lastResumeTickMs = nowTick;
                    _onResume();
                }
            }
            else if (code == PBT_POWERSETTINGCHANGE && m.LParam != IntPtr.Zero)
            {
                try
                {
                    // POWERBROADCAST_SETTING layout: Guid PowerSetting (offset 0, 16B), DWORD DataLength (offset 16, 4B), BYTE Data[] (offset 20).
                    var settingGuid = Marshal.PtrToStructure<Guid>(m.LParam);
                    var dataLen = Marshal.ReadInt32(m.LParam, 16);
                    if (settingGuid == ConsoleDisplayStateGuid && dataLen >= 4)
                    {
                        var state = Marshal.ReadInt32(m.LParam, 20); // 0 = off, 1 = on, 2 = dimmed
                        if (_lastDisplayState == -1)
                        {
                            // Ignore the initial broadcast Windows emits immediately upon registration.
                            _lastDisplayState = state;
                        }
                        else
                        {
                            var nowTick = Environment.TickCount64;
                            if (_lastDisplayState == 0 && state == 1 && nowTick - _lastDisplayWakeTickMs > 3000)
                            {
                                _lastDisplayWakeTickMs = nowTick;
                                _onDisplayWake?.Invoke();
                            }
                            _lastDisplayState = state;
                        }
                    }
                }
                catch
                {
                    // Never crash window proc on malformed broadcast payloads.
                }
            }
        }

        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_displayNotifyHandle != IntPtr.Zero)
        {
            try { _ = UnregisterPowerSettingNotification(_displayNotifyHandle); } catch { }
            _displayNotifyHandle = IntPtr.Zero;
        }
        if (Handle != IntPtr.Zero)
        {
            DestroyHandle();
        }
    }
}
