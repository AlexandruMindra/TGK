using System;
using System.Runtime.InteropServices;
using Blossom;
using Silk.NET.GLFW;

namespace TGK.Client.Platform;

/// <summary>What a point of the window's top bar does, as the view under it says (see <see cref="WindowFrame.HitTest"/>).</summary>
public enum TitleBarPart
{
    /// <summary>Ordinary content: the app gets the mouse.</summary>
    Client,

    /// <summary>Empty title bar: drags the window, double-click maximizes, right-click opens the window menu.</summary>
    Caption,

    Minimize,
    Maximize,
    Close,
}

/// <summary>
/// The window's own title bar. On Windows and Linux the system title bar is removed and the tab strip takes its place
/// (<see cref="IsCustom"/>), and the views say per point what is title bar (<see cref="HitTest"/>).
/// On Windows the window procedure is subclassed so the native frame stays (shadow, edge resizing, Aero snap,
/// Win+arrows, the window menu) while the caption's area becomes client area, and Windows treats the view's title bar
/// like its own: dragging, double-click, snap layouts on the maximize button.
/// On Linux (X11, also under XWayland: the bundled GLFW 3.3 has no Wayland) the window has no decorations and the
/// window manager still moves and resizes it (with its snapping and tiling), asked through <c>_NET_WM_MOVERESIZE</c>
/// (WindowFrame.X11.cs). macOS keeps the system title bar, and <see cref="IsCustom"/> is false there.
/// Only used on the UI thread (the window procedure and GLFW's callbacks run there too, inside GLFW's event processing).
/// </summary>
public static partial class WindowFrame
{
    private static bool _installed;
    private static nint _hwnd, _previousProc;
    private static bool _trackingNonClient;

    /// <summary>The app draws the title bar (the tab strip and <see cref="Controls.WindowButtons"/>).</summary>
    public static bool IsCustom { get; private set; }

    /// <summary>The title bar shows the window buttons: a custom title bar, not in full screen.</summary>
    public static bool ShowsButtons => IsCustom && !AppWindow.IsFullScreen;

    public static bool IsMaximized { get; private set; }

    /// <summary>The window has the focus (the buttons' glyphs dim when it has not, like Windows' own).</summary>
    public static bool IsActive { get; private set; } = true;

    /// <summary>The window button under the pointer (<see cref="TitleBarPart.Client"/> for none).</summary>
    public static TitleBarPart Hovered { get; private set; }

    /// <summary>The window button held down (<see cref="TitleBarPart.Client"/> for none).</summary>
    public static TitleBarPart Pressed { get; private set; }

    /// <summary>Raised on the UI thread when the buttons' look or place changes (state, hover, full screen).</summary>
    public static event Action? Changed;

    /// <summary>The user pressed the empty title bar (about to move the window): popups close as on any click.</summary>
    public static event Action? CaptionPressed;

    /// <summary>
    /// The title bar was right-clicked where the window manager has no window menu of its own to show: the view shows
    /// TGK's (minimize, maximize/restore, close) at the window point (x, y), in logical coordinates.
    /// </summary>
    public static event Action<float, float>? MenuRequested;

    /// <summary>
    /// What the window's point (x, y) is, in Blossom's logical coordinates (the view's): asked by Windows on every
    /// mouse move outside a drag, so it must be cheap.
    /// </summary>
    public static Func<float, float, TitleBarPart>? HitTest { get; set; }

