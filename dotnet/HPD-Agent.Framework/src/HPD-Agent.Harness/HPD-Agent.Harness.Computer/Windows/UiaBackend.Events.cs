using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Accessibility;

namespace HPD.Agent.ToolHarness.Computer.Windows;

internal sealed partial class UiaBackend
{
    /// <summary>
    /// Listens for UIA events (generated table: <see cref="EventInfo.Sources"/>) on one window's subtree,
    /// or on the desktop's top-level windows. Focus is global and filtered by the window's process.
    /// WinEvent-only kinds (window_activated, app_activated) need a Win32 hook with a message loop and
    /// are not listened to yet: they are missing from <see cref="IChangeSubscription.Listening"/>.
    /// </summary>
    public async ValueTask<IChangeSubscription> SubscribeAsync(WindowId? window, IReadOnlySet<EventKind> kinds, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        int? pid = null;
        nint hwnd = 0;
        if (window is { } w)
        {
            if (!TryDecodeWindow(w, out var p, out _, out hwnd)) throw new ArgumentException("Not a UIA window id.", nameof(window));
            pid = p;
        }

        var plan = new SinkPlan();
        foreach (var kind in kinds)
            foreach (var source in EventInfo.Sources(AccessibilityPlatform.Uia, kind))
                foreach (var name in source.Names)
                    plan.Add(kind, source.Mechanism, name);

        var feed = new ChangeFeed();
        var sink = new UiaEventSink(feed, pid, plan);
        var registered = await UiaCall.Run(() => Register(sink, plan, hwnd), deadline, cancellationToken).ConfigureAwait(false);
        if (!registered.IsKnown) throw new InvalidOperationException($"UIA event registration failed ({registered}).");
        return new UiaSubscription(this, sink, registered.Value!);
    }

    private sealed record Registration(IUIAutomationElement Element, List<UIA_EVENT_ID> Events, bool Property, bool Structure, bool Focus, bool Notification, HashSet<EventKind> Listening);

    private unsafe Registration Register(UiaEventSink sink, SinkPlan plan, nint hwnd)
    {
        var element = hwnd != 0 ? _automation.ElementFromHandle(new HWND(hwnd)) : _automation.GetRootElement();
        // A window: its whole subtree. The desktop: its top-level windows only (a subtree would be every element on screen).
        var scope = hwnd != 0 ? TreeScope.TreeScope_Subtree : TreeScope.TreeScope_Element | TreeScope.TreeScope_Children;
        var listening = new HashSet<EventKind>();
        var events = new List<UIA_EVENT_ID>();
        var notification = false;
        foreach (var (id, forKinds) in plan.Automation)
            try
            {
                // Any element may announce, and few do: these are heard from the whole subtree.
                var from = forKinds.Contains(EventKind.Announcement) ? TreeScope.TreeScope_Subtree : scope;
                // A notification carries its text, and comes through an interface of its own.
                if (id == UIA_EVENT_ID.UIA_NotificationEventId) { ((IUIAutomation5)_automation).AddNotificationEventHandler(element, from, null!, sink); notification = true; }
                else { _automation.AddAutomationEventHandler(id, element, from, null!, sink); events.Add(id); }
                listening.UnionWith(forKinds);
            }
            catch (Exception) { /* not supported on this Windows version: not listening */ }

        var property = false;
        if (plan.PropertyIds.Count > 0)
        {
            var ids = plan.PropertyIds.ToArray();
            fixed (UIA_PROPERTY_ID* p = ids)
                _automation.AddPropertyChangedEventHandlerNativeArray(element, scope, null!, sink, p, ids.Length);
            property = true;
            listening.UnionWith(plan.PropertyKinds);
        }
        var structure = false;
        if (plan.StructureKinds.Count > 0)
        {
            _automation.AddStructureChangedEventHandler(element, scope, null!, sink);
            structure = true;
            listening.UnionWith(plan.StructureKinds);
        }
        var focus = false;
        if (plan.FocusKinds.Count > 0)
        {
            var cache = _automation.CreateCacheRequest();
            cache.AddProperty(UIA_PROPERTY_ID.UIA_ProcessIdPropertyId);
            _automation.AddFocusChangedEventHandler(cache, sink);
            focus = true;
            listening.UnionWith(plan.FocusKinds);
        }
        return new Registration(element, events, property, structure, focus, notification, listening);
    }

    private void Unregister(UiaEventSink sink, Registration r)
    {
        foreach (var id in r.Events) Try(() => _automation.RemoveAutomationEventHandler(id, r.Element, sink));
        if (r.Notification) Try(() => ((IUIAutomation5)_automation).RemoveNotificationEventHandler(r.Element, sink));
        if (r.Property) Try(() => _automation.RemovePropertyChangedEventHandler(r.Element, sink));
        if (r.Structure) Try(() => _automation.RemoveStructureChangedEventHandler(r.Element, sink));
        if (r.Focus) Try(() => _automation.RemoveFocusChangedEventHandler(sink));

        static void Try(Action a) { try { a(); } catch (Exception) { /* the provider went away: nothing left to remove */ } }
    }

