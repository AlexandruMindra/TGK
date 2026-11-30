using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using Blossom;
using Silk.NET.GLFW;
using SilkStandardCursor = Silk.NET.Input.StandardCursor;

namespace TGK.Client.Platform;

/// <summary>Where a pointer press on a window without decorations resizes it (the window manager's own numbering).</summary>
public enum ResizeEdge
{
    None = -1,
    TopLeft = 0,
    Top = 1,
    TopRight = 2,
    Right = 3,
    BottomRight = 4,
    Bottom = 5,
    BottomLeft = 6,
    Left = 7,
}

/// <summary>
/// The custom title bar on Linux (X11; under Wayland the same through XWayland). The window loses its decorations
/// (GLFW's Decorated attribute) and TGK draws the title bar like on Windows, but X11 has no hit testing: GLFW's mouse
/// callbacks are wrapped instead, so presses on the title bar, the window buttons and the window's edges never reach the
/// app. Moving and resizing are handed to the window manager with <c>_NET_WM_MOVERESIZE</c>, which keeps its snapping,
/// tiling and dragging a maximized window off; the title bar's right-click shows the window manager's window menu
/// (<c>_GTK_SHOW_WINDOW_MENU</c>) where it has one, else TGK's (<see cref="MenuRequested"/>). Only installed when the
/// window manager says it supports <c>_NET_WM_MOVERESIZE</c> (else, with no window manager or one that cannot move
/// the window, the decorations stay).
/// </summary>
public static partial class WindowFrame
{
    /// <summary>
    /// How far in from the window's edges a press resizes it (logical px; the window has no border outside). Narrow, so
    /// the terminal's scrollbar at the right edge stays reachable; the corners are easier to catch (<see cref="ResizeCorner"/>).
    /// </summary>
    public const float ResizeBorder = 3;

    /// <summary>How far along the edges from each corner a press resizes both ways (logical px).</summary>
    public const float ResizeCorner = 16;

    private const float DragThreshold = 4; // logical px the pointer moves with the button held before the window moves
    private const long DoubleClickMs = 400;

    private static X11State? _x11;

    private sealed unsafe class X11State
    {
        public nint Display;
        public nuint Window, Root;
        public WindowHandle* Handle;
        public nuint MoveResizeAtom, WindowMenuAtom;
        public bool HasWindowMenu;
        public GlfwCallbacks.MouseButtonCallback? OnButton, PreviousOnButton;
        public GlfwCallbacks.CursorPosCallback? OnMove, PreviousOnMove;
        public GlfwCallbacks.CursorEnterCallback? OnEnter, PreviousOnEnter;
        public GlfwCallbacks.WindowMaximizeCallback? OnMaximize, PreviousOnMaximize;
        public GlfwCallbacks.WindowFocusCallback? OnFocus, PreviousOnFocus;
        public GlfwCallbacks.WindowSizeCallback? OnSize, PreviousOnSize;
        public int Width, Height; // the window's size (pixels), kept from GLFW's size events: asking X11 is a round trip
        public readonly Dictionary<ResizeEdge, nuint> Cursors = [];
        public ResizeEdge CursorEdge = ResizeEdge.None; // the resize cursor shown, None while the app's is
    }

    // The gesture in progress on the title bar (between a press TGK keeps from the app and its release).
    private static bool _captionDown; // left button down on the empty title bar: a drag moves the window
    private static double _downX, _downY; // where (window pixels)
    // The pointer as the events processed so far say (window pixels): GLFW's cursor position on X11 is where the pointer
    // is now, which may be past events still to come (a press followed quickly by moves).
    private static double _pointerX = double.NaN, _pointerY;
    private static long _lastCaptionClick = long.MinValue / 2; // the last left click on the title bar (ms), for double-clicks
    private static double _lastClickX, _lastClickY;
    private static int _swallowRelease; // releases of buttons whose press TGK kept, by GLFW button bit
    private static int _appButtons; // buttons the app got the press of and that are still down (its drags), by bit

