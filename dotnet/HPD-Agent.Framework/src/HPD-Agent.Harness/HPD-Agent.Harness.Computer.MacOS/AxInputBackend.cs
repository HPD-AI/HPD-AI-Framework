using System.Globalization;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>
/// Physical keyboard and text input on macOS through CGEvent (spec routes <c>mac_cgevent_hid</c>,
/// <c>mac_cgevent_unicode_pid</c>), chosen from the generated ladders by <see cref="InputPlanner"/>. Keys go to
/// the HID tap and need the target application frontmost (made so through AXFrontmost only when focus_steal is
/// allowed); text is a Unicode string posted to the target process, which must have a focused element.
/// Both need the Accessibility permission. Pointer input waits for capture.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class AxInputBackend : IInputBackend
{
    private const string Platform = "macos";
    private static readonly HashSet<string> Implemented = new(StringComparer.Ordinal) { "mac_cgevent_hid", "mac_cgevent_unicode_pid" };
    private static readonly TimeSpan KeyGap = TimeSpan.FromMilliseconds(8); // spec timing.key_gap_ms, CUA_mac
    private const int ChunkUnits = 64; // spec text.rules: HCU macOS chunk size
    private readonly SemaphoreSlim _gate = new(1, 1);

    public IReadOnlyList<InputRoute> AvailableRoutes { get; } =
        AX.AXIsProcessTrusted() != 0 ? InputRouteCatalog.All.Where(r => Implemented.Contains(r.Id)).ToList() : [];

    public async ValueTask<Outcome> SendAsync(InputRequest request, WindowId? target, Effect allowed, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var kind = InputPlanner.KindOf(request);
        if (AvailableRoutes.Count == 0) return Outcome.Refused(RefusalCode.PermissionMissing, $"{Platform}.{kind.ToString().ToLowerInvariant()}");
        var plan = InputPlanner.Choose(Platform, kind, allowed, AvailableRoutes);
        if (!plan.Chosen) return Outcome.Refused(plan.Refusal!.Value, $"{Platform}.{kind.ToString().ToLowerInvariant()}", plan.Detail);
        var route = plan.Route!.Id;
        if (request is KeyChordInput chord && InputPlanner.IsBlocked("macos", chord)) return Outcome.Refused(RefusalCode.BlockedCombo, route);
        if (request is not (KeyChordInput or TextInput)) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "pointer input needs a capture (not built yet)");
        if (target is null || !TryPid(target.Value, out var pid)) return Outcome.Refused(RefusalCode.ForegroundUnavailable, route, "needs an AX window id");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (route == "mac_cgevent_hid")
            {
                if (!await FrontmostAsync(pid, allowed, cancellationToken).ConfigureAwait(false))
                    return Outcome.Refused(RefusalCode.ForegroundUnavailable, route, (allowed & Effect.FocusSteal) == 0 ? "the app is not frontmost; focus_steal is not allowed" : "the app did not come to the front");
                return await ChordAsync((KeyChordInput)request, route, cancellationToken).ConfigureAwait(false);
            }
            if (!HasFocusedElement(pid)) return Outcome.Refused(RefusalCode.FocusUnproven, route, "the app has no focused element");
            return await TextAsync(pid, ((TextInput)request).Text, route, deadline, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private static async Task<Outcome> ChordAsync(KeyChordInput chord, string route, CancellationToken ct)
    {
        ulong flags = 0;
        var mods = new List<ushort>();
        foreach (var m in chord.Modifiers)
        {
            if (NativeKeyCodes.MacVirtualKey(m) is not { } vk) return Outcome.Refused(RefusalCode.UnsupportedKey, route, $"no key code for {m}");
            mods.Add(vk);
            flags |= FlagOf(m);
        }
        if (NativeKeyCodes.MacVirtualKey(chord.Key) is not { } key) return Outcome.Refused(RefusalCode.UnsupportedKey, route);
        var held = 0UL;
        foreach (var (vk, i) in mods.Select((v, i) => (v, i)))
        {
            held |= FlagOf(chord.Modifiers[i]);
            Post(vk, true, held);
            await Task.Delay(KeyGap, ct).ConfigureAwait(false);
        }
        Post(key, true, flags);
        await Task.Delay(KeyGap, ct).ConfigureAwait(false);
        Post(key, false, flags);
        for (var i = mods.Count - 1; i >= 0; i--)
        {
            held &= ~FlagOf(chord.Modifiers[i]);
            await Task.Delay(KeyGap, ct).ConfigureAwait(false);
            Post(mods[i], false, held);
        }
        return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "a key press has no generic proof; read the target");
    }

    private static ulong FlagOf(Modifier m) => m switch
    {
        Modifier.Shift or Modifier.LeftShift or Modifier.RightShift => CG.FlagShift,
        Modifier.Ctrl or Modifier.LeftCtrl or Modifier.RightCtrl => CG.FlagControl,
        Modifier.Alt or Modifier.LeftAlt or Modifier.RightAlt => CG.FlagAlternate,
        _ => CG.FlagCommand,
    };

    private static void Post(ushort vk, bool down, ulong flags)
    {
        using var ev = CFRef.Own(CG.CGEventCreateKeyboardEvent(0, vk, down ? (byte)1 : (byte)0));
        if (ev.IsInvalid) return;
        CG.CGEventSetFlags(ev.Ptr, flags);
        CG.CGEventPost(CG.HidEventTap, ev.Ptr);
    }

    /// <summary>Unicode text in chunks on grapheme-cluster boundaries (spec text.rules), each a key down/up carrying the string.</summary>
    private static async Task<Outcome> TextAsync(int pid, string text, string route, Deadline deadline, CancellationToken ct)
    {
        var chunks = new List<string>();
        var e = StringInfo.GetTextElementEnumerator(text);
        var current = new System.Text.StringBuilder();
        while (e.MoveNext())
        {
            var g = e.GetTextElement();
            if (current.Length > 0 && current.Length + g.Length > ChunkUnits) { chunks.Add(current.ToString()); current.Clear(); }
            current.Append(g);
        }
        if (current.Length > 0) chunks.Add(current.ToString());
        var sent = 0;
        foreach (var chunk in chunks)
        {
            if (deadline.Expired)
                return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Partial, route, [], RefusalCode.TextDropped, $"{TextUnits.CodePoints(text[..sent])} of {TextUnits.CodePoints(text)} code points sent (deadline)");
            PostString(pid, chunk, true);
            PostString(pid, chunk, false);
            sent += chunk.Length;
            await Task.Delay(KeyGap, ct).ConfigureAwait(false);
        }
        return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: "typed; read the field back (route evidence field_readback)");
    }

    private static unsafe void PostString(int pid, string s, bool down)
    {
        using var ev = CFRef.Own(CG.CGEventCreateKeyboardEvent(0, 0, down ? (byte)1 : (byte)0));
        if (ev.IsInvalid) return;
        fixed (char* p = s) CG.CGEventKeyboardSetUnicodeString(ev.Ptr, (nuint)s.Length, p);
        CG.CGEventPostToPid(pid, ev.Ptr);
    }

    private static unsafe int FrontmostPid()
    {
        using var system = CFRef.Own(AX.AXUIElementCreateSystemWide());
        var app = AxCall.Copy(system.Ptr, "AXFocusedApplication");
        if (!app.IsKnown) return -1;
        using var a = app.Value!;
        int pid;
        return AX.AXUIElementGetPid(a.Ptr, &pid) == AXError.Success ? pid : -1;
    }

    private static async Task<bool> FrontmostAsync(int pid, Effect allowed, CancellationToken ct)
    {
        if (FrontmostPid() == pid) return true;
        if ((allowed & Effect.FocusSteal) == 0) return false;
        using (var app = CFRef.Own(AX.AXUIElementCreateApplication(pid)))
            AX.AXUIElementSetAttributeValue(app.Ptr, CF.Str("AXFrontmost"), CF.True);
        // spec timing.foreground_activation_ms total 750, polled every 25.
        for (var i = 0; i < 30; i++)
        {
            if (FrontmostPid() == pid) return true;
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
        return FrontmostPid() == pid;
    }

    private static bool HasFocusedElement(int pid)
    {
        using var app = CFRef.Own(AX.AXUIElementCreateApplication(pid));
        var focused = AxCall.Copy(app.Ptr, "AXFocusedUIElement");
        if (focused.IsKnown) focused.Value!.Dispose();
        return focused.IsKnown;
    }

    private static bool TryPid(WindowId id, out int pid)
    {
        pid = 0;
        var p = id.Value.Split('|');
        return p.Length == 4 && p[0] == "ax" && int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out pid);
    }

    public ValueTask DisposeAsync()
    {
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
