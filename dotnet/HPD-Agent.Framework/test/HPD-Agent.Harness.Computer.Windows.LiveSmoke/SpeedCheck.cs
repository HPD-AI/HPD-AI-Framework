using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Windows;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Accessibility;

/// <summary>
/// What the UI Automation calls cost: the backend's own reads beside the same walk made here call by call, with fewer
/// properties and in bulk. It fails only when a window read at once differs from the same window read step by step.
/// </summary>
[SupportedOSPlatform("windows10.0")]
internal static class SpeedCheck
{
    /// <summary>As many properties as the backend reads of an element, and the few most rules need.</summary>
    private const string
        Many = "AutomationId ClassName ControlType ExpandCollapseExpandCollapseState FrameworkId FullDescription GridColumnCount GridItemColumn GridItemRow GridRowCount HasKeyboardFocus HeadingLevel HelpText "
            + "IsDataValidForForm IsDialog IsEnabled IsOffscreen IsPassword IsRequiredForForm LegacyIAccessibleState Name NativeWindowHandle ProcessId RangeValueMaximum RangeValueMinimum RangeValueSmallChange RangeValueValue "
            + "ScrollHorizontalScrollPercent ScrollVerticalScrollPercent SelectionCanSelectMultiple SelectionItemIsSelected ToggleToggleState TransformCanMove TransformCanResize ValueIsReadOnly WindowIsModal WindowWindowVisualState "
            + "IsExpandCollapsePatternAvailable IsGridPatternAvailable IsGridItemPatternAvailable IsInvokePatternAvailable IsItemContainerPatternAvailable IsLegacyIAccessiblePatternAvailable IsRangeValuePatternAvailable "
            + "IsScrollPatternAvailable IsScrollItemPatternAvailable IsSelectionPatternAvailable IsSelectionItemPatternAvailable IsTablePatternAvailable IsTableItemPatternAvailable IsTextPatternAvailable IsTogglePatternAvailable "
            + "IsTransformPatternAvailable IsValuePatternAvailable IsVirtualizedItemPatternAvailable IsWindowPatternAvailable RuntimeId BoundingRectangle",
        Few = "RuntimeId BoundingRectangle ControlType Name AutomationId IsEnabled IsOffscreen IsPassword HasKeyboardFocus FrameworkId NativeWindowHandle IsValuePatternAvailable IsTogglePatternAvailable IsSelectionItemPatternAvailable IsExpandCollapsePatternAvailable";

    private const int MostElements = 2000;

