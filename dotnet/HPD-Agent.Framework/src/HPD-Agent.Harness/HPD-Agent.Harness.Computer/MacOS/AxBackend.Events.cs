using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

internal sealed partial class AxBackend
{
    /// <summary>
    /// Listens for AX notifications (generated table: <see cref="EventInfo.Sources"/>) on the application
    /// element of the window's process, or of every process with an on-screen window. AXObserver delivers
    /// through a CFRunLoop, so each subscription runs one on its own thread. A notification publishes only "re-read".
    /// </summary>
    public async ValueTask<IChangeSubscription> SubscribeAsync(WindowId? window, IReadOnlySet<EventKind> kinds, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        List<int> pids;
        if (window is { } w)
        {
            if (!TryDecodeWindow(w, out var p, out _, out _)) throw new ArgumentException("Not an AX window id.", nameof(window));
            pids = [p];
        }
        else pids = (await AxCall.Run(() => Evidence<List<int>>.Known(WindowOwners()), deadline, cancellationToken).ConfigureAwait(false)).ValueOr([])!;

        var byNotification = new Dictionary<string, List<EventKind>>(StringComparer.Ordinal);
        foreach (var kind in kinds)
            foreach (var source in EventInfo.Sources(AccessibilityPlatform.Ax, kind).Where(s => s.Mechanism == EventMechanism.AxNotification))
                foreach (var name in source.Names)
                    (byNotification.TryGetValue(name, out var list) ? list : byNotification[name] = []).Add(kind);

        var loop = new ObserverLoop(new ChangeFeed(), byNotification, pids);
        await loop.StartAsync(deadline).ConfigureAwait(false);
        return loop;
    }

    /// <summary>One CFRunLoop thread holding an AXObserver per process.</summary>
    private sealed class ObserverLoop(ChangeFeed feed, Dictionary<string, List<EventKind>> byNotification, List<int> pids) : IChangeSubscription
    {
        private readonly Dictionary<string, List<EventKind>> _byNotification = byNotification;
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<(nint Observer, CFRef App, List<string> Notifications)> _observers = [];
        private System.Threading.Thread? _thread;
        private nint _runLoop;
        private GCHandle _self;

        public ChangeFeed Feed { get; } = feed;

        public IReadOnlySet<EventKind> Listening => _listening;

        private readonly HashSet<EventKind> _listening = [];

        public async Task StartAsync(Deadline deadline)
        {
            _self = GCHandle.Alloc(this);
            _thread = new System.Threading.Thread(Run) { IsBackground = true, Name = "hpd-ax-observer" };
            _thread.Start();
            await _ready.Task.WaitAsync(deadline.Remaining).ConfigureAwait(false);
        }

        private unsafe void Run()
        {
            try
            {
                _runLoop = CF.CFRunLoopGetCurrent();
                var refcon = GCHandle.ToIntPtr(_self);
                foreach (var pid in pids)
                {
                    nint observer;
                    if (AX.AXObserverCreateWithInfoCallback(pid, &OnNotification, &observer) != AXError.Success) continue;
                    var app = App(pid);
                    var added = new List<string>();
                    foreach (var (name, forKinds) in _byNotification)
                    {
                        var e = AX.AXObserverAddNotification(observer, app.Ptr, CF.Str(name), refcon);
                        if (e is AXError.Success or AXError.NotificationAlreadyRegistered) { added.Add(name); lock (_listening) _listening.UnionWith(forKinds); }
                    }
                    CF.CFRunLoopAddSource(_runLoop, AX.AXObserverGetRunLoopSource(observer), CF.RunLoopDefaultMode);
                    _observers.Add((observer, app, added));
                }
                _ready.TrySetResult();
                if (_observers.Count > 0) CF.CFRunLoopRun(); // returns when stopped
            }
            catch (Exception e)
            {
                _ready.TrySetException(e);
            }
        }

        [UnmanagedCallersOnly]
        private static unsafe void OnNotification(nint observer, nint element, nint notification, nint info, nint refcon)
        {
            try
            {
                if (GCHandle.FromIntPtr(refcon).Target is not ObserverLoop loop) return;
                var name = CF.ToStr(notification);
                if (name is null || !loop._byNotification.TryGetValue(name, out var kinds)) return;
                var now = DateTimeOffset.UtcNow;
                int pid;
                int? process = AX.AXUIElementGetPid(element, &pid) == AXError.Success ? pid : null;
                var said = name == "AXAnnouncementRequested" && info != 0 ? CF.ToStr(CF.CFDictionaryGetValue(info, CF.Str("AXAnnouncementKey"))) : null;
                foreach (var k in kinds) loop.Feed.Publish(new ChangeSignal(k, process, name, now) { Text = said });
            }
            catch (Exception)
            {
                // Never let an exception cross into the AX callback.
            }
        }

        public ValueTask DisposeAsync()
        {
            if (_runLoop != 0) CF.CFRunLoopStop(_runLoop);
            _thread?.Join(TimeSpan.FromSeconds(2));
            foreach (var (observer, app, notifications) in _observers)
            {
                foreach (var n in notifications) AX.AXObserverRemoveNotification(observer, app.Ptr, CF.Str(n));
                CF.CFRelease(observer);
                app.Dispose();
            }
            _observers.Clear();
            if (_self.IsAllocated) _self.Free();
            return ValueTask.CompletedTask;
        }
    }
}
