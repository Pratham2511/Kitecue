using System.Runtime.InteropServices;
using Kitecue.Core;

namespace Kitecue.Windows;

/// <summary>
/// Win32 SendInput adapter that tags synthetic events with Kitecue's magic dwExtraInfo
/// and tracks owned pressed keys/buttons so ReleaseAllOwnedInput releases ONLY what Kitecue pressed.
/// </summary>
public sealed class WindowsInputController : IInput
{
    public Func<CancellationToken,Task>? BeforeTypingStep { get; set; }
    public const nuint KitecueExtraInfo = 0x4B495445; // 'KITE'
    private readonly object _ownedLock = new();
    private readonly HashSet<ushort> _ownedKeysDown = new();
    private bool _ownedLeftButtonDown;

    public Task<bool> ClickAsync(PointD screenPx, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || Win32Native.IsSecureDesktopOrLocked())
            return Task.FromResult(false);

        int vx = Win32Native.GetSystemMetrics(Win32Native.SM_XVIRTUALSCREEN);
        int vy = Win32Native.GetSystemMetrics(Win32Native.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, Win32Native.GetSystemMetrics(Win32Native.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, Win32Native.GetSystemMetrics(Win32Native.SM_CYVIRTUALSCREEN));

        int absX = (int)Math.Round(((screenPx.X - vx) * 65535.0) / vw);
        int absY = (int)Math.Round(((screenPx.Y - vy) * 65535.0) / vh);

        var moveAndDown = new Win32Native.INPUT[]
        {
            new()
            {
                type = Win32Native.INPUT_MOUSE,
                U = new Win32Native.INPUTUNION
                {
                    mi = new Win32Native.MOUSEINPUT
                    {
                        dx = absX,
                        dy = absY,
                        dwFlags = Win32Native.MOUSEEVENTF_MOVE | Win32Native.MOUSEEVENTF_ABSOLUTE | Win32Native.MOUSEEVENTF_VIRTUALDESK,
                        dwExtraInfo = KitecueExtraInfo
                    }
                }
            },
            new()
            {
                type = Win32Native.INPUT_MOUSE,
                U = new Win32Native.INPUTUNION
                {
                    mi = new Win32Native.MOUSEINPUT
                    {
                        dwFlags = Win32Native.MOUSEEVENTF_LEFTDOWN,
                        dwExtraInfo = KitecueExtraInfo
                    }
                }
            }
        };

        lock (_ownedLock) _ownedLeftButtonDown = true;
        uint sent1 = Win32Native.SendInput((uint)moveAndDown.Length, moveAndDown, Marshal.SizeOf<Win32Native.INPUT>());

        var up = new Win32Native.INPUT[]
        {
            new()
            {
                type = Win32Native.INPUT_MOUSE,
                U = new Win32Native.INPUTUNION
                {
                    mi = new Win32Native.MOUSEINPUT
                    {
                        dwFlags = Win32Native.MOUSEEVENTF_LEFTUP,
                        dwExtraInfo = KitecueExtraInfo
                    }
                }
            }
        };
        uint sent2 = Win32Native.SendInput(1, up, Marshal.SizeOf<Win32Native.INPUT>());
        lock (_ownedLock) _ownedLeftButtonDown = false;

        return Task.FromResult(sent1 == 2 && sent2 == 1);
    }

    public async Task<bool> TypeTextAsync(string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(text)) return true;
        if (cancellationToken.IsCancellationRequested || Win32Native.IsSecureDesktopOrLocked())
            return false;