    /// <summary>
    /// Takes over the title bar where the platform allows it (Windows 10 1607 and later; Linux on X11 with a window
    /// manager that moves windows on request), unless <paramref name="enabled"/> is false (<c>--system-titlebar</c>).
    /// Once the window exists; later calls do nothing.
    /// </summary>
    public static void Install(bool enabled)
    {
        if (_installed)
            return;
        _installed = true;
        if (!enabled)
            return;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) // GetDpiForWindow
            InstallWin32();
        else if (OperatingSystem.IsLinux())
            InstallX11();
    }

    private static unsafe void InstallWin32()
    {
        nint hwnd = Shell.NativeHandle;
        if (hwnd == 0)
        {
            Log.Warning("Title bar: no window; the system title bar stays.");
            return;
        }
        _hwnd = hwnd;
        IsCustom = true; // before the frame change below, which asks the window procedure for the new client area
        _previousProc = Win32.SetWindowLongPtrW(hwnd, Win32.GWLP_WNDPROC, (nint)(delegate* unmanaged<nint, uint, nint, nint, nint>)&WndProc);
        if (_previousProc == 0)
        {
            IsCustom = false;
            Log.Warning($"Title bar: the window procedure could not be replaced (error {Marshal.GetLastPInvokeError()}); the system title bar stays.");
            return;
        }
        IsMaximized = Win32.IsZoomed(hwnd);
        // The window keeps its size: the caption's area becomes client area.
        Win32.SetWindowPos(hwnd, 0, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);
        Changed?.Invoke();
    }

    public static void Minimize()
    {
        if (_x11 is not null)
            X11Minimize();
        else
            SysCommand(Win32.SC_MINIMIZE);
    }

    public static void ToggleMaximize()
    {
        if (_x11 is not null)
            X11ToggleMaximize();
        else
            SysCommand(IsCustom && Win32.IsZoomed(_hwnd) ? Win32.SC_RESTORE : Win32.SC_MAXIMIZE);
    }

    /// <summary>Closes the window as its close button does (the close guard asks about unsaved files first).</summary>
    public static void Close()
    {
        if (_x11 is not null)
            AppWindow.Close();
        else
            SysCommand(Win32.SC_CLOSE);
    }

    // Posted, so it runs after the message being handled, as the system's own buttons do.
    private static void SysCommand(int command)
    {
        if (IsCustom && _hwnd != 0)
            Win32.PostMessageW(_hwnd, Win32.WM_SYSCOMMAND, command, 0);
    }

    /// <summary>Full screen started or ended (the buttons hide in full screen).</summary>
    internal static void OnFullScreenChanged()
    {
        if (_x11 is not null)
            X11FullScreenChanged();
        Changed?.Invoke();
    }

    /// <summary>
    /// Full screen keeps the window's outer rectangle to put it back exactly (<see cref="GetOuterBounds"/>): on Windows,
    /// where GLFW's sizes count a caption the window does not have.
    /// </summary>
    internal static bool KeepsOuterBounds => IsCustom && _hwnd != 0;

    /// <summary>The window's outer rectangle (frame included), for full screen to put it back exactly.</summary>
    internal static (int X, int Y, int Width, int Height) GetOuterBounds()
    {
        Win32.GetWindowRect(_hwnd, out Win32.RECT r);
        return (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }

    internal static void SetOuterBounds((int X, int Y, int Width, int Height) b) =>
        Win32.SetWindowPos(_hwnd, 0, b.X, b.Y, b.Width, b.Height, Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);

    /// <summary>What Windows is told a point of the client area is.</summary>
    public enum FrameHit
    {
        Client,
        Caption,
        Top,
        TopLeft,
        TopRight,
        Minimize,
        Maximize,
        Close,
    }

    /// <summary>
    /// The hit test of a client point (x, y) in pixels, in a client area <paramref name="width"/> wide: the top
    /// <paramref name="border"/> pixels resize the window (not when it is maximized; its corners resize both ways), the
    /// rest is what the view says (<paramref name="view"/>, only asked there).
    /// </summary>
    public static FrameHit Classify(int x, int y, int width, int border, bool maximized, Func<TitleBarPart> view)
    {
        if (!maximized && y < border)
            return x < border * 2 ? FrameHit.TopLeft : x >= width - border * 2 ? FrameHit.TopRight : FrameHit.Top;
        return view() switch
        {
            TitleBarPart.Caption => FrameHit.Caption,
            TitleBarPart.Minimize => FrameHit.Minimize,
            TitleBarPart.Maximize => FrameHit.Maximize,
            TitleBarPart.Close => FrameHit.Close,
            _ => FrameHit.Client,
        };
    }

    private static TitleBarPart ButtonOf(nint hit) => hit switch
    {
        Win32.HTMINBUTTON => TitleBarPart.Minimize,
        Win32.HTMAXBUTTON => TitleBarPart.Maximize,
        Win32.HTCLOSE => TitleBarPart.Close,
        _ => TitleBarPart.Client,
    };

    // Full screen makes the window a popup (no caption style): everything is client area again then.
    private static bool Applies(nint hwnd) =>
        IsCustom && (Win32.GetWindowLongPtrW(hwnd, Win32.GWL_STYLE) & Win32.WS_CAPTION) == Win32.WS_CAPTION;

    [UnmanagedCallersOnly]
    private static unsafe nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        // Native code calls this: an exception must not escape into it.
        try
        {
            if (Handle(hwnd, msg, wParam, lParam) is { } result)
                return result;
        }
        catch (Exception ex)
        {
            Log.Error($"Title bar: message 0x{msg:X} failed: {ex}");
        }
        return Win32.CallWindowProcW(_previousProc, hwnd, msg, wParam, lParam);
    }

    private static nint Previous(nint hwnd, uint msg, nint wParam, nint lParam) => Win32.CallWindowProcW(_previousProc, hwnd, msg, wParam, lParam);

    // Null: the previous window procedure (GLFW's) handles the message as usual.
    private static unsafe nint? Handle(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case Win32.WM_NCCALCSIZE when wParam != 0 && Applies(hwnd):
            {
                // The default frame on the left, right and bottom (native resizing there, outside the visible window
                // on Windows 10 and 11); no caption on top. A maximized window hangs over the monitor's edges by its
                // frame, so its top moves down by that much (the system does the same on the other sides).
                var r = (Win32.RECT*)lParam;
                int top = r->Top;
                nint result = Previous(hwnd, msg, wParam, lParam);
                if (result != 0)
                    return result;
                r->Top = top;
                if (Win32.IsZoomed(hwnd))
                {
                    r->Top += FrameThickness(hwnd);
                    LeaveRoomForHiddenTaskbar(hwnd, r);
                }
                return 0;
            }
            case Win32.WM_NCHITTEST when Applies(hwnd):
            {
                nint hit = Previous(hwnd, msg, wParam, lParam); // the left, right and bottom borders
                if (hit != Win32.HTCLIENT)
                    return hit;
                var p = new Win32.POINT { X = (short)(lParam & 0xFFFF), Y = (short)((lParam >> 16) & 0xFFFF) };
                Win32.ScreenToClient(hwnd, ref p);
                Win32.GetClientRect(hwnd, out Win32.RECT client);
                float scale = Shell.ScaleFactor > 0 ? Shell.ScaleFactor : 1;
                FrameHit frame = Classify(p.X, p.Y, client.Right, FrameThickness(hwnd), Win32.IsZoomed(hwnd),
                    () => HitTest?.Invoke(p.X / scale, p.Y / scale) ?? TitleBarPart.Client);
                return frame switch
                {
                    FrameHit.Caption => Win32.HTCAPTION,
                    FrameHit.Top => Win32.HTTOP,
                    FrameHit.TopLeft => Win32.HTTOPLEFT,
                    FrameHit.TopRight => Win32.HTTOPRIGHT,
                    FrameHit.Minimize => Win32.HTMINBUTTON,
                    FrameHit.Maximize => Win32.HTMAXBUTTON, // Windows 11 shows its snap layouts over it
                    FrameHit.Close => Win32.HTCLOSE,
                    _ => Win32.HTCLIENT,
                };
            }
            // The buttons are non-client area to Windows: their hover and clicks come as non-client messages. The
            // system's own handling of a click there would draw the old-style buttons, so the clicks stop here.
            case Win32.WM_NCMOUSEMOVE:
            {
                SetHovered(ButtonOf(wParam));
                if (!_trackingNonClient)
                {
                    var track = new Win32.TRACKMOUSEEVENT
                    {
                        cbSize = (uint)sizeof(Win32.TRACKMOUSEEVENT),
                        dwFlags = Win32.TME_LEAVE | Win32.TME_NONCLIENT,
                        hwndTrack = hwnd,
                    };
                    _trackingNonClient = Win32.TrackMouseEvent(ref track);
                }
                return null; // also the system's (the snap layouts flyout)
            }
            case Win32.WM_NCMOUSELEAVE:
                _trackingNonClient = false;
                SetHovered(TitleBarPart.Client);
                SetPressed(TitleBarPart.Client);
                return null;
            case Win32.WM_NCLBUTTONDOWN or Win32.WM_NCLBUTTONDBLCLK:
                if (ButtonOf(wParam) is not TitleBarPart.Client and var down)
                {
                    SetPressed(down);
                    return 0;
                }
                if (wParam == Win32.HTCAPTION)
                    CaptionPressed?.Invoke();
                return null;
            case Win32.WM_NCLBUTTONUP:
                if (ButtonOf(wParam) is not TitleBarPart.Client and var up)
                {
                    bool clicked = Pressed == up;
                    SetPressed(TitleBarPart.Client);
                    if (clicked)
                        Activate(up);
                    return 0;
                }
                SetPressed(TitleBarPart.Client);
                return null;
            case Win32.WM_GETMINMAXINFO when Applies(hwnd):
            {
                // GLFW turns the minimum client size into a window size with the system caption on top; this window
                // has no caption there, so its content area could not get as small as asked.
                nint result = Previous(hwnd, msg, wParam, lParam);
                var info = (Win32.MINMAXINFO*)lParam;
                int caption = CaptionHeight(hwnd);
                if (info->ptMinTrackSize.Y > 2 * caption)
                    info->ptMinTrackSize.Y -= caption;
                return result;
            }
            case Win32.WM_NCRBUTTONUP when wParam == Win32.HTCAPTION:
            {
                // The system shows its window menu for a caption it drew itself only.
                CaptionPressed?.Invoke();
                ShowWindowMenu(hwnd, (short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;
            }
            case Win32.WM_MOUSELEAVE:
            {
                // The pointer left the client area, possibly for the title bar: the app gets no more mouse moves, so
                // what it shows as hovered (a tab, a button) is told the pointer went away.
                nint result = Previous(hwnd, msg, wParam, lParam);
                MovePointerAway();
                return result;
            }
            case Win32.WM_SIZE:
            {
                bool maximized = wParam == Win32.SIZE_MAXIMIZED;
                if (wParam != Win32.SIZE_MINIMIZED && maximized != IsMaximized)
                {
                    IsMaximized = maximized;
                    Changed?.Invoke();
                }
                return null;
            }
            case Win32.WM_ACTIVATE:
            {
                bool active = (wParam & 0xFFFF) != Win32.WA_INACTIVE;
                if (active != IsActive)
                {
                    IsActive = active;
                    Changed?.Invoke();
                }
                return null;
            }
        }
        return null;
    }

    private static void Activate(TitleBarPart button)
    {
        switch (button)
        {
            case TitleBarPart.Minimize:
                Minimize();
                break;
            case TitleBarPart.Maximize:
                ToggleMaximize();
                break;
            case TitleBarPart.Close:
                Close();
                break;
        }
    }

    /// <summary>The window menu (Restore, Move, Size, Minimize, Maximize, Close) at the screen point (x, y).</summary>
    private static void ShowWindowMenu(nint hwnd, int x, int y)
    {
        nint menu = Win32.GetSystemMenu(hwnd, false);
        if (menu == 0)
            return;
        bool maximized = Win32.IsZoomed(hwnd);
        void Enable(int command, bool enabled) => Win32.EnableMenuItem(menu, (uint)command, Win32.MF_BYCOMMAND | (enabled ? Win32.MF_ENABLED : Win32.MF_GRAYED));
        Enable(Win32.SC_RESTORE, maximized);
        Enable(Win32.SC_MOVE, !maximized);
        Enable(Win32.SC_SIZE, !maximized);
        Enable(Win32.SC_MINIMIZE, true);
        Enable(Win32.SC_MAXIMIZE, !maximized);
        Enable(Win32.SC_CLOSE, true);
        int command = Win32.TrackPopupMenu(menu, Win32.TPM_RETURNCMD | Win32.TPM_RIGHTBUTTON, x, y, 0, hwnd, 0);
        if (command != 0)
            Win32.PostMessageW(hwnd, Win32.WM_SYSCOMMAND, command, 0);
    }

    private static void SetHovered(TitleBarPart part)
    {
        if (Hovered == part)
            return;
        Hovered = part;
        Changed?.Invoke();
    }

    private static void SetPressed(TitleBarPart part)
    {
        if (Pressed == part)
            return;
        Pressed = part;
        Changed?.Invoke();
    }

    /// <summary>Feeds the app a mouse move far outside the window (unless a button is held: a drag keeps going).</summary>
    private static unsafe void MovePointerAway()
    {
        Glfw glfw = GlfwProvider.GLFW.Value;
        WindowHandle* handle = glfw.GetCurrentContext(); // the app window on the UI thread
        if (handle is null
            || glfw.GetMouseButton(handle, (int)MouseButton.Left) == (int)InputAction.Press
            || glfw.GetMouseButton(handle, (int)MouseButton.Right) == (int)InputAction.Press
            || glfw.GetMouseButton(handle, (int)MouseButton.Middle) == (int)InputAction.Press)
            return;
        // Reading the callback means replacing it, so put it straight back, then run it as GLFW would.
        GlfwCallbacks.CursorPosCallback? onMove = glfw.SetCursorPosCallback(handle, null);
        glfw.SetCursorPosCallback(handle, onMove);
        onMove?.Invoke(handle, -100_000, -100_000);
    }

    // How much higher the system's frame is on top than this window's (its caption and top border).
    private static int CaptionHeight(nint hwnd)
    {
        var r = new Win32.RECT();
        uint style = (uint)Win32.GetWindowLongPtrW(hwnd, Win32.GWL_STYLE), exStyle = (uint)Win32.GetWindowLongPtrW(hwnd, Win32.GWL_EXSTYLE);
        return Win32.AdjustWindowRectExForDpi(ref r, style, false, exStyle, Win32.GetDpiForWindow(hwnd)) ? -r.Top : 0;
    }

    // The resize border's thickness, which is also how far a maximized window hangs over the monitor's edges.
    private static int FrameThickness(nint hwnd)
    {
        uint dpi = Win32.GetDpiForWindow(hwnd);
        return Win32.GetSystemMetricsForDpi(Win32.SM_CYFRAME, dpi) + Win32.GetSystemMetricsForDpi(Win32.SM_CXPADDEDBORDER, dpi);
    }

    /// <summary>
    /// A maximized window covering the whole monitor would keep an auto-hidden taskbar from showing: on the edge where
    /// it hides, the window leaves two pixels for the pointer to reach it (as browsers do).
    /// </summary>
    private static unsafe void LeaveRoomForHiddenTaskbar(nint hwnd, Win32.RECT* r)
    {
        var bar = new Win32.APPBARDATA { cbSize = (uint)sizeof(Win32.APPBARDATA) };
        if ((Win32.SHAppBarMessage(Win32.ABM_GETSTATE, ref bar) & Win32.ABS_AUTOHIDE) == 0)
            return;
        var info = new Win32.MONITORINFO { cbSize = (uint)sizeof(Win32.MONITORINFO) };
        if (!Win32.GetMonitorInfoW(Win32.MonitorFromWindow(hwnd, Win32.MONITOR_DEFAULTTONEAREST), ref info))
            return;
        for (uint edge = 0; edge < 4; edge++)
        {
            bar = new Win32.APPBARDATA { cbSize = (uint)sizeof(Win32.APPBARDATA), uEdge = edge, rc = info.rcMonitor };
            if (Win32.SHAppBarMessage(Win32.ABM_GETAUTOHIDEBAREX, ref bar) == 0)
                continue;
            switch (edge)
            {
                case Win32.ABE_LEFT: r->Left += 2; break;
                case Win32.ABE_TOP: r->Top += 2; break;
                case Win32.ABE_RIGHT: r->Right -= 2; break;
                case Win32.ABE_BOTTOM: r->Bottom -= 2; break;
            }
        }
    }

    private static class Win32
    {
        public const int GWLP_WNDPROC = -4, GWL_STYLE = -16, GWL_EXSTYLE = -20;
        public const long WS_CAPTION = 0x00C00000;
        public const uint WM_SIZE = 0x0005, WM_ACTIVATE = 0x0006, WM_GETMINMAXINFO = 0x0024, WM_NCCALCSIZE = 0x0083, WM_NCHITTEST = 0x0084;
        public const uint WM_NCMOUSEMOVE = 0x00A0, WM_NCLBUTTONDOWN = 0x00A1, WM_NCLBUTTONUP = 0x00A2, WM_NCLBUTTONDBLCLK = 0x00A3;
        public const uint WM_NCRBUTTONUP = 0x00A5, WM_SYSCOMMAND = 0x0112, WM_NCMOUSELEAVE = 0x02A2, WM_MOUSELEAVE = 0x02A3;
        public const int HTCLIENT = 1, HTCAPTION = 2, HTMINBUTTON = 8, HTMAXBUTTON = 9, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14, HTCLOSE = 20;
        public const int SC_SIZE = 0xF000, SC_MOVE = 0xF010, SC_MINIMIZE = 0xF020, SC_MAXIMIZE = 0xF030, SC_CLOSE = 0xF060, SC_RESTORE = 0xF120;
        public const uint MF_BYCOMMAND = 0x0, MF_ENABLED = 0x0, MF_GRAYED = 0x1, TPM_RIGHTBUTTON = 0x2, TPM_RETURNCMD = 0x100;
        public const int SIZE_MINIMIZED = 1, SIZE_MAXIMIZED = 2, WA_INACTIVE = 0;
        public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;
        public const int SM_CYFRAME = 33, SM_CXPADDEDBORDER = 92;
        public const uint TME_LEAVE = 0x2, TME_NONCLIENT = 0x10;
        public const uint ABM_GETSTATE = 0x4, ABM_GETAUTOHIDEBAREX = 0xB, ABS_AUTOHIDE = 0x1;
        public const uint ABE_LEFT = 0, ABE_TOP = 1, ABE_RIGHT = 2, ABE_BOTTOM = 3;
        public const uint MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X, Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MINMAXINFO
        {
            public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TRACKMOUSEEVENT
        {
            public uint cbSize, dwFlags;
            public nint hwndTrack;
            public uint dwHoverTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct APPBARDATA
        {
            public uint cbSize;
            public nint hWnd;
            public uint uCallbackMessage, uEdge;
            public RECT rc;
            public nint lParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public uint cbSize;
            public RECT rcMonitor, rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);

        [DllImport("user32.dll")]
        public static extern nint GetWindowLongPtrW(nint hwnd, int index);

        [DllImport("user32.dll")]
        public static extern nint CallWindowProcW(nint previous, nint hwnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(nint hwnd, out RECT rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetClientRect(nint hwnd, out RECT rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ScreenToClient(nint hwnd, ref POINT point);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsZoomed(nint hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessageW(nint hwnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT track);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(nint hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AdjustWindowRectExForDpi(ref RECT rect, uint style, [MarshalAs(UnmanagedType.Bool)] bool menu, uint exStyle, uint dpi);

        [DllImport("user32.dll")]
        public static extern int GetSystemMetricsForDpi(int index, uint dpi);

        [DllImport("user32.dll")]
        public static extern nint MonitorFromWindow(nint hwnd, uint flags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetMonitorInfoW(nint monitor, ref MONITORINFO info);

        [DllImport("user32.dll")]
        public static extern nint GetSystemMenu(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool revert);

        [DllImport("user32.dll")]
        public static extern int EnableMenuItem(nint menu, uint item, uint flags);

        [DllImport("user32.dll")]
        public static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);

        [DllImport("shell32.dll")]
        public static extern nuint SHAppBarMessage(uint message, ref APPBARDATA data);
    }
}
