using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Kitecue.App;

/// <summary>
/// Registers global hotkeys (main talk shortcut + emergency stop shortcut) via RegisterHotKey,
/// detects registration conflicts, and supports hold-to-talk key-release polling.
/// </summary>
public sealed class HotkeyManager : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_SPACE = 0x20;
    private const uint VK_BACK = 0x08;
    private const uint VK_ESCAPE = 0x1B;

    private const int IdTalk = 0x4B01;
    private const int IdStop = 0x4B02;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private HwndSource? _source;
    private nint _hwnd;
    private uint _talkVk = VK_SPACE;
    private DispatcherTimer? _holdPollTimer;
    private bool _isHoldingTalk;
    private bool _disposed;

    public bool TalkHotkeyRegistered { get; private set; }
    public bool StopHotkeyRegistered { get; private set; }
    public string TalkHotkeyLabel { get; private set; } = "Ctrl+Alt+Space";
    public string StopHotkeyLabel { get; private set; } = "Ctrl+Alt+Backspace";
    public string? ConflictMessage { get; private set; }

    public event Action? TalkPressed;
    public event Action? TalkReleased;
    public event Action? EmergencyStopPressed;

    public void Attach(Window hostWindow, uint talkModifiers = MOD_CONTROL | MOD_ALT, uint talkVk = VK_SPACE, string talkLabel = "Ctrl+Alt+Space")
    {
        var helper = new WindowInteropHelper(hostWindow);
        _hwnd = helper.EnsureHandle();
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        _talkVk = talkVk;
        TalkHotkeyLabel = talkLabel;

        TalkHotkeyRegistered = RegisterHotKey(_hwnd, IdTalk, talkModifiers | MOD_NOREPEAT, talkVk);
        if (!TalkHotkeyRegistered)
        {
            ConflictMessage = $"Hotkey '{talkLabel}' is already in use by another app. Choose an alternate shortcut in Settings.";
        }
        else
        {
            ConflictMessage = null;
        }

        StopHotkeyRegistered = RegisterHotKey(_hwnd, IdStop, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_BACK);
        if (!StopHotkeyRegistered)
        {
            StopHotkeyRegistered = RegisterHotKey(_hwnd, IdStop, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_ESCAPE);
            if (StopHotkeyRegistered) StopHotkeyLabel = "Ctrl+Alt+Esc";
        }

        _holdPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
        _holdPollTimer.Tick += (_, _) =>
        {
            if (!_isHoldingTalk) return;
            bool down = (GetAsyncKeyState((int)_talkVk) & 0x8000) != 0;
            if (!down)
            {
                _isHoldingTalk = false;
                _holdPollTimer.Stop();
                TalkReleased?.Invoke();
            }
        };
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == IdStop)
            {
                EmergencyStopPressed?.Invoke();
                handled = true;
            }
            else if (id == IdTalk)
            {
                _isHoldingTalk = true;
                _holdPollTimer?.Start();
                TalkPressed?.Invoke();
                handled = true;
            }
        }
        return nint.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _holdPollTimer?.Stop();
        if (_hwnd != 0)
        {
            if (TalkHotkeyRegistered) UnregisterHotKey(_hwnd, IdTalk);
            if (StopHotkeyRegistered) UnregisterHotKey(_hwnd, IdStop);
        }
        _source?.RemoveHook(WndProc);
    }
}