    /// <summary>
    /// The resize edge at the window pixel (x, y) of a <paramref name="width"/> × <paramref name="height"/> window whose
    /// resize border is <paramref name="border"/> pixels thick, its corners <paramref name="corner"/> pixels long along
    /// each edge; None inside or outside the window.
    /// </summary>
    public static ResizeEdge EdgeAt(double x, double y, double width, double height, double border, double corner)
    {
        if (x < 0 || y < 0 || x >= width || y >= height)
            return ResizeEdge.None;
        bool left = x < border, right = x >= width - border, top = y < border, bottom = y >= height - border;
        if (!left && !right && !top && !bottom)
            return ResizeEdge.None;
        // Near a corner along either edge it resizes both ways.
        bool nearLeft = x < corner, nearRight = x >= width - corner, nearTop = y < corner, nearBottom = y >= height - corner;
        if ((top && nearLeft) || (left && nearTop))
            return ResizeEdge.TopLeft;
        if ((top && nearRight) || (right && nearTop))
            return ResizeEdge.TopRight;
        if ((bottom && nearLeft) || (left && nearBottom))
            return ResizeEdge.BottomLeft;
        if ((bottom && nearRight) || (right && nearBottom))
            return ResizeEdge.BottomRight;
        return top ? ResizeEdge.Top : bottom ? ResizeEdge.Bottom : left ? ResizeEdge.Left : ResizeEdge.Right;
    }

    /// <summary>A second press counts as a double-click: soon after the first one and close to where it was.</summary>
    public static bool IsDoubleClick(long previousMs, double previousX, double previousY, long nowMs, double x, double y, double slop) =>
        nowMs - previousMs <= DoubleClickMs && Math.Abs(x - previousX) <= slop && Math.Abs(y - previousY) <= slop;

    private static unsafe void InstallX11()
    {
        try
        {
            Glfw glfw = GlfwProvider.GLFW.Value;
            WindowHandle* handle = glfw.GetCurrentContext();
            if (handle is null)
            {
                Log.Warning("Title bar: no window; the system title bar stays.");
                return;
            }
            if (new GlfwNativeWindow(glfw, handle).X11 is not { } x11 || x11.Display == 0 || x11.Window == 0)
            {
                Log.Warning("Title bar: not an X11 window; the system title bar stays.");
                return;
            }
            var state = new X11State { Display = x11.Display, Window = x11.Window, Handle = handle };
            state.Root = X11.XDefaultRootWindow(state.Display);
            state.MoveResizeAtom = X11.XInternAtom(state.Display, "_NET_WM_MOVERESIZE", 0);
            state.WindowMenuAtom = X11.XInternAtom(state.Display, "_GTK_SHOW_WINDOW_MENU", 0);
            HashSet<nuint> supported = SupportedAtoms(state);
            if (!supported.Contains(state.MoveResizeAtom))
            {
                Log.Info("Title bar: the window manager cannot move windows on request (_NET_WM_MOVERESIZE); the system title bar stays.");
                return;
            }
            state.HasWindowMenu = supported.Contains(state.WindowMenuAtom);

            _x11 = state;
            IsCustom = true;
            IsMaximized = glfw.GetWindowAttrib(handle, WindowAttributeGetter.Maximized);
            IsActive = glfw.GetWindowAttrib(handle, WindowAttributeGetter.Focused);
            state.OnButton = OnX11Button;
            state.PreviousOnButton = glfw.SetMouseButtonCallback(handle, state.OnButton);
            state.OnMove = OnX11Move;
            state.PreviousOnMove = glfw.SetCursorPosCallback(handle, state.OnMove);
            state.OnEnter = OnX11Enter;
            state.PreviousOnEnter = glfw.SetCursorEnterCallback(handle, state.OnEnter);
            state.OnMaximize = OnX11Maximize;
            state.PreviousOnMaximize = glfw.SetWindowMaximizeCallback(handle, state.OnMaximize);
            state.OnFocus = OnX11Focus;
            state.PreviousOnFocus = glfw.SetWindowFocusCallback(handle, state.OnFocus);
            glfw.GetWindowSize(handle, out state.Width, out state.Height);
            state.OnSize = OnX11Size;
            state.PreviousOnSize = glfw.SetWindowSizeCallback(handle, state.OnSize);
            if (!AppWindow.IsFullScreen)
                glfw.SetWindowAttrib(handle, WindowAttributeSetter.Decorated, false);
            Changed?.Invoke();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _x11 = null;
            IsCustom = false;
            Log.Warning($"Title bar: X11 is not available ({ex.Message}); the system title bar stays.");
        }
    }

