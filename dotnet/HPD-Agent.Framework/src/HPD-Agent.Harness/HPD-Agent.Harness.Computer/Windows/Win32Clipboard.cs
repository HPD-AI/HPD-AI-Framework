using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Memory;
using Windows.Win32.System.Ole;
using Windows.Win32.System.StationsAndDesktops;
using Windows.Win32.UI.WindowsAndMessaging;

namespace HPD.Agent.ToolHarness.Computer.Windows;

/// <summary>
/// The Win32 clipboard through a message-only window the helper owns (window-vocabulary.yaml clipboard,
/// win32_clipboard_read and win32_clipboard_write; requirement own_window). The window's thread pumps messages, so
/// another app emptying the clipboard (WM_DESTROYCLIPBOARD to its owner) never waits on the helper. The clipboard is the
/// window station's: <see cref="IsSessionsOwn"/> says whether that is this desktop's own (requirement window_station_private).
/// </summary>
[SupportedOSPlatform("windows10.0")]
internal sealed class Win32Clipboard : IDisposable
{
    private readonly System.Threading.Thread _thread;
    private readonly TaskCompletionSource<nint> _window = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private uint _threadId;

    public Win32Clipboard()
    {
        _thread = new System.Threading.Thread(Pump) { IsBackground = true, Name = "hpd-win32-clipboard" };
        _thread.Start();
    }

    /// <summary>The message-only window, once its thread made it; 0 when it could not.</summary>
    public nint Window => _window.Task.Wait(TimeSpan.FromSeconds(2)) ? _window.Task.Result : 0;

