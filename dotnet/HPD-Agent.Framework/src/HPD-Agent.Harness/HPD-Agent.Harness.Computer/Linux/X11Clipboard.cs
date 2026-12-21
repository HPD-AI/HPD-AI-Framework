using System.Collections.Concurrent;
using System.Text;
using HPD.Agent.ToolHarness.Computer.Linux.Wayland;
using HPD.Agent.ToolHarness.Computer.Linux.X11;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>
/// The X11 CLIPBOARD selection through a hidden window the helper owns (window-vocabulary.yaml clipboard,
/// x11_selection_read and x11_selection_own; requirement own_window). An X11 selection is not stored by the server: its
/// owner answers every request for it, so a write lasts while this helper runs (clipboard.rules). One thread owns the
/// display: it runs the work and answers SelectionRequest events for as long as the selection is ours.
/// </summary>
internal sealed class X11Clipboard : IDisposable
{
    // X.h event types and the XSelectionRequestEvent / XSelectionEvent layouts (LP64).
    private const int SelectionClear = 29, SelectionRequest = 30, SelectionNotify = 31;
    private const int PropModeReplace = 0;
    private const nuint XaAtom = 4;

    private readonly nint _display;
    private readonly nuint _window;
    private readonly nuint _clipboard, _utf8, _targets, _incr, _property;
    private readonly BlockingCollection<Action> _work = new();
    private readonly System.Threading.Thread _thread;
    private byte[]? _owned;
    private TaskCompletionSource<nuint>? _converting;
    private volatile bool _stop;

    private X11Clipboard(nint display)
    {
        _display = display;
        var root = Xlib.XDefaultRootWindow(display);
        _window = Xlib.XCreateSimpleWindow(display, root, 0, 0, 1, 1, 0, 0, 0); // never mapped
        _clipboard = Xlib.XInternAtom(display, "CLIPBOARD", 0);
        _utf8 = Xlib.XInternAtom(display, "UTF8_STRING", 0);
        _targets = Xlib.XInternAtom(display, "TARGETS", 0);
        _incr = Xlib.XInternAtom(display, "INCR", 0);
        _property = Xlib.XInternAtom(display, "HPD_CLIPBOARD", 0);
        Xlib.XFlush(display);
        _thread = new System.Threading.Thread(Loop) { IsBackground = true, Name = "hpd-x11-clipboard" };
        _thread.Start();
    }

    public static X11Clipboard? TryOpen()
    {
        if (string.IsNullOrEmpty(global::System.Environment.GetEnvironmentVariable("DISPLAY"))) return null;
        nint d;
        try { d = Xlib.XOpenDisplay(null); }
        catch (DllNotFoundException) { return null; }
        if (d == 0) return null;
        Xlib.IgnoreErrors();
        return new X11Clipboard(d);
    }

