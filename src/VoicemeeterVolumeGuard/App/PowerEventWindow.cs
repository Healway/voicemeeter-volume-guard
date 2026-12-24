namespace VoicemeeterVolumeGuard.App;

/// <summary>
/// Hidden top-level Win32 tool window that receives WM_POWERBROADCAST directly.
/// Unlike message-only (HWND_MESSAGE) windows, top-level invisible windows DO receive
/// system broadcast notifications and are independent of Windows display language.
/// </summary>
internal sealed class PowerEventWindow : NativeWindow, IDisposable
{
    private const int WM_POWERBROADCAST = 0x0218;
    private const int PBT_APMRESUMESUSPEND = 0x0007;
    private const int PBT_APMRESUMEAUTOMATIC = 0x0012;

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private readonly Action _onResume;
    private long _lastResumeTickMs = long.MinValue / 2;
    private bool _disposed;

    public PowerEventWindow(Action onResume)
    {
        _onResume = onResume;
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
        }

        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (Handle != IntPtr.Zero)
        {
            DestroyHandle();
        }
    }
}
