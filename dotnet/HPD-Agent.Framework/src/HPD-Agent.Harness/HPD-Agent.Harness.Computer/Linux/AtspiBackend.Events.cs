using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

internal sealed partial class AtspiBackend
{
    private const string RegistryPath = "/org/a11y/atspi/registry";

    /// <summary>
    /// Listens for AT-SPI event signals (generated table: <see cref="EventInfo.Sources"/>). Toolkits emit
    /// an event only while some client has registered for it with the registry, so each event is
    /// registered, and a D-Bus match is added for its signal. A signal publishes only "re-read".
    /// </summary>
    public async ValueTask<IChangeSubscription> SubscribeAsync(WindowId? window, IReadOnlySet<EventKind> kinds, Deadline deadline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        string? appBus = null;
        int? pid = null;
        if (window is { } w)
        {
            if (!TryDecodeWindow(w, out var p, out _, out var bus, out _)) throw new ArgumentException("Not an AT-SPI window id.", nameof(window));
            // A window only the display server knows sends nothing itself: any application's signals are listened to.
            if (bus != DisplayOnly) (appBus, pid) = (bus, p);
        }

        var feed = new ChangeFeed();
        // Which app a signal of the whole desktop is from: asked once for each connection.
        var processes = new System.Collections.Concurrent.ConcurrentDictionary<string, Task<int?>>(StringComparer.Ordinal);
        Task<int?> ProcessOf(string sender) => pid is not null ? Task.FromResult(pid) : processes.GetOrAdd(sender, s => Task.Run(async () =>
        {
            var answer = await AtspiCall.Run(() => _daemon.GetConnectionUnixProcessIDAsync(s), Deadline.After(TimeSpan.FromSeconds(2)), default).ConfigureAwait(false);
            return answer.IsKnown ? (int?)answer.Value : null;
        }));
        var births = new Births();
        var registry = new Registry(_a11y, RegistryBus, RegistryPath);
        var registered = new List<string>();
        var matches = new List<IDisposable>();
        var listening = new HashSet<EventKind>();
        // One native signal can stand for several kinds (Object:StateChanged): publish each requested kind.
        var byNative = new Dictionary<string, List<EventKind>>(StringComparer.Ordinal);
        foreach (var kind in kinds)
            foreach (var source in EventInfo.Sources(AccessibilityPlatform.Atspi, kind).Where(s => s.Mechanism == EventMechanism.AtspiSignal))
                foreach (var native in source.Names)
                {
                    (byNative.TryGetValue(native, out var list) ? list : byNative[native] = []).Add(kind);
                    listening.Add(kind);
                }

        try
        {
            foreach (var (native, forKinds) in byNative)
            {
                if (EventInfo.AtspiSignal(native) is not { } signal) continue; // not an AT-SPI signal the generator knows
                var (iface, member, registration) = signal;                     // generated: interface, member, registration
                var reg = await AtspiCall.Run(async () => { await registry.RegisterEventAsync(registration, [], appBus ?? "").ConfigureAwait(false); return true; }, deadline, cancellationToken).ConfigureAwait(false);
                if (reg.IsKnown) registered.Add(registration);
                var rule = new MatchRule { Type = MessageType.Signal, Interface = iface, Member = member, Sender = appBus };
                var kindsForSignal = forKinds.ToArray();
                var match = await _a11y.AddMatchAsync(rule,
                    member == "Announcement" ? ReadAnnouncement : (Message m, object? _) => births.Is(m) ? ("", null) : (m.SenderAsString ?? "", null),
                    (Notification<(string Sender, string? Text)> n) =>
                    {
                        if (!n.HasValue || n.Value.Sender.Length == 0) return; // completion, a reader error or a birth: not a change
                        var now = DateTimeOffset.UtcNow;
                        var (sender, text) = n.Value;
                        var process = ProcessOf(sender);
                        void Publish()
                        {
                            foreach (var k in kindsForSignal) feed.Publish(new ChangeSignal(k, process.IsCompletedSuccessfully ? process.Result : null, native, now) { Text = text });
                        }
                        // Until the answer is there a change is any app's; what was said waits for it.
                        if (text is null || process.IsCompleted) Publish();
                        else process.ContinueWith(_ => Publish(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    },
                    emitOnCapturedContext: false, ObserverFlags.None).AsTask().WaitAsync(deadline.Remaining, cancellationToken).ConfigureAwait(false);
                matches.Add(match);
            }
        }
        catch
        {
            foreach (var m in matches) m.Dispose();
            throw;
        }
        return new Subscription(feed, listening, matches, registered, registry, appBus);
    }

    /// <summary>
    /// Tells the signals of an accessible object that comes to be. Some toolkits make theirs when a reader first asks for them,
    /// and each then says that it is not defunct and what its properties are: heard as changes, a window's own reading would
    /// seem to change it. What is new on the screen is told by its parent as well.
    /// </summary>
    internal sealed class Births
    {
        private (string Sender, string Path) _last;

        // Signals come one after another, in the order the app sent them.
        public bool Is(Message m)
        {
            if (m.MemberAsString is not { } member || m.SenderAsString is not { } sender || m.PathAsString is not { } path) return false;
            if (member != "StateChanged") return Follows(sender, path, member);
            var body = m.GetBodyReader();
            return Is(sender, path, body.ReadString(), body.ReadInt32());
        }

        internal bool Is(string sender, string path, string state, int on)
        {
            if (state != "defunct" || on != 0) return false;
            _last = (sender, path);
            return true;
        }

        internal bool Follows(string sender, string path, string member) => member == "PropertyChange" && _last == (sender, path);
    }

    /// <summary>An announcement's text is the signal's value (<c>detail, detail1, detail2, value, ...</c>).</summary>
    private static (string Sender, string? Text) ReadAnnouncement(Message message, object? state)
    {
        var reader = message.GetBodyReader();
        reader.ReadString();
        reader.ReadInt32();
        reader.ReadInt32();
        var value = reader.ReadVariantValue();
        return (message.SenderAsString ?? "", value.Type == VariantValueType.String ? value.GetString() : null);
    }

    private sealed class Subscription(ChangeFeed feed, IReadOnlySet<EventKind> listening, List<IDisposable> matches, List<string> registered, Registry registry, string? appBus) : IChangeSubscription
    {
        public ChangeFeed Feed { get; } = feed;
        public IReadOnlySet<EventKind> Listening { get; } = listening;

        public async ValueTask DisposeAsync()
        {
            foreach (var m in matches) m.Dispose();
            var deadline = Deadline.After(TimeSpan.FromSeconds(2));
            foreach (var e in registered)
                await AtspiCall.Run(async () => { await registry.DeregisterEventAsync(e, appBus ?? "").ConfigureAwait(false); return true; }, deadline, default).ConfigureAwait(false);
        }
    }
}