    public static async Task<string?> RunAsync(IAccessibilityBackend a11y, IInputBackend input, string fixture, string browser, string? soffice)
    {
        var place = Directory.CreateTempSubdirectory("hpd-speed-").FullName;
        var run = new SpeedRun(TimeSpan.FromSeconds(soffice is null ? 100 : 75));
        var started = new List<Process>();
        try
        {
            started.Add(Process.Start(new ProcessStartInfo(fixture))!);
            started.Add(SpeedRun.StartBrowser(browser, place));
            if (await SpeedRun.WindowAsync(a11y, FixtureSpec.WindowTitle) is not { } small) return "the fixture did not appear";
            var differs = await AppAsync(run, a11y, input, "The fixture", small, Key.Tab);
            if (await SpeedRun.WindowAsync(a11y, "Speed orders") is { } page) differs = await AppAsync(run, a11y, input, "150 rows in a browser", page, Key.Down) ?? differs;
            if (soffice is null) return differs;

            // Last, and stopped after its time whatever it does: a bulk read can keep a spreadsheet busy for as long as it runs.
            var sheet = Path.Combine(place, "speed.csv");
            await File.WriteAllLinesAsync(sheet, Enumerable.Range(1, 60).Select(r => string.Join(',', "ABCDE".Select(c => $"{c}{r}"))));
            started.Add(Process.Start(new ProcessStartInfo(soffice, [$"-env:UserInstallation={new Uri(Path.Combine(place, "office")).AbsoluteUri}", "--norestore", "--nofirststartwizard", "--calc", "--infilter=CSV:44,34,76,1", sheet]))!);
            if (await SpeedRun.WindowAsync(a11y, "speed.csv") is { } calc)
                try { differs = await AppAsync(new SpeedRun(TimeSpan.FromSeconds(30)), a11y, input, "A spreadsheet", calc, Key.Down).WaitAsync(TimeSpan.FromSeconds(40)) ?? differs; }
                catch (TimeoutException) { Console.WriteLine("  (stopped after 40 s)"); }
            return differs;
        }
        finally
        {
            foreach (var process in started) using (process) SpeedRun.Stop(process);
            try { Directory.Delete(place, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<string?> AppAsync(SpeedRun run, IAccessibilityBackend a11y, IInputBackend input, string name, WindowInfo window, Key key)
    {
        await run.AppAsync(name, a11y, input, window, key);
        var differs = await CompareAsync(name, window.Id);
        var hwnd = new HWND((nint)long.Parse(window.Id.Value.Split('|')[^1], NumberStyles.HexNumber, CultureInfo.InvariantCulture)); // as the backend writes it
        var uia = await Task.Run(() =>
        {
            var a = CUIAutomation8.CreateInstance<IUIAutomation2>();
            a.put_ConnectionTimeout(2000);
            a.put_TransactionTimeout(10_000);
            return a;
        });
        var walker = uia.get_ControlViewWalker();
        var elements = new List<IUIAutomationElement>();
        foreach (var ids in new[] { Ids(Many), Ids(Few) })
        {
            var one = Request(uia, ids, TreeScope.TreeScope_Element);
            await run.RowAsync($"walk only, {ids.Length} properties, element by element", () =>
            {
                elements.Clear();
                var calls = 1;
                Descend(uia.ElementFromHandleBuildCache(hwnd, one), e =>
                {
                    elements.Add(e);
                    var children = new List<IUIAutomationElement>();
                    calls++;
                    for (var c = walker.GetFirstChildElementBuildCache(e, one); c is not null; c = walker.GetNextSiblingElementBuildCache(c, one), calls++) children.Add(c);
                    return children;
                });
                return $"{elements.Count} elements, {calls} calls";
            });
            await run.RowAsync($"  {ids.Length} cached properties taken out of each", () =>
            {
                foreach (var e in elements) foreach (var id in ids) e.GetCachedPropertyValue(id).Dispose();
                return $"{elements.Count * ids.Length} values, no call";
            });
            var withChildren = Request(uia, ids, TreeScope.TreeScope_Element | TreeScope.TreeScope_Children);
            await run.RowAsync($"  the same walk, all children of an element at once", () =>
            {
                var n = Descend(uia.ElementFromHandle(hwnd), e => Cached(e.BuildUpdatedCache(withChildren)));
                return $"{n} elements, {n + 1} calls";
            });
        }
        await run.RowAsync("a value asked live of each element", () =>
        {
            foreach (var e in elements) e.GetCurrentPropertyValue(UIA_PROPERTY_ID.UIA_ValueValuePropertyId).Dispose();
            return $"{elements.Count} calls";
        });
        await run.RowAsync("the buttons in one call, many properties", () =>
        {
            var buttons = uia.CreatePropertyCondition(UIA_PROPERTY_ID.UIA_ControlTypePropertyId, ComVariant.Create((int)UIA_CONTROLTYPE_ID.UIA_ButtonControlTypeId));
            return $"{uia.ElementFromHandle(hwnd).FindAllBuildCache(TreeScope.TreeScope_Descendants, buttons, Request(uia, Ids(Many), TreeScope.TreeScope_Element))?.get_Length() ?? 0} buttons, 2 calls";
        });
        // The whole window in one call: last, because it is the one that can hang an app.
        foreach (var ids in new[] { Ids("RuntimeId"), Ids(Few), Ids(Many) })
            await run.RowAsync($"the whole window in one call, {ids.Length} properties", () =>
                $"{Descend(uia.ElementFromHandleBuildCache(hwnd, Request(uia, ids, TreeScope.TreeScope_Subtree)), Cached)} elements, 1 call");
        return differs;
    }

    /// <summary>
    /// A new connection reads a window step by step first and at once after that: both must say the same, element by element.
    /// An app changes by itself too, so only the third difference in a row counts.
    /// </summary>
    private static async Task<string?> CompareAsync(string name, WindowId window)
    {
        var query = new TreeQuery(Properties: new HashSet<Property> { Property.Value });
        string? differs = null;
        for (var i = 0; i < 3; i++)
        {
            await using var a11y = await UiaBackend.ConnectAsync(SpeedRun.Soon);
            var steps = (await a11y.ReadTreeAsync(window, query, SpeedRun.Soon)).Nodes.Select(Line).ToList();
            var tree = await a11y.ReadTreeAsync(window, query, SpeedRun.Soon);
            var once = tree.Nodes.Select(Line).ToList();
            if (a11y.ReadsAtOnce == 0) { Console.WriteLine($"  read at once or step by step: always step by step here ({steps.Count} elements)"); return null; }
            var at = Enumerable.Range(0, Math.Max(steps.Count, once.Count)).Where(n => steps.ElementAtOrDefault(n) != once.ElementAtOrDefault(n)).ToList();
            // Where a search says its matches are, against the tree.
            var places = tree.Nodes.Select(Place).ToHashSet();
            var found = (await a11y.FindAsync(window, new ElementSearch(Roles: new HashSet<Role> { Role.Button }), SpeedRun.Soon)).Matches;
            var misplaced = found.Where(n => !places.Contains(Place(n))).Select(Place).ToList();
            if (at.Count == 0 && misplaced.Count == 0) { Console.WriteLine($"  read at once or step by step: the same {steps.Count} elements, {found.Count} buttons found in their places"); return null; }
            differs = at.Count == 0 ? $"{name}: {misplaced.Count} of {found.Count} buttons found in another place than the tree has them, first {misplaced[0]}" : $"{name}: {at.Count} elements differ, first {at[0]}: step by step {steps.ElementAtOrDefault(at[0]) ?? "nothing"}, at once {once.ElementAtOrDefault(at[0]) ?? "nothing"}";
            Console.WriteLine($"  read at once or step by step: {differs}");
        }
        return differs;
    }

    private static string Place(ObservedNode n) => $"{n.Identity.NativeId} {n.Identity.Fields.GetValueOrDefault("index_path")}";

    private static string Line(ObservedNode n) => string.Join(" | ", n.Identity.Fields.GetValueOrDefault("index_path"), n.Depth, n.Role.Role, n.Role.Variant, n.NativeRole,
        string.Join(',', n.States.Present.Order()), string.Join(',', n.States.Unknown.Order()), n.Name, n.Description, n.Bounds, n.Properties[Property.Value], n.Unwalked);

    private static UIA_PROPERTY_ID[] Ids(string names) => [.. names.Split(' ').Select(n => Enum.Parse<UIA_PROPERTY_ID>($"UIA_{n}PropertyId"))];

    private static IUIAutomationCacheRequest Request(IUIAutomation2 uia, UIA_PROPERTY_ID[] ids, TreeScope scope)
    {
        var request = uia.CreateCacheRequest();
        foreach (var id in ids) request.AddProperty(id);
        request.put_TreeScope(scope);
        return request;
    }

    private static List<IUIAutomationElement> Cached(IUIAutomationElement parent)
    {
        var array = parent.GetCachedChildren();
        var n = array?.get_Length() ?? 0;
        var list = new List<IUIAutomationElement>(n);
        for (var i = 0; i < n; i++) list.Add(array!.GetElement(i));
        return list;
    }

    /// <summary>Goes through a tree, up to <see cref="MostElements"/>, and counts it.</summary>
    private static int Descend(IUIAutomationElement root, Func<IUIAutomationElement, List<IUIAutomationElement>> children)
    {
        var n = 0;
        var open = new Stack<IUIAutomationElement>([root]);
        for (; n < MostElements && open.TryPop(out var e); n++) foreach (var c in children(e)) open.Push(c);
        return n;
    }
}
