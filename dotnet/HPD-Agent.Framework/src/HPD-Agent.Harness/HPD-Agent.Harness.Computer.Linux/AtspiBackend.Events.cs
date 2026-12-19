using System.Text;
using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

public sealed partial class AtspiBackend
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
            appBus = bus;
            pid = p;
        }

        var feed = new ChangeFeed();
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
                var (iface, member, registration) = Split(native);
                var reg = await AtspiCall.Run(async () => { await registry.RegisterEventAsync(registration, [], appBus ?? "").ConfigureAwait(false); return true; }, deadline, cancellationToken).ConfigureAwait(false);
                if (reg.IsKnown) registered.Add(registration);
                var rule = new MatchRule { Type = MessageType.Signal, Interface = iface, Member = member, Sender = appBus };
                var kindsForSignal = forKinds.ToArray();
                var match = await _a11y.AddMatchAsync(rule,
                    static (Message m, object? _) => m.SenderAsString ?? "",
                    (Notification<string> n) =>
                    {
                        if (!n.HasValue) return; // completion or a reader error: not a change
                        var now = DateTimeOffset.UtcNow;
                        foreach (var k in kindsForSignal) feed.Publish(new ChangeSignal(k, pid, native, now));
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

    /// <summary><c>Object:StateChanged</c> -> (org.a11y.atspi.Event.Object, StateChanged, object:state-changed).</summary>
    internal static (string Interface, string Member, string Registration) Split(string native)
    {
        var colon = native.IndexOf(':', StringComparison.Ordinal);
        var cls = native[..colon];
        var member = native[(colon + 1)..];
        var kebab = new StringBuilder();
        foreach (var c in member)
        {
            if (char.IsUpper(c) && kebab.Length > 0) kebab.Append('-');
            kebab.Append(char.ToLowerInvariant(c));
        }
        // Focus:Focus is registered as "focus:" (libatspi's name for it).
        var registration = cls == "Focus" ? "focus:" : $"{cls.ToLowerInvariant()}:{kebab}";
        return ($"org.a11y.atspi.Event.{cls}", member, registration);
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
