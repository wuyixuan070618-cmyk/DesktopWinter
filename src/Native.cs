using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
namespace DesktopWinter;
internal static class Native
{
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L,T,R,B; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X,Y; }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public RECT Monitor, Work; public uint Flags; }
    delegate bool EnumProc(IntPtr h, IntPtr p);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, IntPtr p);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT point, uint flags);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder b, int n);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int index, int value);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] static extern bool GetLayeredWindowAttributes(IntPtr h, out uint key, out byte alpha, out uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h,int a,out RECT r,int size);
    [DllImport("dwmapi.dll", EntryPoint="DwmGetWindowAttribute")] static extern int DwmGetInt(IntPtr h,int a,out int r,int size);
    const int Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;

    internal sealed class WindowChanges : IDisposable
    {
        delegate void WinEvent(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time);
        [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module,
            WinEvent callback, uint process, uint thread, uint flags);
        [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);

        const uint Foreground = 0x0003, Destroy = 0x8001, Reorder = 0x8004, LocationChange = 0x800B;
        const uint SkipOwnProcess = 2, RootWindow = 2; // Out-of-context delivery is the default.
        readonly IntPtr[] hooks;
        readonly WinEvent callback;
        public bool Available { get; private set; }

        public WindowChanges(Action<IntPtr, bool> changed, Action<bool>? dragging = null)
        {
            callback = (_, kind, window, objectId, childId, _, _) =>
            {
                if (window == IntPtr.Zero || objectId != 0 || childId != 0 ||
                    (kind != Destroy && GetAncestor(window, RootWindow) != window)) return;
                if (kind is 0x000A or 0x000B) dragging?.Invoke(kind == 0x000A);
                else changed(window, kind == LocationChange);
            };
            hooks = new[] { Watch(Foreground, Foreground), Watch(Destroy, Reorder), Watch(LocationChange, LocationChange),
                dragging == null ? IntPtr.Zero : Watch(0x000A, 0x000B) };
            Available = hooks[0] != IntPtr.Zero && hooks[1] != IntPtr.Zero && hooks[2] != IntPtr.Zero;
            if (!Available) Dispose();
        }

        IntPtr Watch(uint min, uint max) => SetWinEventHook(min, max, IntPtr.Zero, callback, 0, 0, SkipOwnProcess);

        public void Dispose()
        {
            for (int i = 0; i < hooks.Length; i++)
            {
                if (hooks[i] != IntPtr.Zero) UnhookWinEvent(hooks[i]);
                hooks[i] = IntPtr.Zero;
            }
            Available = false;
        }
    }

    internal const int PauseHotKey = 1;
    internal static bool RegisterPauseHotKey(IntPtr hwnd) => RegisterHotKey(hwnd, PauseHotKey, 0x4003, 0x7B);
    internal static void UnregisterPauseHotKey(IntPtr hwnd) => UnregisterHotKey(hwnd, PauseHotKey);

    internal static bool IsFullscreenOnPrimary(IntPtr own, IntPtr overlay)
    {
        int state = SHQueryUserNotificationState(out int notification) == 0 ? notification : 0;
        if (state is 1 or 4) return true; // Locked session or presentation mode.
        IntPtr foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero || foreground == own || foreground == overlay ||
            foreground == GetShellWindow() || IsIconic(foreground)) return false;
        if (state != 3) return IsBorderlessFullscreen(foreground);
        IntPtr primary = MonitorFromPoint(default, 1);
        return primary != IntPtr.Zero && MonitorFromWindow(foreground, 0) == primary; // Exclusive Direct3D.
    }

    internal static bool IsBorderlessFullscreen(IntPtr window)
    {
        IntPtr primary = MonitorFromPoint(default, 1);
        return window != IntPtr.Zero && primary != IntPtr.Zero && MonitorFromWindow(window, 0) == primary &&
            CoversMonitor(window, primary);
    }

    static bool CoversMonitor(IntPtr foreground, IntPtr primary)
    {
        var className = new StringBuilder(80);
        GetClassName(foreground, className, className.Capacity);
        if (className.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;
        const int Caption = 0x00C00000;
        if (IsZoomed(foreground) && (GetWindowLong(foreground, -16) & Caption) == Caption) return false;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(primary, ref info)) return false;
        if (DwmGetWindowAttribute(foreground, 9, out var frame, 16) != 0 && !GetWindowRect(foreground, out frame)) return false;
        return CoversDisplay(new Rect(frame.L, frame.T, Math.Max(0, frame.R - frame.L), Math.Max(0, frame.B - frame.T)),
            new Rect(info.Monitor.L, info.Monitor.T, info.Monitor.R - info.Monitor.L, info.Monitor.B - info.Monitor.T));
    }

    internal static bool CoversDisplay(Rect frame, Rect display) =>
        !frame.IsEmpty && frame.Left <= display.Left + 2 && frame.Top <= display.Top + 2 &&
        frame.Right >= display.Right - 2 && frame.Bottom >= display.Bottom - 2;

    public static void MakeOverlay(IntPtr h) =>
        SetWindowLong(h, -20, GetWindowLong(h, -20) | Transparent | NoActivate | ToolWindow);

    public static IntPtr OverlayMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (message)
        {
            case 0x0084: handled = true; return (IntPtr)(-1); // WM_NCHITTEST / HTTRANSPARENT
            case 0x0021: handled = true; return (IntPtr)3; // WM_MOUSEACTIVATE / MA_NOACTIVATE
            default: return IntPtr.Zero;
        }
    }
    public static Point Cursor(double sx,double sy) => GetCursorPos(out var p) ? new Point(p.X/sx,p.Y/sy) : new Point(-10000,-10000);

    internal static bool TryGetWindowBounds(IntPtr window, double sx, double sy, double width, double height, out Rect bounds)
    {
        bounds = Rect.Empty;
        if (DwmGetWindowAttribute(window, 9, out var r, 16) != 0 && !GetWindowRect(window, out r)) return false;
        if (r.R <= r.L || r.B <= r.T) return false;
        bounds = new Rect(r.L / sx, r.T / sy, (r.R - r.L) / sx, (r.B - r.T) / sy);
        return bounds.Right > 0 && bounds.Left < width && bounds.Bottom > 0 && bounds.Top < height;
    }

    public static List<SurfaceInfo> GetSurfaces(IntPtr own,double sx,double sy,double width,double height)
    {
        var list = new List<SurfaceInfo>();
        var className = new StringBuilder(128);
        EnumWindows((h, _) => {
            if(h==own || !IsWindowVisible(h) || IsIconic(h)) return true;
            if(DwmGetInt(h,14,out int cloaked,4)==0 && cloaked!=0) return true;
            GetClassName(h,className,className.Capacity); string cls=className.ToString();
            if(cls is "Progman" or "WorkerW" or "DesktopWinterGpuOverlay") return true;
            bool taskbar=cls=="Shell_TrayWnd" || cls=="Shell_SecondaryTrayWnd";
            int style = GetWindowLong(h, -20);
            const int Layered = 0x00080000;
            if ((style & Layered) != 0 && ((style & Transparent) != 0 ||
                (GetLayeredWindowAttributes(h, out uint _, out byte alpha, out uint flags) && (flags & 2) != 0 && alpha < 230))) return true;
            if (!TryGetWindowBounds(h, sx, sy, width, height, out var rect)) return true;
            bool supportsSnow = taskbar || ((style & ToolWindow) == 0 && cls is not ("#32768" or "tooltips_class32")
                && rect.Width >= 50 && rect.Height >= 22);
            list.Add(new SurfaceInfo(h, rect, supportsSnow)); return true;
        },IntPtr.Zero);
        list.Add(new SurfaceInfo(IntPtr.Zero,new Rect(0,height,width,1)));
        return list;
    }
}
internal readonly record struct SurfaceInfo(IntPtr Id, Rect Bounds, bool SupportsSnow = true);