    /// <summary>Which native events stand for which canonical kinds, resolved to UIA ids.</summary>
    internal sealed class SinkPlan
    {
        public Dictionary<UIA_EVENT_ID, List<EventKind>> Automation { get; } = [];
        public Dictionary<UIA_PROPERTY_ID, List<EventKind>> ByProperty { get; } = [];
        public HashSet<UIA_PROPERTY_ID> PropertyIds { get; } = [];
        public HashSet<EventKind> PropertyKinds { get; } = [];
        public List<EventKind> AnyPropertyKinds { get; } = [];
        public HashSet<EventKind> StructureKinds { get; } = [];
        public HashSet<EventKind> FocusKinds { get; } = [];
        public List<string> Unresolved { get; } = [];

        public void Add(EventKind kind, EventMechanism mechanism, string name)
        {
            switch (mechanism)
            {
                case EventMechanism.UiaFocusChanged:
                    FocusKinds.Add(kind);
                    break;
                case EventMechanism.UiaStructureChanged:
                    StructureKinds.Add(kind);
                    break;
                case EventMechanism.UiaAnyPropertyChanged:
                    // Any property: the properties this backend reads (a change elsewhere does not concern it).
                    AnyPropertyKinds.Add(kind);
                    PropertyKinds.Add(kind);
                    foreach (var (_, id) in UiaProperties.Read) PropertyIds.Add(id);
                    break;
                case EventMechanism.UiaEvent:
                    if (Enum.TryParse<UIA_EVENT_ID>($"UIA_{name}EventId", out var ev)) (Automation.TryGetValue(ev, out var l) ? l : Automation[ev] = []).Add(kind);
                    else Unresolved.Add(name);
                    break;
                case EventMechanism.UiaPropertyChanged:
                    if (Enum.TryParse<UIA_PROPERTY_ID>($"UIA_{name}PropertyId", out var pid))
                    {
                        PropertyIds.Add(pid);
                        PropertyKinds.Add(kind);
                        (ByProperty.TryGetValue(pid, out var pl) ? pl : ByProperty[pid] = []).Add(kind);
                    }
                    else Unresolved.Add(name);
                    break;
                default:
                    break; // WinEvent: not listened to yet
            }
        }
    }

    private sealed class UiaSubscription(UiaBackend owner, UiaEventSink sink, Registration registration) : IChangeSubscription
    {
        public ChangeFeed Feed => sink.Feed;
        public IReadOnlySet<EventKind> Listening { get; } = registration.Listening;

        public async ValueTask DisposeAsync() =>
            await UiaCall.Run(() => { owner.Unregister(sink, registration); return true; }, Deadline.After(TimeSpan.FromSeconds(5)), default).ConfigureAwait(false);
    }
}

/// <summary>
/// The COM object UIA calls back. Source-generated COM ([GeneratedComClass]), so it works under Native AOT.
/// It publishes only "re-read": event payloads (the new value of a property) are never used (spec events.rules).
/// </summary>
[GeneratedComClass]
[SupportedOSPlatform("windows10.0")]
internal sealed partial class UiaEventSink(ChangeFeed feed, int? pid, UiaBackend.SinkPlan plan) :
    IUIAutomationEventHandler, IUIAutomationPropertyChangedEventHandler, IUIAutomationStructureChangedEventHandler, IUIAutomationFocusChangedEventHandler,
    IUIAutomationNotificationEventHandler
{
    public ChangeFeed Feed { get; } = feed;

    private void Publish(IEnumerable<EventKind> kinds, string native, string? said = null, int? from = null)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var k in kinds) Feed.Publish(new ChangeSignal(k, pid ?? from, native, now) { Text = k == EventKind.Announcement ? said : null });
    }

    public void HandleNotificationEvent(IUIAutomationElement sender, NotificationKind notificationKind, NotificationProcessing notificationProcessing, BSTR displayString, BSTR activityId)
    {
        if (plan.Automation.TryGetValue(UIA_EVENT_ID.UIA_NotificationEventId, out var kinds)) Publish(kinds, "Notification", displayString.ToString(), ProcessOf(sender));
    }

    private static int? ProcessOf(IUIAutomationElement sender)
    {
        try { return sender.get_CurrentProcessId(); }
        catch (Exception) { return null; }
    }

    public void HandleAutomationEvent(IUIAutomationElement sender, UIA_EVENT_ID eventId)
    {
        if (!plan.Automation.TryGetValue(eventId, out var kinds)) return;
        if (!kinds.Contains(EventKind.Announcement)) { Publish(kinds, eventId.ToString()); return; }
        // A live region or an alert: what it says is its name now.
        string? said = null;
        try { said = sender.get_CurrentName().ToString(); }
        catch (Exception) { /* gone already */ }
        Publish(kinds, eventId.ToString(), said, ProcessOf(sender));
    }

    public void HandlePropertyChangedEvent(IUIAutomationElement sender, UIA_PROPERTY_ID propertyId, ComVariant newValue)
    {
        var kinds = plan.ByProperty.TryGetValue(propertyId, out var specific) ? specific.Concat(plan.AnyPropertyKinds) : plan.AnyPropertyKinds;
        Publish(kinds.Distinct(), propertyId.ToString());
    }

    public unsafe void HandleStructureChangedEvent(IUIAutomationElement sender, StructureChangeType changeType, SAFEARRAY* runtimeId) =>
        Publish(plan.StructureKinds, "StructureChanged");

    public void HandleFocusChangedEvent(IUIAutomationElement sender)
    {
        // Focus is global: keep only focus inside the subscribed window's process.
        if (pid is { } want)
        {
            try { if (sender.get_CachedProcessId() != want) return; }
            catch (Exception) { return; }
        }
        Publish(plan.FocusKinds, "AutomationFocusChanged");
    }
}
