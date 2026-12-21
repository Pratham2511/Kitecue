using System.Runtime.InteropServices;
using Kitecue.Core;

namespace Kitecue.Windows;

public static class MonitorHelpers
{
    private const uint MONITORINFOF_PRIMARY = 1;
    private const int MDT_EFFECTIVE_DPI = 0;

    public static IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var list = new List<MonitorInfo>();
        Win32Native.EnumDisplayMonitors(0, 0, (nint hMon, nint _, ref Win32Native.RECT _, nint _) =>
        {
            var mi = new Win32Native.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32Native.MONITORINFOEX>() };
            if (Win32Native.GetMonitorInfo(hMon, ref mi))
            {
                uint dpiX = 96, dpiY = 96;
                try
                {
                    if (Win32Native.GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint x, out uint y) == 0)
                    {
                        dpiX = x;
                        dpiY = y;
                    }
                }
                catch { /* fallback 96 */ }

                var bounds = new RectD(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Width, mi.rcMonitor.Height);
                var work = new RectD(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Width, mi.rcWork.Height);
                list.Add(new MonitorInfo(mi.szDevice, bounds, work, dpiX, dpiY, (mi.dwFlags & MONITORINFOF_PRIMARY) != 0));
            }
            return true;
        }, 0);
        return list;
    }

    public static nint GetForegroundHwnd() => Win32Native.GetForegroundWindow();

    public static RectD GetWindowBoundsPx(nint hwnd)
    {
        if (hwnd != 0 && Win32Native.GetWindowRect(hwnd, out var r))
            return new RectD(r.Left, r.Top, Math.Max(0, r.Width), Math.Max(0, r.Height));
        return default;
    }

    public static bool ExcludeWindowFromCapture(nint hwnd)
    {
        if (hwnd == 0) return false;
        return Win32Native.SetWindowDisplayAffinity(hwnd, Win32Native.WDA_EXCLUDEFROMCAPTURE);
    }

    public static bool SetWindowCaptureAffinity(nint hwnd, bool excludeFromCapture)
    {
        if (hwnd == 0) return false;
        return Win32Native.SetWindowDisplayAffinity(hwnd, excludeFromCapture ? Win32Native.WDA_EXCLUDEFROMCAPTURE : Win32Native.WDA_NONE);
    }

    public static void ApplyNonActivatingStyles(nint hwnd, bool clickThrough)
    {
        if (hwnd == 0) return;
        int ex = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_EXSTYLE);
        ex |= Win32Native.WS_EX_NOACTIVATE | Win32Native.WS_EX_TOOLWINDOW;
        if (clickThrough)
        {
            ex |= Win32Native.WS_EX_TRANSPARENT | Win32Native.WS_EX_LAYERED;
        }
        Win32Native.SetWindowLong(hwnd, Win32Native.GWL_EXSTYLE, ex);
    }

    public static void SetWindowActivating(nint hwnd, bool canActivate)
    {
        if (hwnd == 0) return;
        int ex = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_EXSTYLE);
        if (canActivate) ex &= ~Win32Native.WS_EX_NOACTIVATE;
        else ex |= Win32Native.WS_EX_NOACTIVATE;
        Win32Native.SetWindowLong(hwnd, Win32Native.GWL_EXSTYLE, ex);
    }

    public static bool TryFocusWindow(nint hwnd)
    {
        if (hwnd == 0 || Win32Native.IsSecureDesktopOrLocked()) return false;
        if (Win32Native.IsIconic(hwnd))
        {
            Win32Native.ShowWindow(hwnd, Win32Native.SW_RESTORE);
        }

        nint fg = Win32Native.GetForegroundWindow();
        if (fg == hwnd) return true;

        uint currentThread = Win32Native.GetCurrentThreadId();
        uint fgThread = fg != 0 ? Win32Native.GetWindowThreadProcessId(fg, out _) : 0;
        uint targetThread = Win32Native.GetWindowThreadProcessId(hwnd, out uint targetPid);

        Win32Native.AllowSetForegroundWindow((int)targetPid);
        bool attachedFg = fgThread != 0 && fgThread != currentThread && Win32Native.AttachThreadInput(currentThread, fgThread, true);
        bool attachedTarget = targetThread != 0 && targetThread != currentThread && Win32Native.AttachThreadInput(currentThread, targetThread, true);
        try
        {
            Win32Native.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachedTarget) Win32Native.AttachThreadInput(currentThread, targetThread, false);
            if (attachedFg) Win32Native.AttachThreadInput(currentThread, fgThread, false);
        }

        return Win32Native.GetForegroundWindow() == hwnd;
    }
}
