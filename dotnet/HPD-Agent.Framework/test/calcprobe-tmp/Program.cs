using System.Diagnostics;
using System.Runtime.InteropServices;
using IAccessible = Interop.UIAutomationClient.IAccessible;
using Interop.UIAutomationClient;

static class P
{
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, nint l);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(nint h, EnumProc p, nint l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(nint h, char[] b, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint h, char[] b, int n);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint h);
    [DllImport("oleacc.dll")] static extern int AccessibleObjectFromWindow(nint h, uint id, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object o);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint h);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, nuint extra);
    [DllImport("user32.dll")] static extern nint SendMessageTimeout(nint h, uint m, nint w, nint l, uint f, uint t, out nint r);
    [DllImport("oleacc.dll")] static extern int AccessibleObjectFromPoint(System.Drawing.Point p, out IAccessible a, out object child);
    delegate bool EnumProc(nint h, nint l);
    static string Text(nint h) { var b = new char[300]; return new string(b, 0, GetWindowText(h, b, 300)); }
    static string Class(nint h) { var b = new char[300]; return new string(b, 0, GetClassName(h, b, 300)); }

    static T Try<T>(string what, Func<T> f)
    {
        var c = Stopwatch.StartNew();
        try { var r = f(); Console.WriteLine($"{what}: {r}  [{c.ElapsedMilliseconds} ms]"); return r; }
        catch (Exception e) { Console.WriteLine($"{what}: {e.GetType().Name} 0x{e.HResult:x8} {e.Message}  [{c.ElapsedMilliseconds} ms]"); return default!; }
    }

    static string Say(IAccessible a) { if (a is null) return "null"; string s = ""; try { a.accLocation(out var x, out var y, out var w, out var h, 0); s = $" at {x},{y} {w}x{h}"; } catch (Exception e) { s = " loc " + e.HResult.ToString("x"); }
        object st = null, role = null; string n = null, v = null, d = null; try { st = a.get_accState(0); } catch { } try { role = a.get_accRole(0); } catch { } try { n = a.get_accName(0); } catch { } try { v = a.get_accValue(0); } catch (Exception e) { v = "!" + e.HResult.ToString("x"); } try { d = a.get_accDescription(0); } catch { }
        return $"role {role} name '{n}' value '{v}' desc '{d}' state {st:x}{s}"; }

    static IAccessible Find(IAccessible a, int role, int depth)
    {
        try { if (Convert.ToInt32(a.get_accRole(0)) == role) return a; } catch { }
        if (depth == 0) return null;
        int n; try { n = Math.Min(a.accChildCount, 60); } catch { return null; }
        for (var i = 1; i <= n; i++) { try { if (a.get_accChild(i) is IAccessible c && Find(c, role, depth - 1) is { } f) return f; } catch { } }
        return null;
    }

    [STAThread]
    static void Main(string[] args)
    {
        var place = Directory.CreateTempSubdirectory("cp").FullName;
        var file = Path.Combine(place, "probe.csv");
        File.WriteAllLines(file, Enumerable.Range(1, 60).Select(r => string.Join(",", "abcde".Select(c => $"{c}{r}"))));
        Process.Start(new ProcessStartInfo(args[0], new[] { $"-env:UserInstallation={new Uri(Path.Combine(place, "profile")).AbsoluteUri}", "--norestore", "--infilter=CSV:44,34,76,1", "--calc", file }));
        nint top = 0;
        for (var i = 0; i < 240 && top == 0; i++) { Thread.Sleep(250); EnumWindows((h, _) => { if (IsWindowVisible(h) && Text(h).Contains("probe")) top = h; return true; }, 0); }
        Console.WriteLine($"window {top:x} {Text(top)} {Class(top)}");
        Thread.Sleep(5000);
        var windows = new List<nint> { top };
        EnumChildWindows(top, (h, _) => { windows.Add(h); return true; }, 0);
        IAccessible table = null;
        foreach (var h in windows)
        {
            var iid = typeof(IAccessible).GUID;
            var hr = AccessibleObjectFromWindow(h, 0xFFFFFFFC, ref iid, out var o);
            Console.WriteLine($" hwnd {h:x} {Class(h)} visible {IsWindowVisible(h)} hr {hr:x} {(o is IAccessible a ? Say(a) + " children " + a.accChildCount : "")}");
            table ??= o is IAccessible b ? Try("  table under it", () => Find(b, 0x18, 12) is { } f ? f : null) : null;
        }
        if (table is null) { Console.WriteLine("no table"); return; }
        Console.WriteLine("table: " + Say(table));
        Try("child count", () => table.accChildCount);
        foreach (var i in new[] { 1, 2, 5, 16384, 16385, 16386, 5 * 16384 + 3, 54 * 16384 + 2, 500 * 16384 + 2, 131000 * 16384 + 2 })
            Try($"accChild({i})", () => Say(table.get_accChild(i) as IAccessible));
        Try("again accChild(5)", () => Say(table.get_accChild(5) as IAccessible));
        Try("500 cells", () => { var n = 0; for (var r = 0; r < 50; r++) for (var c = 0; c < 10; c++) if (table.get_accChild(r * 16384 + c + 1) is IAccessible x && x.get_accName(0) != null) n++; return n; });
        Try("focus", () => table.accFocus is IAccessible f ? Say(f) : table.accFocus);
        Try("selection", () => table.accSelection is IAccessible f ? Say(f) : table.accSelection);

        var uia = (IUIAutomation)new CUIAutomation8();
        IUIAutomationElement Uia(IAccessible a) => uia.ElementFromIAccessible(a, 0);
        string Tell(IUIAutomationElement e) => e is null ? "null" : $"type {e.CurrentControlType} name '{e.CurrentName}' fw {e.CurrentFrameworkId} class {e.CurrentClassName} rid {string.Join('.', ((Array)e.GetRuntimeId() ?? Array.Empty<int>()).Cast<object>())} box {e.CurrentBoundingRectangle.left},{e.CurrentBoundingRectangle.top} value '{e.GetCurrentPropertyValue(30045)}' legacy '{e.GetCurrentPropertyValue(30093)}' sel {e.GetCurrentPropertyValue(30079)} griditem {e.GetCurrentPropertyValue(30029)} grid {e.GetCurrentPropertyValue(30030)} table {e.GetCurrentPropertyValue(30038)} legacyAvail {e.GetCurrentPropertyValue(30090)} text {e.GetCurrentPropertyValue(30040)} selitem {e.GetCurrentPropertyValue(30036)}";
        Try("uia table from IAccessible", () => Tell(Uia(table)));
        Try("uia cell from IAccessible", () => Tell(Uia((IAccessible)table.get_accChild(16386))));
        Try("uia cell again", () => Tell(Uia((IAccessible)table.get_accChild(16386))));
        Try("uia other cell", () => Tell(Uia((IAccessible)table.get_accChild(54 * 16384 + 2))));

        // From UIA's own side: the table found by a search, its walk and its way back to IAccessible.
        var root = uia.ElementFromHandle(top);
        IUIAutomationElement found = null;
        Try("uia find table", () => Tell(found = root.FindFirst(TreeScope.TreeScope_Descendants, uia.CreatePropertyCondition(30003, 50036))));
        if (found is not null)
        {
            IUIAutomationLegacyIAccessiblePattern legacy = null;
            Try("legacy pattern", () => { legacy = (IUIAutomationLegacyIAccessiblePattern)found.GetCurrentPattern(10018); return legacy is not null; });
            object back = null;
            Try("GetIAccessible", () => { back = legacy.GetIAccessible(); return back is not null; });
            Try("cell from it", () => Say(((IAccessible)back).get_accChild(16386) as IAccessible));
            Try("uia of that", () => Tell(Uia((IAccessible)((IAccessible)back).get_accChild(16386))));
            var w = uia.ControlViewWalker;
            IUIAutomationElement first = null;
            Try("first child", () => Tell(first = w.GetFirstChildElement(found)));
            Try("next", () => Tell(first = w.GetNextSiblingElement(first)));
            var r = found.CurrentBoundingRectangle;
            Try("hit", () => Tell(uia.ElementFromPoint(new tagPOINT { x = r.left + 150, y = r.top + 30 })));
            Try("hit's parent", () => Tell(w.GetParentElement(uia.ElementFromPoint(new tagPOINT { x = r.left + 150, y = r.top + 30 }))));
        }
        IUIAutomationGridPattern grid = null;
        Try("grid of msaa table", () => { grid = (IUIAutomationGridPattern)Uia(table).GetCurrentPattern(10006); return grid is not null; });
        Try("grid size", () => $"{grid.CurrentRowCount} x {grid.CurrentColumnCount}");
        IUIAutomationElement cell = null;
        Try("grid item 1,1", () => Tell(cell = grid.GetItem(1, 1)));
        Try("grid item 54,1", () => Tell(grid.GetItem(54, 1)));
        cell ??= Uia((IAccessible)table.get_accChild(16386));
        Try("cell parent", () => Tell(uia.ControlViewWalker.GetParentElement(cell)));
        Try("cell previous", () => Tell(uia.ControlViewWalker.GetPreviousSiblingElement(cell)));
        Try("cell row/col", () => $"{cell.GetCurrentPropertyValue(30064)},{cell.GetCurrentPropertyValue(30065)}");
        Try("cell patterns", () => string.Join(' ', new[] { 10000, 10002, 10005, 10007, 10010, 10013, 10014, 10015, 10017, 10018 }.Where(p => cell.GetCurrentPattern(p) is not null)));
        Try("cell SetFocus", () => { cell.SetFocus(); return "done"; });
        Try("table selection pattern", () => Uia(table).GetCurrentPattern(10001) is not null);
        // Its greeting goes first: it keeps the sheet from being used.
        EnumWindows((h, _) => { if (IsWindowVisible(h) && Text(h).StartsWith("Welcome")) SendMessageTimeout(h, 0x10, 0, 0, 2, 2000, out nint _); return true; }, 0);
        Thread.Sleep(1500);
        SetForegroundWindow(top); Thread.Sleep(500);
        Console.WriteLine($"front {Text(GetForegroundWindow())}");
        IAccessible C(int r, int c) => (IAccessible)table.get_accChild(r * 16384 + c + 1);
        string St(int r, int c) => $"{C(r, c).get_accName(0)}={C(r, c).get_accState(0):x}";
        string Ia2(int r, int c) { try {
            var sp = (IServiceProvider2)C(r, c); var svc = typeof(IAccessible).GUID; var iid = new Guid("E89F726E-C4F4-4c19-BB19-B647D7FA8478");
            if (sp.QueryService(ref svc, ref iid, out var p) != 0) return "no ia2";
            unsafe { int st = 0; var hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)(*(nint**)p)[28 + 7])(p, &st); return $"hr {hr:x} states {st:x}"; } } catch (Exception e) { return e.GetType().Name; } }
        void State(string when) { Try(when, () => string.Join(' ', St(0, 0), St(2, 1), St(3, 1), St(3, 2)) + " | table focus " + (table.accFocus is IAccessible f ? Say(f) : table.accFocus) + " | sel " + (table.accSelection is IAccessible z ? Say(z) : table.accSelection) + " | uia focus " + Tell(uia.GetFocusedElement())); 
            Try("  uia state", () => $"{Uia(C(2, 1)).GetCurrentPropertyValue(30096):x} focus {Uia(C(2, 1)).CurrentHasKeyboardFocus}"); }
        State("before");
        Try("accSelect 3", () => { C(2, 1).accSelect(3, 0); Thread.Sleep(700); return ""; }); State("after accSelect 3");
        Try("SetFocus", () => { Uia(C(3, 2)).SetFocus(); Thread.Sleep(700); return ""; }); State("after SetFocus on C4");
        Try("accSelect 1", () => { C(2, 1).accSelect(1, 0); Thread.Sleep(700); return ""; }); State("after accSelect 1");
        Try("accSelect 2", () => { C(2, 1).accSelect(2, 0); Thread.Sleep(700); return ""; }); State("after accSelect 2");
        Try("legacy Select on the table's cell", () => { ((IUIAutomationLegacyIAccessiblePattern)grid.GetItem(2, 1).GetCurrentPattern(10018)).Select(3); Thread.Sleep(700); return ""; }); State("after legacy");
        void Key(byte k, bool shift) { if (shift) keybd_event(0x10, 0x2a, 0, 0); keybd_event(k, 0, 1, 0); keybd_event(k, 0, 3, 0); if (shift) keybd_event(0x10, 0x2a, 2, 0); Thread.Sleep(500); }
        Key(0x28, false); State("after down");
        Key(0x28, true); Key(0x27, true); State("after shift+down shift+right");
        Try("wanted attributes", () => Ia2(2, 1));
        Try("name box", () => { var e = root.FindFirst(TreeScope.TreeScope_Descendants, uia.CreatePropertyCondition(30003, 50003)); return Tell(e) + " text " + Tell(root.FindFirst(TreeScope.TreeScope_Descendants, uia.CreatePropertyCondition(30003, 50004))); });
        foreach (var x in Process.GetProcessesByName("soffice.bin")) x.Kill();
    }
    [ComImport, Guid("6d5140c1-7436-11ce-8034-00aa006009fa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IServiceProvider2 { [PreserveSig] int QueryService(ref Guid service, ref Guid riid, out nint p); }
}