    /// <summary>
    /// Whether the clipboard is this desktop's own: a window station of its own (not WinSta0), or WinSta0's interactive
    /// desktop (Default), whose clipboard is that session's. A hidden desktop inside WinSta0 (a desktop unit sharing the
    /// user's window station) shares the user's clipboard (rules.private_session_clipboard).
    /// </summary>
    public static unsafe bool IsSessionsOwn()
    {
        var station = Name((HANDLE)(nint)PInvoke.GetProcessWindowStation().Value);
        var desktop = Name((HANDLE)(nint)PInvoke.GetThreadDesktop(PInvoke.GetCurrentThreadId()).Value);
        if (station is null || desktop is null) return false;
        return !string.Equals(station, "WinSta0", StringComparison.OrdinalIgnoreCase) || string.Equals(desktop, "Default", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The helper's window station and desktop, and the top-level windows on that desktop: a startup diagnostic.</summary>
    public static unsafe string Describe()
    {
        var station = Name((HANDLE)(nint)PInvoke.GetProcessWindowStation().Value) ?? "?";
        var desktop = Name((HANDLE)(nint)PInvoke.GetThreadDesktop(PInvoke.GetCurrentThreadId()).Value) ?? "?";
        var titles = new List<string>();
        var count = 0;
        var title = stackalloc char[128];
        for (var w = PInvoke.GetTopWindow(default); !w.IsNull && count < 500; w = PInvoke.GetWindow(w, GET_WINDOW_CMD.GW_HWNDNEXT))
        {
            count++;
            var n = PInvoke.GetWindowText(w, title, 128);
            uint pid;
            PInvoke.GetWindowThreadProcessId(w, &pid);
            var style = (uint)PInvoke.GetWindowLong(w, WINDOW_LONG_PTR_INDEX.GWL_STYLE);
            if (titles.Count < 12) titles.Add($"\"{new string(title, 0, n)}\" pid {pid}{(PInvoke.IsWindowVisible(w) ? " visible" : "")}{((style & (uint)WINDOW_STYLE.WS_VISIBLE) != 0 ? " WS_VISIBLE" : "")}");
        }
        var root = PInvoke.GetDesktopWindow();
        var rootStyle = (uint)PInvoke.GetWindowLong(root, WINDOW_LONG_PTR_INDEX.GWL_STYLE);
        return $"{station}\\{desktop} (desktop window {(PInvoke.IsWindowVisible(root) ? "visible" : "not visible")}, style {rootStyle:X8}, user interactive {System.Environment.UserInteractive}): {count} top-level windows: {string.Join(", ", titles)}; helper pid {System.Environment.ProcessId}";
    }

    private static unsafe string? Name(HANDLE h)
    {
        if (h.IsNull) return null;
        var buf = stackalloc char[256];
        uint needed;
        return PInvoke.GetUserObjectInformation(h, USER_OBJECT_INFORMATION_INDEX.UOI_NAME, buf, 512, &needed) ? new string(buf) : null;
    }

    public unsafe (Evidence<string> Text, Evidence<long> Sequence, bool Busy) Read(TimeSpan budget)
    {
        lock (_gate)
        {
            if (!Open(budget)) return (Evidence<string>.Unknown("another app holds the clipboard"), Evidence<long>.Unknown("busy"), true);
            try
            {
                var sequence = Evidence<long>.Known(PInvoke.GetClipboardSequenceNumber());
                if (!PInvoke.IsClipboardFormatAvailable((uint)CLIPBOARD_FORMAT.CF_UNICODETEXT))
                    return (PInvoke.IsClipboardFormatAvailable(0) ? Evidence<string>.Absent("the clipboard holds no text") : Evidence<string>.Known(""), sequence, false);
                var data = PInvoke.GetClipboardData((uint)CLIPBOARD_FORMAT.CF_UNICODETEXT);
                if (data.IsNull) return (Evidence<string>.Unknown("the text could not be read"), sequence, false);
                var p = PInvoke.GlobalLock((HGLOBAL)(nint)data.Value);
                if (p is null) return (Evidence<string>.Unknown("the text could not be locked"), sequence, false);
                try { return (Evidence<string>.Known(new string((char*)p)), sequence, false); }
                finally { PInvoke.GlobalUnlock((HGLOBAL)(nint)data.Value); }
            }
            finally { PInvoke.CloseClipboard(); }
        }
    }

    /// <summary>Puts the text on the clipboard as CF_UNICODETEXT, owned by the helper's window; null when it went on, else why not.</summary>
    public unsafe string? Write(string text, TimeSpan budget, out bool busy)
    {
        busy = false;
        lock (_gate)
        {
            if (Window == 0) return "the helper has no window to own the clipboard";
            if (!Open(budget)) { busy = true; return "another app holds the clipboard"; }
            try
            {
                if (!PInvoke.EmptyClipboard()) return "the clipboard could not be emptied";
                var bytes = (nuint)((text.Length + 1) * sizeof(char));
                var mem = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, bytes);
                if (mem.IsNull) return "out of memory";
                var p = PInvoke.GlobalLock(mem);
                fixed (char* src = text) Buffer.MemoryCopy(src, p, (long)bytes, text.Length * sizeof(char));
                ((char*)p)[text.Length] = '\0';
                PInvoke.GlobalUnlock(mem);
                // On success the system owns the memory; on failure it is ours to free.
                if (PInvoke.SetClipboardData((uint)CLIPBOARD_FORMAT.CF_UNICODETEXT, (HANDLE)(nint)mem.Value).IsNull) { PInvoke.GlobalFree(mem); return "SetClipboardData failed"; }
                return null;
            }
            finally { PInvoke.CloseClipboard(); }
        }
    }

    /// <summary>OpenClipboard fails while another app holds it: retry for the budget (spec clipboard.read_text.windows).</summary>
    private unsafe bool Open(TimeSpan budget)
    {
        var until = DateTime.UtcNow + budget;
        var hwnd = new HWND(Window);
        while (true)
        {
            if (PInvoke.OpenClipboard(hwnd)) return true;
            if (DateTime.UtcNow >= until) return false;
            System.Threading.Thread.Sleep(20);
        }
    }

    private unsafe void Pump()
    {
        _threadId = PInvoke.GetCurrentThreadId();
        HWND hwnd;
        fixed (char* cls = "STATIC") hwnd = PInvoke.CreateWindowEx(0, cls, null, 0, 0, 0, 0, 0, new HWND(-3) /* HWND_MESSAGE */, default, default, null);
        _window.TrySetResult((nint)hwnd.Value);
        if (hwnd.IsNull) return;
        MSG msg;
        while (PInvoke.GetMessage(&msg, default, 0, 0).Value > 0)
        {
            PInvoke.TranslateMessage(&msg);
            PInvoke.DispatchMessage(&msg);
        }
        PInvoke.DestroyWindow(hwnd);
    }

    public void Dispose()
    {
        if (_threadId != 0) PInvoke.PostThreadMessage(_threadId, PInvoke.WM_QUIT, default, default);
        _thread.Join(TimeSpan.FromSeconds(1));
    }
}