    // The window manager's _NET_SUPPORTED list (empty without an EWMH window manager).
    private static HashSet<nuint> SupportedAtoms(X11State state)
    {
        var atoms = new HashSet<nuint>();
        nuint supportedAtom = X11.XInternAtom(state.Display, "_NET_SUPPORTED", 0);
        if (X11.XGetWindowProperty(state.Display, state.Root, supportedAtom, 0, 4096, 0, X11.XA_ATOM,
                out nuint type, out int format, out nuint count, out _, out nint data) != 0 || data == 0)
            return atoms;
        try
        {
            if (type == X11.XA_ATOM && format == 32)
                for (nuint i = 0; i < count; i++)
                    atoms.Add((nuint)Marshal.ReadIntPtr(data, (int)i * IntPtr.Size)); // format 32 is a C long each
        }
        finally
        {
            X11.XFree(data);
        }
        return atoms;
    }

    private static unsafe void X11Minimize() => GlfwProvider.GLFW.Value.IconifyWindow(_x11!.Handle);

    private static unsafe void X11ToggleMaximize()
    {
        Glfw glfw = GlfwProvider.GLFW.Value;
        if (glfw.GetWindowAttrib(_x11!.Handle, WindowAttributeGetter.Maximized))
            glfw.RestoreWindow(_x11.Handle);
        else
            glfw.MaximizeWindow(_x11.Handle);
    }

    // Full screen has no title bar or edges; leaving it, the window has no decorations again (GLFW puts them back).
    private static unsafe void X11FullScreenChanged()
    {
        X11State state = _x11!;
        if (AppWindow.IsFullScreen)
            ShowResizeCursor(state, ResizeEdge.None);
        else
            GlfwProvider.GLFW.Value.SetWindowAttrib(state.Handle, WindowAttributeSetter.Decorated, false);
        _captionDown = false;
    }

    // The title bar and the edges are TGK's while the window is not in full screen.
    private static bool X11Applies => _x11 is not null && !AppWindow.IsFullScreen;

    private static float Scale => Shell.ScaleFactor > 0 ? Shell.ScaleFactor : 1;

    private static ResizeEdge EdgeAtPixel(X11State state, double x, double y) =>
        IsMaximized ? ResizeEdge.None : EdgeAt(x, y, state.Width, state.Height, ResizeBorder * Scale, ResizeCorner * Scale);

    private static TitleBarPart PartAtPixel(double x, double y) =>
        HitTest?.Invoke((float)(x / Scale), (float)(y / Scale)) ?? TitleBarPart.Client;

    private static unsafe void OnX11Button(WindowHandle* handle, MouseButton button, InputAction action, KeyModifiers mods)
    {
        X11State state = _x11!;
        // Native code calls this: an exception must not escape into it.
        try
        {
            if (HandleX11Button(state, handle, button, action))
                return;
            int bit = 1 << (int)button;
            _appButtons = action == InputAction.Press ? _appButtons | bit : _appButtons & ~bit;
        }
        catch (Exception ex)
        {
            Log.Error($"Title bar: mouse button failed: {ex}");
        }
        state.PreviousOnButton?.Invoke(handle, button, action, mods);
    }

    // True: the event was the title bar's, the app does not get it.
    private static unsafe bool HandleX11Button(X11State state, WindowHandle* handle, MouseButton button, InputAction action)
    {
        int bit = 1 << (int)button;
        if (action == InputAction.Release)
        {
            if ((_swallowRelease & bit) == 0)
                return false;
            _swallowRelease &= ~bit;
            if (button == MouseButton.Left)
            {
                if (Pressed != TitleBarPart.Client)
                {
                    TitleBarPart pressed = Pressed;
                    SetPressed(TitleBarPart.Client);
                    (double rx, double ry) = PointerAt(handle);
                    if (X11Applies && PartAtPixel(rx, ry) == pressed)
                        Activate(pressed);
                }
                _captionDown = false;
            }
            return true;
        }
        if (action != InputAction.Press || !X11Applies || (button != MouseButton.Left && button != MouseButton.Right))
            return false;

        (double x, double y) = PointerAt(handle);
        if (button == MouseButton.Left && EdgeAtPixel(state, x, y) is not ResizeEdge.None and var edge)
        {
            _swallowRelease |= bit;
            HandToWindowManager(state, (int)edge, x, y);
            return true;
        }
        TitleBarPart part = PartAtPixel(x, y);
        if (part == TitleBarPart.Client)
            return false;
        _swallowRelease |= bit;
        if (button == MouseButton.Right)
        {
            if (part == TitleBarPart.Caption)
                ShowWindowMenu(state, x, y);
            return true;
        }
        if (part != TitleBarPart.Caption)
        {
            SetPressed(part); // the window buttons act on release over the same button
            return true;
        }
        CaptionPressed?.Invoke();
        long now = Environment.TickCount64;
        if (IsDoubleClick(_lastCaptionClick, _lastClickX, _lastClickY, now, x, y, DragThreshold * Scale))
        {
            _lastCaptionClick = long.MinValue / 2; // a third click starts over
            ToggleMaximize();
            return true;
        }
        _lastCaptionClick = now;
        (_lastClickX, _lastClickY) = (x, y);
        _captionDown = true;
        (_downX, _downY) = (x, y);
        return true;
    }

