using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices.Marshalling;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;

namespace HPD.Agent.ToolHarness.Computer.Windows;

// A window in one request, about five times as fast as step by step. Such a request has no limit: the app answers until it is
// done, busy all the while, also when nobody waits for the answer any more. So a window is first read step by step, within the
// limits, and is asked for at once only after such a read ended by itself and met nothing that may hold more than it lists.
internal sealed partial class UiaBackend
{
    /// <summary>
    /// What the last whole read of a window found, never what it holds: it only decides how to ask next time. A window that has
    /// grown much since is given up after the calls' own limit and not asked for at once again.
    /// </summary>
    private readonly ConcurrentDictionary<WindowId, (int Nodes, int Depth)> _extents = new();
    private static readonly (int, int) TooMuch = (int.MaxValue, int.MaxValue);

    private readonly IUIAutomationCacheRequest _withChildren, _below, _idsBelow, _values;
    private readonly IUIAutomationCondition _hasOpenValue;

    /// <summary>How many times a window, or a part of one, was read in one request.</summary>
    public int ReadsAtOnce { get; private set; }

    private bool FitsAtOnce(WindowId window, int maxNodes, int maxDepth) => _extents.TryGetValue(window, out var last) && last != TooMuch && last.Nodes <= maxNodes && last.Depth <= maxDepth;

    /// <summary>The element with everything below it in its cache; null when it is to be read step by step.</summary>
    private async Task<IUIAutomationElement?> AtOnceAsync(WindowId window, IUIAutomationElement root, TreeQuery query, Deadline deadline, CancellationToken ct)
    {
        if (!FitsAtOnce(window, query.MaxNodes, query.MaxDepth)) return null;
        var read = await UiaCall.Run(() => root.BuildUpdatedCache(_below), deadline, ct).ConfigureAwait(false);
        if (read.IsKnown) ReadsAtOnce++;
        else if (read.IsUnknown) _extents[window] = TooMuch;
        return read.Value;
    }

    /// <summary>
    /// The values below an element, by runtime id, in one request. The app picks the elements: only those with a value that say
    /// they are no password field, so a secret is never asked for. An id that two elements share is left out.
    /// </summary>
    private Dictionary<string, Evidence<string>> ValuesBelow(IUIAutomationElement root)
    {
        var values = new Dictionary<string, Evidence<string>>(StringComparer.Ordinal);
        var shared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in Items(root.FindAllBuildCache(TreeScope.TreeScope_Subtree, _hasOpenValue, _values)))
            if (UiaNodeFacts.CachedRuntimeId(e) is { IsKnown: true, Value: { } id } && !values.TryAdd(id, UiaNodeFacts.CachedValue(e))) shared.Add(id);
        foreach (var id in shared) values.Remove(id);
        return values;
    }

    /// <summary>
    /// The children an element has in its cache, or asks for: all at once where that ends by itself, one after another where a
    /// table or list may have any number of them.
    /// </summary>
    private async Task<Evidence<List<IUIAutomationElement>>> ChildrenAsync(IUIAutomationElement el, bool cached, bool atOnce, int max, Deadline deadline, CancellationToken ct)
    {
        if (cached) return UiaCall.Now(() => Items(el.GetCachedChildren(), max));
        if (atOnce && await UiaCall.Run(() => Items(el.BuildUpdatedCache(_withChildren).GetCachedChildren(), max), deadline, ct).ConfigureAwait(false) is { IsUnknown: false } all) return all;
        return await UiaCall.Run(() => Children(el, max), deadline, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether an element may hold more than it lists: a table that lists nothing, and whatever a toolkit shows through an older
    /// interface that counts every cell of a sheet as a child (VCL).
    /// </summary>
    private static bool MayHoldMore(Role role, UiaNodeFacts f, int children) =>
        f.Is("FrameworkId", "VCL") || (children == 0 && role is (Role.Table or Role.Grid));

    /// <summary>
    /// The index path of everything in a window by runtime id, in one request; empty where a window is read step by step.
    /// An id met twice names no place.
    /// </summary>
    private async Task<Dictionary<string, string?>> PlacesAsync(WindowId window, nint hwnd, Deadline deadline, CancellationToken ct)
    {
        var places = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (!FitsAtOnce(window, int.MaxValue, int.MaxValue)) return places;
        var root = await UiaCall.Run(() => _automation.ElementFromHandleBuildCache(new HWND(hwnd), _idsBelow), deadline, ct).ConfigureAwait(false);
        if (root.IsUnknown) _extents[window] = TooMuch;
        if (!root.IsKnown) return places;
        var open = new Stack<(IUIAutomationElement El, string Path)>([(root.Value!, "0")]);
        while (open.TryPop(out var at))
        {
            if (UiaNodeFacts.CachedRuntimeId(at.El) is { IsKnown: true, Value: { } id } && !places.TryAdd(id, at.Path)) places[id] = null;
            var children = UiaCall.Now(() => Items(at.El.GetCachedChildren())).Value ?? [];
            for (var i = 0; i < children.Count; i++) open.Push((children[i], $"{at.Path}.{i.ToString(CultureInfo.InvariantCulture)}"));
        }
        return places;
    }
}
