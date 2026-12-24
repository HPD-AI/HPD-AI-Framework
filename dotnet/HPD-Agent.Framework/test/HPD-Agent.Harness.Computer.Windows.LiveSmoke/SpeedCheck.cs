using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Accessibility;

/// <summary>
/// What the UI Automation calls cost: the backend's own reads beside the same walk made here call by call, with fewer
/// properties and in bulk. Nothing here fails for what it finds.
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
            await AppAsync(run, a11y, input, "The fixture", small, Key.Tab);
            if (await SpeedRun.WindowAsync(a11y, "Speed orders") is { } page) await AppAsync(run, a11y, input, "150 rows in a browser", page, Key.Down);
            if (soffice is null) return null;

            // Last, and stopped after its time whatever it does: a bulk read can keep a spreadsheet busy for as long as it runs.
            var sheet = Path.Combine(place, "speed.csv");
            await File.WriteAllLinesAsync(sheet, Enumerable.Range(1, 60).Select(r => string.Join(',', "ABCDE".Select(c => $"{c}{r}"))));
            started.Add(Process.Start(new ProcessStartInfo(soffice, [$"-env:UserInstallation={new Uri(Path.Combine(place, "office")).AbsoluteUri}", "--norestore", "--nofirststartwizard", "--calc", "--infilter=CSV:44,34,76,1", sheet]))!);
            if (await SpeedRun.WindowAsync(a11y, "speed.csv") is { } calc)
                try { await AppAsync(new SpeedRun(TimeSpan.FromSeconds(30)), a11y, input, "A spreadsheet", calc, Key.Down).WaitAsync(TimeSpan.FromSeconds(40)); }
                catch (TimeoutException) { Console.WriteLine("  (stopped after 40 s)"); }
            return null;
        }
        finally
        {
            foreach (var process in started) using (process) SpeedRun.Stop(process);
            try { Directory.Delete(place, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task AppAsync(SpeedRun run, IAccessibilityBackend a11y, IInputBackend input, string name, WindowInfo window, Key key)
    {
        await run.AppAsync(name, a11y, input, window, key);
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
    }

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