    /// <summary>The CLIPBOARD as UTF-8 text: empty when nobody owns it, Absent when its owner offers no text.</summary>
    public async Task<Evidence<string>> ReadAsync(TimeSpan budget, CancellationToken ct)
    {
        var result = new TaskCompletionSource<Evidence<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            var owner = Xlib.XGetSelectionOwner(_display, _clipboard);
            if (owner == 0) { result.TrySetResult(Evidence<string>.Known("")); return; } // no owner: empty, not unknown
            if (owner == _window && _owned is { } mine) { result.TrySetResult(Evidence<string>.Known(Encoding.UTF8.GetString(mine))); return; }
            var converting = new TaskCompletionSource<nuint>(TaskCreationOptions.RunContinuationsAsynchronously);
            _converting = converting;
            Xlib.XConvertSelection(_display, _clipboard, _utf8, _property, _window, 0);
            Xlib.XFlush(_display);
            converting.Task.ContinueWith(t => _work.Add(() =>
            {
                if (t.Result == 0) { result.TrySetResult(Evidence<string>.Absent("the clipboard holds no text")); return; }
                result.TrySetResult(Property());
            }), TaskScheduler.Default);
        });
        var done = await Task.WhenAny(result.Task, Task.Delay(budget, ct)).ConfigureAwait(false);
        return done == result.Task ? await result.Task.ConfigureAwait(false) : Evidence<string>.Unknown("the clipboard's owner did not answer in time");
    }

    /// <summary>Takes the CLIPBOARD selection with <paramref name="text"/>; false when the server did not make us its owner.</summary>
    public async Task<bool> WriteAsync(string text, CancellationToken ct)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            _owned = Encoding.UTF8.GetBytes(text);
            Xlib.XSetSelectionOwner(_display, _clipboard, _window, 0);
            result.TrySetResult(Xlib.XGetSelectionOwner(_display, _clipboard) == _window);
        });
        return await result.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private unsafe Evidence<string> Property()
    {
        nuint type, items, after;
        int format;
        byte* prop;
        if (Xlib.XGetWindowProperty(_display, _window, _property, 0, 1 << 24, 1, Xlib.AnyPropertyType, &type, &format, &items, &after, &prop) != 0 || prop == null)
            return Evidence<string>.Unknown("the converted text could not be read");
        try
        {
            if (type == _incr) return Evidence<string>.Unknown("the text is sent in increments (INCR), which this helper does not read yet");
            return format == 8 ? Evidence<string>.Known(Encoding.UTF8.GetString(prop, (int)items)) : Evidence<string>.Unknown($"unexpected format {format}");
        }
        finally { Xlib.XFree(prop); }
    }

    private unsafe void Loop()
    {
        var ev = stackalloc byte[Xlib.EventSize];
        var pfd = new Libc.PollFd { Fd = Xlib.XConnectionNumber(_display), Events = 1 }; // POLLIN
        while (!_stop)
        {
            while (_work.TryTake(out var work)) work();
            while (Xlib.XPending(_display) > 0)
            {
                Xlib.XNextEvent(_display, ev);
                switch (*(int*)ev)
                {
                    case SelectionRequest: Answer(ev); break;
                    case SelectionClear: _owned = null; break; // another client took the clipboard
                    case SelectionNotify:
                        _converting?.TrySetResult(*(nuint*)(ev + 56)); // property, None when refused
                        _converting = null;
                        break;
                }
            }
            Libc.poll(&pfd, 1, 50);
        }
    }

    /// <summary>Answers another client's request for our selection: TARGETS, or the text as UTF8_STRING.</summary>
    private unsafe void Answer(byte* req)
    {
        // XSelectionRequestEvent: requestor 40, selection 48, target 56, property 64, time 72.
        var requestor = *(nuint*)(req + 40);
        var selection = *(nuint*)(req + 48);
        var target = *(nuint*)(req + 56);
        var property = *(nuint*)(req + 64);
        var time = *(nuint*)(req + 72);
        if (property == 0) property = target; // an obsolete client
        if (_owned is not { } text) property = 0;
        else if (target == _targets)
        {
            var atoms = stackalloc nuint[] { _targets, _utf8 };
            Xlib.XChangeProperty(_display, requestor, property, XaAtom, 32, PropModeReplace, (byte*)atoms, 2);
        }
        else if (target == _utf8)
            fixed (byte* p = text) Xlib.XChangeProperty(_display, requestor, property, _utf8, 8, PropModeReplace, p, text.Length);
        else property = 0; // no other format is offered
        var ev = stackalloc byte[Xlib.EventSize];
        new Span<byte>(ev, Xlib.EventSize).Clear();
        // XSelectionEvent: type 0, send_event 16, display 24, requestor 32, selection 40, target 48, property 56, time 64.
        *(int*)ev = SelectionNotify;
        *(int*)(ev + 16) = 1;
        *(nint*)(ev + 24) = _display;
        *(nuint*)(ev + 32) = requestor;
        *(nuint*)(ev + 40) = selection;
        *(nuint*)(ev + 48) = target;
        *(nuint*)(ev + 56) = property;
        *(nuint*)(ev + 64) = time;
        Xlib.XSendEvent(_display, requestor, 0, 0, ev);
        Xlib.XFlush(_display);
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(TimeSpan.FromSeconds(1));
        Xlib.XDestroyWindow(_display, _window);
        Xlib.XCloseDisplay(_display);
    }
}