        // Send one Unicode character pair per SendInput call with a brief pause so
        // Win11 WinUI3 / RichEdit text controls (like Notepad) never coalesce burst input.
        int inputSize = Marshal.SizeOf<Win32Native.INPUT>();
        nint typingWindow = Win32Native.GetForegroundWindow();
        string normalized = text.Replace("\r\n", "\n");
        foreach (char ch in normalized)
        {
            if (BeforeTypingStep != null) await BeforeTypingStep(cancellationToken).ConfigureAwait(false);
            if (typingWindow == 0 || Win32Native.GetForegroundWindow() != typingWindow) return false;
            if (cancellationToken.IsCancellationRequested || Win32Native.IsSecureDesktopOrLocked())
                return false;

            if (ch == '\n')
            {
                bool retOk = await SendHotkeyAsync([0x0D /* VK_RETURN */], cancellationToken).ConfigureAwait(false);
                if (!retOk) return false;
                await Task.Delay(12, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var pair = new Win32Native.INPUT[]
            {
                new()
                {
                    type = Win32Native.INPUT_KEYBOARD,
                    U = new Win32Native.INPUTUNION
                    {
                        ki = new Win32Native.KEYBDINPUT
                        {
                            wScan = ch,
                            dwFlags = Win32Native.KEYEVENTF_UNICODE,
                            dwExtraInfo = KitecueExtraInfo
                        }
                    }
                },
                new()
                {
                    type = Win32Native.INPUT_KEYBOARD,
                    U = new Win32Native.INPUTUNION
                    {
                        ki = new Win32Native.KEYBDINPUT
                        {
                            wScan = ch,
                            dwFlags = Win32Native.KEYEVENTF_UNICODE | Win32Native.KEYEVENTF_KEYUP,
                            dwExtraInfo = KitecueExtraInfo
                        }
                    }
                }
            };

            uint sent = Win32Native.SendInput(2, pair, inputSize);
            if (sent != 2) return false;
            await Task.Delay(7, cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    public Task<bool> SendHotkeyAsync(IReadOnlyList<ushort> virtualKeys, CancellationToken cancellationToken)
    {
        if (virtualKeys.Count == 0) return Task.FromResult(true);
        if (cancellationToken.IsCancellationRequested || Win32Native.IsSecureDesktopOrLocked())
            return Task.FromResult(false);

        var inputs = new List<Win32Native.INPUT>(virtualKeys.Count * 2);
        lock (_ownedLock)
        {
            foreach (ushort vk in virtualKeys)
            {
                _ownedKeysDown.Add(vk);
                inputs.Add(new Win32Native.INPUT
                {
                    type = Win32Native.INPUT_KEYBOARD,
                    U = new Win32Native.INPUTUNION
                    {
                        ki = new Win32Native.KEYBDINPUT { wVk = vk, dwExtraInfo = KitecueExtraInfo }
                    }
                });
            }
        }

        for (int i = virtualKeys.Count - 1; i >= 0; i--)
        {
            ushort vk = virtualKeys[i];
            inputs.Add(new Win32Native.INPUT
            {
                type = Win32Native.INPUT_KEYBOARD,
                U = new Win32Native.INPUTUNION
                {
                    ki = new Win32Native.KEYBDINPUT
                    {
                        wVk = vk,
                        dwFlags = Win32Native.KEYEVENTF_KEYUP,
                        dwExtraInfo = KitecueExtraInfo
                    }
                }
            });
        }

        uint sent = Win32Native.SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Win32Native.INPUT>());
        lock (_ownedLock)
        {
            foreach (ushort vk in virtualKeys) _ownedKeysDown.Remove(vk);
        }
        return Task.FromResult(sent == inputs.Count);
    }

    public void ReleaseAllOwnedInput()
    {
        var releases = new List<Win32Native.INPUT>();
        lock (_ownedLock)
        {
            if (_ownedLeftButtonDown)
            {
                releases.Add(new Win32Native.INPUT
                {
                    type = Win32Native.INPUT_MOUSE,
                    U = new Win32Native.INPUTUNION
                    {
                        mi = new Win32Native.MOUSEINPUT
                        {
                            dwFlags = Win32Native.MOUSEEVENTF_LEFTUP,
                            dwExtraInfo = KitecueExtraInfo
                        }
                    }
                });
                _ownedLeftButtonDown = false;
            }
            foreach (ushort vk in _ownedKeysDown)
            {
                releases.Add(new Win32Native.INPUT
                {
                    type = Win32Native.INPUT_KEYBOARD,
                    U = new Win32Native.INPUTUNION
                    {
                        ki = new Win32Native.KEYBDINPUT
                        {
                            wVk = vk,
                            dwFlags = Win32Native.KEYEVENTF_KEYUP,
                            dwExtraInfo = KitecueExtraInfo
                        }
                    }
                });
            }
            _ownedKeysDown.Clear();
        }

        if (releases.Count > 0)
        {
            Win32Native.SendInput((uint)releases.Count, releases.ToArray(), Marshal.SizeOf<Win32Native.INPUT>());
        }
    }

    private static (int AbsX, int AbsY) ToAbsolute(PointD screenPx)
    {
        int vx = Win32Native.GetSystemMetrics(Win32Native.SM_XVIRTUALSCREEN);
        int vy = Win32Native.GetSystemMetrics(Win32Native.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, Win32Native.GetSystemMetrics(Win32Native.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, Win32Native.GetSystemMetrics(Win32Native.SM_CYVIRTUALSCREEN));
        return ((int)Math.Round(((screenPx.X - vx) * 65535.0) / vw),
                (int)Math.Round(((screenPx.Y - vy) * 65535.0) / vh));
    }

    public async Task<bool> DoubleClickAsync(PointD screenPx, CancellationToken cancellationToken)
    {
        if (!await ClickAsync(screenPx, cancellationToken).ConfigureAwait(false)) return false;
        await Task.Delay(55, cancellationToken).ConfigureAwait(false);
        return await ClickAsync(screenPx, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> RightClickAsync(PointD screenPx, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || Win32Native.IsSecureDesktopOrLocked())
            return Task.FromResult(false);
        var (absX, absY) = ToAbsolute(screenPx);
        var inputs = new Win32Native.INPUT[]
        {
            new() { type = Win32Native.INPUT_MOUSE, U = new Win32Native.INPUTUNION { mi = new Win32Native.MOUSEINPUT { dx = absX, dy = absY, dwFlags = Win32Native.MOUSEEVENTF_MOVE | Win32Native.MOUSEEVENTF_ABSOLUTE | Win32Native.MOUSEEVENTF_VIRTUALDESK, dwExtraInfo = KitecueExtraInfo } } },
            new() { type = Win32Native.INPUT_MOUSE, U = new Win32Native.INPUTUNION { mi = new Win32Native.MOUSEINPUT { dwFlags = Win32Native.MOUSEEVENTF_RIGHTDOWN, dwExtraInfo = KitecueExtraInfo } } },
            new() { type = Win32Native.INPUT_MOUSE, U = new Win32Native.INPUTUNION { mi = new Win32Native.MOUSEINPUT { dwFlags = Win32Native.MOUSEEVENTF_RIGHTUP, dwExtraInfo = KitecueExtraInfo } } }
        };
        uint sent = Win32Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32Native.INPUT>());
        return Task.FromResult(sent == inputs.Length);
    }

    public Task<bool> DragAndDropAsync(PointD fromPx, PointD toPx, CancellationToken cancellationToken)
    {
        var hwnd=Win32Native.GetForegroundWindow();
        int size=Marshal.SizeOf<Win32Native.INPUT>();
        bool Send(uint flags, PointD p)
        {
            var (x,y)=ToAbsolute(p);
            Win32Native.INPUT[] batch=[new() { type=Win32Native.INPUT_MOUSE,
                U = new Win32Native.INPUTUNION { mi = new Win32Native.MOUSEINPUT {
                    dx=x, dy=y, dwFlags=flags, dwExtraInfo=KitecueExtraInfo } } }];
            return Win32Native.SendInput(1,batch,size)==1;
        }
        bool Move(PointD p) => Send(Win32Native.MOUSEEVENTF_MOVE | Win32Native.MOUSEEVENTF_ABSOLUTE |
            Win32Native.MOUSEEVENTF_VIRTUALDESK,p);
        bool Active() => hwnd!=0 && hwnd==Win32Native.GetForegroundWindow() && !Win32Native.IsSecureDesktopOrLocked();
        bool Press()
        {
            lock(_ownedLock)
            {
                if (!Active() || cancellationToken.IsCancellationRequested || _ownedLeftButtonDown) return false;
                return _ownedLeftButtonDown=Send(Win32Native.MOUSEEVENTF_LEFTDOWN,fromPx);
            }
        }
        bool Release()
        {
            lock(_ownedLock)
            {
                if (!_ownedLeftButtonDown || !Send(Win32Native.MOUSEEVENTF_LEFTUP,toPx)) return false;
                _ownedLeftButtonDown=false;
                return true;
            }
        }
        return TraceDragAsync(fromPx,toPx,Active,Move,Press,Release,cancellationToken);
    }

    internal static async Task<bool> TraceDragAsync(PointD from, PointD to, Func<bool> active,
        Func<PointD,bool> move, Func<bool> press, Func<bool> release, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!active() || !move(from)) return false;
        await Task.Delay(35,ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!active() || !press()) return false;
        bool released=false;
        try
        {
            await Task.Delay(50,ct).ConfigureAwait(false);
            // Let the target process pointer crossings and drag-enter before button-up.
            for(int i=1;i<=12;i++)
            {
                ct.ThrowIfCancellationRequested();
                double t=i/12.0;
                if (!active() || !move(new PointD(from.X+(to.X-from.X)*t,from.Y+(to.Y-from.Y)*t))) return false;
                await Task.Delay(i==12?55:14,ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            if (!active()) return false;
            released=release();
            return released;
        }
        finally { if (!released) release(); }
    }

    public Task<bool> MouseScrollAsync(PointD screenPx, int wheelDelta, CancellationToken cancellationToken)
        => Wheel(screenPx,wheelDelta,false,cancellationToken);
    public Task<bool> HorizontalScrollAsync(PointD screenPx, int wheelDelta, CancellationToken cancellationToken)
        => Wheel(screenPx,wheelDelta,true,cancellationToken);
    private static Task<bool> Wheel(PointD screenPx,int wheelDelta,bool horizontal,CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || Win32Native.IsSecureDesktopOrLocked())
            return Task.FromResult(false);
        var (absX, absY) = ToAbsolute(screenPx);
        var inputs = new Win32Native.INPUT[]
        {
            new() { type = Win32Native.INPUT_MOUSE, U = new Win32Native.INPUTUNION { mi = new Win32Native.MOUSEINPUT { dx = absX, dy = absY, dwFlags = Win32Native.MOUSEEVENTF_MOVE | Win32Native.MOUSEEVENTF_ABSOLUTE | Win32Native.MOUSEEVENTF_VIRTUALDESK, dwExtraInfo = KitecueExtraInfo } } },
            new() { type = Win32Native.INPUT_MOUSE, U = new Win32Native.INPUTUNION { mi = new Win32Native.MOUSEINPUT { mouseData = unchecked((uint)wheelDelta), dwFlags = horizontal ? 0x1000u : Win32Native.MOUSEEVENTF_WHEEL, dwExtraInfo = KitecueExtraInfo } } }
        };
        uint sent = Win32Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32Native.INPUT>());
        return Task.FromResult(sent == inputs.Length);
    }
}

/// <summary>
/// Detects real human mouse movement (> threshold px) or real keypresses during automation
/// using low-level hooks while ignoring Kitecue's own injected events.
/// </summary>
public sealed class TakeoverMonitor : IDisposable
{
    private readonly double _jitterThresholdPx;
    private readonly Func<bool> _isActingProvider;
    private Win32Native.LowLevelHookProc? _mouseProc;
    private Win32Native.LowLevelHookProc? _keyProc;
    private nint _mouseHook;
    private nint _keyHook;
    private bool _hasAnchor;
    private Win32Native.POINT _anchorPt;
    private bool _disposed;

    public TakeoverMonitor(Func<bool> isActingProvider, double jitterThresholdPx = 10.0)
    {
        _isActingProvider = isActingProvider;
        _jitterThresholdPx = jitterThresholdPx;
    }

    public event Action<string>? UserTakeoverDetected;

    public void InstallOnCurrentUiThread()
    {
        if (_mouseHook != 0) return;
        nint mod = Win32Native.GetModuleHandle(null);
        _mouseProc = MouseHookCallback;
        _keyProc = KeyHookCallback;
        _mouseHook = Win32Native.SetWindowsHookEx(Win32Native.WH_MOUSE_LL, _mouseProc, mod, 0);
        _keyHook = Win32Native.SetWindowsHookEx(Win32Native.WH_KEYBOARD_LL, _keyProc, mod, 0);
    }

    public void ResetMouseAnchor() => _hasAnchor = false;

    private nint MouseHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && _isActingProvider())
        {
            var data = Marshal.PtrToStructure<Win32Native.MSLLHOOKSTRUCT>(lParam);
            bool injected = (data.flags & Win32Native.LLMHF_INJECTED) != 0 || data.dwExtraInfo == WindowsInputController.KitecueExtraInfo;
            if (!injected)
            {
                int msg = (int)wParam;
                if (msg is Win32Native.WM_LBUTTONDOWN or Win32Native.WM_RBUTTONDOWN)
                {
                    UserTakeoverDetected?.Invoke("User clicked mouse during automation.");
                }
                else if (msg == Win32Native.WM_MOUSEMOVE)
                {
                    if (!_hasAnchor)
                    {
                        _anchorPt = data.pt;
                        _hasAnchor = true;
                    }
                    else
                    {
                        double dx = data.pt.X - _anchorPt.X;
                        double dy = data.pt.Y - _anchorPt.Y;
                        if (Math.Sqrt(dx * dx + dy * dy) > _jitterThresholdPx)
                        {
                            _anchorPt = data.pt;
                            UserTakeoverDetected?.Invoke("User moved mouse during automation.");
                        }
                    }
                }
            }
        }
        else
        {
            _hasAnchor = false;
        }
        return Win32Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private nint KeyHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && _isActingProvider() && ((int)wParam is Win32Native.WM_KEYDOWN or Win32Native.WM_SYSKEYDOWN))
        {
            var data = Marshal.PtrToStructure<Win32Native.KBDLLHOOKSTRUCT>(lParam);
            bool injected = (data.flags & Win32Native.LLKHF_INJECTED) != 0 || data.dwExtraInfo == WindowsInputController.KitecueExtraInfo;
            if (!injected)
            {
                UserTakeoverDetected?.Invoke($"User pressed key VK=0x{data.vkCode:X2} during automation.");
            }
        }
        return Win32Native.CallNextHookEx(_keyHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_mouseHook != 0) { Win32Native.UnhookWindowsHookEx(_mouseHook); _mouseHook = 0; }
        if (_keyHook != 0) { Win32Native.UnhookWindowsHookEx(_keyHook); _keyHook = 0; }
    }
}