    private static unsafe void OnX11Move(WindowHandle* handle, double x, double y)
    {
        X11State state = _x11!;
        (_pointerX, _pointerY) = (x, y);
        state.PreviousOnMove?.Invoke(handle, x, y); // the app first: its cursor change is then overridden at the edges
        // Native code calls this: an exception must not escape into it.
        try
        {
            if (!X11Applies)
                return;
            if (_captionDown)
            {
                double threshold = DragThreshold * Scale;
                if (Math.Abs(x - _downX) > threshold || Math.Abs(y - _downY) > threshold)
                {
                    _captionDown = false;
                    _lastCaptionClick = long.MinValue / 2; // a drag is no click
                    HandToWindowManager(state, X11.MoveResizeMove, _downX, _downY); // the point pressed stays under the pointer
                }
                return;
            }
            SetHovered(WindowButtonAt(PartAtPixel(x, y)));
            // While a button is down the cursor stays: the window manager's resize, or the app's drag through the edge.
            ResizeEdge edge = _swallowRelease != 0 ? state.CursorEdge : _appButtons != 0 ? ResizeEdge.None : EdgeAtPixel(state, x, y);
            ShowResizeCursor(state, edge);
        }
        catch (Exception ex)
        {
            Log.Error($"Title bar: pointer move failed: {ex}");
        }
    }

    private static TitleBarPart WindowButtonAt(TitleBarPart part) => part is TitleBarPart.Caption ? TitleBarPart.Client : part;

