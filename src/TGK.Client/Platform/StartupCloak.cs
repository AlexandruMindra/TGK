using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Blossom;

namespace TGK.Client.Platform;

/// <summary>
/// Keeps the window out of sight until TGK has drawn into it (Windows). GLFW shows the window the moment it creates
/// it, before anything is drawn: for about half a second it was white, with the system title bar, at another place,
/// and then jumped to the middle of the screen, lost the title bar and showed TGK. Now the window is cloaked from its
/// creation (DWM keeps it off the screen while it exists, is shown and is drawn into) until its first frame is on it,
/// and then appears whole, in place.
/// </summary>
internal static class StartupCloak
{
    private const int WH_CBT = 5, HCBT_CREATEWND = 3, DWMWA_CLOAK = 13, GWLP_WNDPROC = -4;
    private const uint WM_CREATE = 0x0001;
    private static readonly TimeSpan PollPeriod = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(3); // never stays hidden because of a missed frame

    private static nint _hook, _hwnd, _previousProc;

    /// <summary>Before the window is created (<see cref="Shell.Initialize"/>), on the thread that creates it.</summary>
    public static unsafe void Install()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 2)) // DWMWA_CLOAK
            return;
        _hook = SetWindowsHookExW(WH_CBT, (nint)(delegate* unmanaged<int, nint, nint, nint>)&OnCbt, 0, GetCurrentThreadId());
        if (_hook == 0)
            Log.Warning($"Startup: no window hook (error {Marshal.GetLastPInvokeError()}); the window shows before it is drawn.");
    }

    /// <summary>
    /// Once the window exists and the first view is set up: shows the window right after its first frame (or after
    /// <see cref="MaxWait"/> at the latest).
    /// </summary>
    public static void RevealAfterFirstFrame()
    {
        Unhook(); // the window exists by now, cloaked or not
        if (_hwnd == 0)
            return;
        int rendered = Shell.TotalRenders; // counts frames once they are presented
        var waited = Stopwatch.StartNew();
        IDisposable? poll = null;
        poll = Shell.PostPeriodic(PollPeriod, () =>
        {
            if (Shell.TotalRenders == rendered && waited.Elapsed < MaxWait)
                return;
            poll?.Dispose();
            Reveal();
        });
    }

    private static unsafe void Reveal()
    {
        nint hwnd = _hwnd;
        _hwnd = 0;
        int off = 0;
        int hr = DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, &off, sizeof(int));
        if (hr != 0)
            Log.Warning($"Startup: the window could not be uncloaked (0x{hr:X8}).");
    }

    // The thread's window creations, until the GLFW window (top-level, class GLFW30) is created. DWM does not take the
    // window yet at this point (E_HANDLE), so its window procedure is wrapped until WM_CREATE, which comes before GLFW
    // shows it.
    [UnmanagedCallersOnly]
    private static unsafe nint OnCbt(int code, nint wParam, nint lParam)
    {
        nint next = CallNextHookEx(_hook, code, wParam, lParam);
        if (code == HCBT_CREATEWND && _previousProc == 0 && ((CBT_CREATEWND*)lParam)->lpcs->hwndParent == 0 && IsGlfwWindow(wParam))
        {
            Unhook();
            _previousProc = SetWindowLongPtrW(wParam, GWLP_WNDPROC, (nint)(delegate* unmanaged<nint, uint, nint, nint, nint>)&OnCreating);
        }
        return next;
    }

    [UnmanagedCallersOnly]
    private static unsafe nint OnCreating(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        nint previous = _previousProc;
        nint result = CallWindowProcW(previous, hwnd, msg, wParam, lParam);
        if (msg == WM_CREATE)
        {
            SetWindowLongPtrW(hwnd, GWLP_WNDPROC, previous); // done: GLFW's own procedure again
            if (result != -1)
            {
                int on = 1;
                int hr = DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, &on, sizeof(int));
                if (hr == 0)
                    _hwnd = hwnd;
                else
                    Log.Warning($"Startup: the window could not be cloaked (0x{hr:X8}); it shows before it is drawn.");
            }
        }
        return result;
    }

    private static unsafe bool IsGlfwWindow(nint hwnd)
    {
        char* name = stackalloc char[16];
        int length = GetClassNameW(hwnd, name, 16);
        return new ReadOnlySpan<char>(name, length).SequenceEqual("GLFW30");
    }

    private static void Unhook()
    {
        if (_hook == 0)
            return;
        UnhookWindowsHookEx(_hook);
        _hook = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct CBT_CREATEWND
    {
        public CREATESTRUCTW* lpcs;
        public nint hwndInsertAfter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CREATESTRUCTW
    {
        public nint lpCreateParams, hInstance, hMenu, hwndParent;
        public int cy, cx, y, x, style;
        public nint lpszName, lpszClass;
        public uint dwExStyle;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookExW(int idHook, nint lpfn, nint hmod, uint threadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern unsafe int GetClassNameW(nint hwnd, char* name, int maxCount);

    [DllImport("user32.dll")]
    private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);

    [DllImport("user32.dll")]
    private static extern nint CallWindowProcW(nint previous, nint hwnd, uint msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("dwmapi.dll")]
    private static extern unsafe int DwmSetWindowAttribute(nint hwnd, int attribute, void* value, int size);
}
