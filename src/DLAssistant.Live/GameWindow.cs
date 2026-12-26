using System.Diagnostics;
using System.Runtime.InteropServices;
using DLAssistant.Core;

namespace DLAssistant.Live;

/// <summary>Verify the foreground game's executable and exact borderless client area.</summary>
public sealed record GameWindow(nint Handle, uint Pid, int X, int Y, int Width, int Height)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Monitor { public int Size; public Rect Bounds, Work; public int Flags; }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint="GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(nint monitor, ref Monitor details);

    public bool IsForeground()
        => Handle == GetForegroundWindow() && !IsIconic(Handle) &&
           GetWindowThreadProcessId(Handle, out uint process) != 0 && process == Pid;

    // The monitor nearest the settings window is a preview only. Find verifies
    // the actual foreground game against its own monitor, even on mixed-DPI PCs.
    public static (int Width, int Height)? MonitorSize(nint window)
    {
        const uint nearest = 2;
        var info = new Monitor { Size = Marshal.SizeOf<Monitor>() };
        if (window == 0 || !GetMonitorInfo(MonitorFromWindow(window, nearest), ref info))
            return null;
        return (info.Bounds.Right - info.Bounds.Left, info.Bounds.Bottom - info.Bounds.Top);
    }

    public static GameWindow? Find(ScreenRatio ratio = ScreenRatio.Auto)
    {
        var handle = GetForegroundWindow();
        if (handle == 0 || IsIconic(handle) || GetWindowThreadProcessId(handle, out uint pid) == 0)
            return null;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            if (!process.ProcessName.Equals("deadlock", StringComparison.OrdinalIgnoreCase) ||
                process.MainModule?.FileName.EndsWith(@"\game\bin\win64\deadlock.exe",
                    StringComparison.OrdinalIgnoreCase) != true)
                return null;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        { return null; }
        var origin = new Point();
        var monitor = new Monitor { Size = Marshal.SizeOf<Monitor>() };
        if (!GetClientRect(handle, out var rect) || !ClientToScreen(handle, ref origin) ||
            !GetMonitorInfo(MonitorFromWindow(handle, 0), ref monitor))
            return null;
        if (origin.X != monitor.Bounds.Left || origin.Y != monitor.Bounds.Top ||
            origin.X + rect.Right != monitor.Bounds.Right || origin.Y + rect.Bottom != monitor.Bounds.Bottom)
            throw new InvalidOperationException("请将 Deadlock 设为无边框全屏，覆盖游戏所在显示器。");
        ScreenRatios.Validate(rect.Right, rect.Bottom, ratio);
        var window = new GameWindow(handle, pid, origin.X, origin.Y, rect.Right, rect.Bottom);
        return window.IsForeground() ? window : null;
    }
}