    private static unsafe void OnX11Enter(WindowHandle* handle, bool entered)
    {
        X11State state = _x11!;
        try
        {
            if (!entered)
            {
                _pointerX = double.NaN;
                SetHovered(TitleBarPart.Client);
                ShowResizeCursor(state, ResizeEdge.None);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Title bar: pointer leave failed: {ex}");
        }
        state.PreviousOnEnter?.Invoke(handle, entered);
    }

    private static unsafe void OnX11Maximize(WindowHandle* handle, bool maximized)
    {
        X11State state = _x11!;
        try
        {
            if (maximized != IsMaximized)
            {
                IsMaximized = maximized;
                if (maximized)
                    ShowResizeCursor(state, ResizeEdge.None);
                Changed?.Invoke();
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Title bar: maximize failed: {ex}");
        }
        state.PreviousOnMaximize?.Invoke(handle, maximized);
    }

    private static unsafe void OnX11Size(WindowHandle* handle, int width, int height)
    {
        X11State state = _x11!;
        (state.Width, state.Height) = (width, height);
        state.PreviousOnSize?.Invoke(handle, width, height);
    }

    private static unsafe void OnX11Focus(WindowHandle* handle, bool focused)
    {
        X11State state = _x11!;
        try
        {
            if (focused != IsActive)
            {
                IsActive = focused;
                Changed?.Invoke();
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Title bar: focus change failed: {ex}");
        }
        state.PreviousOnFocus?.Invoke(handle, focused);
    }

    private static unsafe (double X, double Y) PointerAt(WindowHandle* handle)
    {
        if (!double.IsNaN(_pointerX))
            return (_pointerX, _pointerY);
        GlfwProvider.GLFW.Value.GetCursorPos(handle, out double x, out double y);
        return (x, y);
    }

    /// <summary>
    /// Lets the window manager move (<see cref="X11.MoveResizeMove"/>) or resize the window from here on, while the
    /// left button stays down, as its own title bar and borders do; the window follows the pointer from the window
    /// point (x, y) (pixels). The window manager grabs the pointer, so the app's implicit grab is given up first; the
    /// release then goes to the window manager, so GLFW is sent one to know the button is up.
    /// </summary>
    private static unsafe void HandToWindowManager(X11State state, int direction, double x, double y)
    {
        GlfwProvider.GLFW.Value.GetWindowPos(state.Handle, out int windowX, out int windowY);
        int rootX = windowX + (int)Math.Round(x), rootY = windowY + (int)Math.Round(y);
        X11.XUngrabPointer(state.Display, 0);
        var message = new X11.XEvent
        {
            Type = X11.ClientMessage,
            Window = state.Window,
            MessageType = state.MoveResizeAtom,
            Format = 32,
            L0 = rootX,
            L1 = rootY,
            L2 = direction,
            L3 = 1, // the left button
            L4 = 1, // asked by an application
        };
        X11.XSendEvent(state.Display, state.Root, 0, X11.SubstructureRedirectMask | X11.SubstructureNotifyMask, ref message);
        var release = new X11.XEvent
        {
            Type = X11.ButtonRelease,
            Window = state.Window,
            Root = state.Root,
            RootX = rootX,
            RootY = rootY,
            State = X11.Button1Mask,
            Button = 1,
            SameScreen = 1,
        };
        X11.XSendEvent(state.Display, state.Window, 0, X11.ButtonReleaseMask, ref release);
        X11.XFlush(state.Display);
        SetHovered(TitleBarPart.Client);
    }

    // The window manager's window menu at the pointer, or TGK's where it has none.
    private static void ShowWindowMenu(X11State state, double x, double y)
    {
        CaptionPressed?.Invoke();
        if (!state.HasWindowMenu)
        {
            MenuRequested?.Invoke((float)(x / Scale), (float)(y / Scale));
            return;
        }
        X11.XQueryPointer(state.Display, state.Window, out _, out _, out int rootX, out int rootY, out _, out _, out _);
        X11.XUngrabPointer(state.Display, 0);
        var message = new X11.XEvent
        {
            Type = X11.ClientMessage,
            Window = state.Window,
            MessageType = state.WindowMenuAtom,
            Format = 32,
            L0 = 0, // the input device, unused
            L1 = rootX,
            L2 = rootY,
        };
        X11.XSendEvent(state.Display, state.Root, 0, X11.SubstructureRedirectMask | X11.SubstructureNotifyMask, ref message);
        var release = new X11.XEvent
        {
            Type = X11.ButtonRelease,
            Window = state.Window,
            Root = state.Root,
            RootX = rootX,
            RootY = rootY,
            State = X11.Button3Mask,
            Button = 3,
            SameScreen = 1,
        };
        X11.XSendEvent(state.Display, state.Window, 0, X11.ButtonReleaseMask, ref release);
        X11.XFlush(state.Display);
    }

    /// <summary>
    /// Shows the resize cursor of <paramref name="edge"/> on the window, or gives the app its cursor back (None). The
    /// app's cursor (Blossom's, through GLFW) is only set when what is under the pointer changes, so it is put back by
    /// setting it again.
    /// </summary>
    private static void ShowResizeCursor(X11State state, ResizeEdge edge)
    {
        if (edge == state.CursorEdge)
        {
            if (edge != ResizeEdge.None)
                X11.XDefineCursor(state.Display, state.Window, state.Cursors[edge]); // the app may have set its own meanwhile
            return;
        }
        state.CursorEdge = edge;
        if (edge == ResizeEdge.None)
        {
            ReapplyAppCursor();
            return;
        }
        if (!state.Cursors.TryGetValue(edge, out nuint cursor))
        {
            cursor = X11.XCreateFontCursor(state.Display, edge switch
            {
                ResizeEdge.TopLeft => X11.XC_top_left_corner,
                ResizeEdge.Top => X11.XC_top_side,
                ResizeEdge.TopRight => X11.XC_top_right_corner,
                ResizeEdge.Right => X11.XC_right_side,
                ResizeEdge.BottomRight => X11.XC_bottom_right_corner,
                ResizeEdge.Bottom => X11.XC_bottom_side,
                ResizeEdge.BottomLeft => X11.XC_bottom_left_corner,
                _ => X11.XC_left_side,
            });
            state.Cursors[edge] = cursor;
        }
        X11.XDefineCursor(state.Display, state.Window, cursor);
        X11.XFlush(state.Display);
    }

    private static FieldInfo? _appliedCursorField;
    private static bool _appliedCursorLooked;

    // Blossom keeps the cursor it applied last and skips setting the same one again: set another one, then it.
    private static void ReapplyAppCursor()
    {
        if (!_appliedCursorLooked)
        {
            _appliedCursorLooked = true;
            _appliedCursorField = typeof(Shell).GetField("_appliedStandardCursor", BindingFlags.NonPublic | BindingFlags.Static);
            if (_appliedCursorField is null)
                Log.Warning("Title bar: Blossom's cursor was not found; the arrow comes back after the window's edges.");
        }
        SilkStandardCursor current = _appliedCursorField?.GetValue(null) is SilkStandardCursor c && (int)c >= 0 ? c : SilkStandardCursor.Default;
        Shell.SetCursor(current == SilkStandardCursor.Arrow ? SilkStandardCursor.Default : SilkStandardCursor.Arrow);
        Shell.SetCursor(current);
    }

    private static class X11
    {
        private const string Lib = "libX11.so.6";

        public const int ClientMessage = 33, ButtonRelease = 5;
        public const int MoveResizeMove = 8;
        public const nint ButtonReleaseMask = 1 << 3, SubstructureNotifyMask = 1 << 19, SubstructureRedirectMask = 1 << 20;
        public const uint Button1Mask = 1 << 8, Button3Mask = 1 << 10;
        public const nuint XA_ATOM = 4;
        public const uint XC_bottom_left_corner = 12, XC_bottom_right_corner = 14, XC_bottom_side = 16, XC_left_side = 70,
            XC_right_side = 96, XC_top_left_corner = 134, XC_top_right_corner = 136, XC_top_side = 138;

        /// <summary>
        /// Xlib's XEvent (a 192-byte union on 64-bit Linux) as the two kinds sent here: XClientMessageEvent (window,
        /// message type, format, five longs) and XButtonEvent (window, root, coordinates, state, button).
        /// </summary>
        [StructLayout(LayoutKind.Explicit, Size = 192)]
        public struct XEvent
        {
            [FieldOffset(0)] public int Type;
            [FieldOffset(32)] public nuint Window;
            // XClientMessageEvent
            [FieldOffset(40)] public nuint MessageType;
            [FieldOffset(48)] public int Format;
            [FieldOffset(56)] public nint L0;
            [FieldOffset(64)] public nint L1;
            [FieldOffset(72)] public nint L2;
            [FieldOffset(80)] public nint L3;
            [FieldOffset(88)] public nint L4;
            // XButtonEvent
            [FieldOffset(40)] public nuint Root;
            [FieldOffset(72)] public int RootX;
            [FieldOffset(76)] public int RootY;
            [FieldOffset(80)] public uint State;
            [FieldOffset(84)] public uint Button;
            [FieldOffset(88)] public int SameScreen;
        }

        [DllImport(Lib)]
        public static extern nuint XInternAtom(nint display, string name, int onlyIfExists);

        [DllImport(Lib)]
        public static extern nuint XDefaultRootWindow(nint display);

        [DllImport(Lib)]
        public static extern int XGetWindowProperty(nint display, nuint window, nuint property, nint offset, nint length, int delete,
            nuint requestedType, out nuint actualType, out int actualFormat, out nuint itemCount, out nuint bytesAfter, out nint data);

        [DllImport(Lib)]
        public static extern int XFree(nint data);

        [DllImport(Lib)]
        public static extern int XSendEvent(nint display, nuint window, int propagate, nint eventMask, ref XEvent e);

        [DllImport(Lib)]
        public static extern int XUngrabPointer(nint display, nuint time);

        [DllImport(Lib)]
        public static extern int XFlush(nint display);

        [DllImport(Lib)]
        public static extern int XQueryPointer(nint display, nuint window, out nuint root, out nuint child, out int rootX, out int rootY,
            out int winX, out int winY, out uint mask);

        [DllImport(Lib)]
        public static extern nuint XCreateFontCursor(nint display, uint shape);

        [DllImport(Lib)]
        public static extern int XDefineCursor(nint display, nuint window, nuint cursor);
    }
}
