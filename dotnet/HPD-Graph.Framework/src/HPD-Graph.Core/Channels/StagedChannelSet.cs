using HPD.Graph.Abstractions.Channels;
using HPD.Graph.Abstractions.Serialization;

namespace HPD.Graph.Core.Channels;

/// <summary>A channel that can copy itself, so that a node's body works on its own copy of the state.</summary>
internal interface IForkableChannel
{
    IGraphChannel Fork();
}

/// <summary>One change a node made to a channel, kept so the change can be applied to the shared state when it settles.</summary>
internal sealed record StagedWrite(
    string Channel,
    Abstractions.Journal.GraphChannelWriteKind Kind,
    object? Value,
    ChannelUpdateSemantics Semantics,
    IGraphChannel? Created = null);

/// <summary>
/// The channels a node's body sees: a copy of the shared channels that the body reads and writes as its own, and a
/// log of the writes, which are applied to the shared channels through their update semantics when the node settles.
/// </summary>
internal sealed class StagedChannelSet : IGraphChannelSet
{
    private readonly object _gate = new();
    private readonly Dictionary<string, StagedChannel> _channels = new(StringComparer.Ordinal);
    private readonly List<StagedWrite> _log = [];

    /// <summary>Copies the shared channels as they are now: later commits to them are not seen.</summary>
    internal StagedChannelSet(IGraphChannelSet parent)
    {
        foreach (var name in parent.ChannelNames)
            _channels[name] = new StagedChannel(this, name, Fork(parent[name]));
    }

    public IGraphChannel this[string name]
    {
        get
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Channel name cannot be null or whitespace.", nameof(name));
            lock (_gate)
            {
                if (!_channels.TryGetValue(name, out var staged))
                    _channels[name] = staged = new StagedChannel(this, name, new LastValueChannel(name));
                return staged;
            }
        }
    }

    public IReadOnlyList<string> ChannelNames
    {
        get
        {
            lock (_gate)
                return _channels.Keys.OrderBy(name => name, StringComparer.Ordinal).ToList();
        }
    }

    public bool Contains(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        lock (_gate)
            return _channels.ContainsKey(name);
    }

    public bool Remove(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        lock (_gate)
        {
            if (!_channels.Remove(name))
                return false;
            _log.Add(new StagedWrite(name, Abstractions.Journal.GraphChannelWriteKind.Remove, null, ChannelUpdateSemantics.LastValue));
            return true;
        }
    }

    public void Clear()
    {
        foreach (var name in ChannelNames)
            Remove(name);
    }

    /// <summary>Adds a channel with semantics of its own, as <see cref="GraphChannelSet.Add"/> does.</summary>
    public void Add(IGraphChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        lock (_gate)
        {
            if (_channels.ContainsKey(channel.Name))
                throw new ArgumentException($"Channel with name '{channel.Name}' already exists.", nameof(channel));
            var fork = channel is IForkableChannel forkable ? forkable.Fork() : channel;
            _channels[channel.Name] = new StagedChannel(this, channel.Name, fork);
            _log.Add(new StagedWrite(
                channel.Name, Abstractions.Journal.GraphChannelWriteKind.Create, null, channel.UpdateSemantics, channel));
        }
    }

    /// <summary>The writes, oldest first, with writes a later one replaces left out.</summary>
    internal IReadOnlyList<StagedWrite> Writes
    {
        get
        {
            lock (_gate)
            {
                var kept = new List<StagedWrite>(_log.Count);
                var replaced = new HashSet<string>(StringComparer.Ordinal);
                for (var index = _log.Count - 1; index >= 0; index--)
                {
                    var write = _log[index];
                    switch (write.Kind)
                    {
                        case Abstractions.Journal.GraphChannelWriteKind.Set or Abstractions.Journal.GraphChannelWriteKind.Clear
                            when write.Semantics is ChannelUpdateSemantics.LastValue or ChannelUpdateSemantics.Ephemeral:
                            if (!replaced.Add(write.Channel))
                                continue;
                            break;
                        case Abstractions.Journal.GraphChannelWriteKind.Remove or Abstractions.Journal.GraphChannelWriteKind.Create:
                            replaced.Remove(write.Channel);
                            break;
                    }

                    kept.Add(write);
                }

                kept.Reverse();
                return kept;
            }
        }
    }

    private void Record(StagedWrite write)
    {
        lock (_gate)
            _log.Add(write);
    }

    private static IGraphChannel Fork(IGraphChannel parent) =>
        parent is IForkableChannel forkable ? forkable.Fork() : new ReadThroughChannel(parent);

    private sealed class StagedChannel(StagedChannelSet set, string name, IGraphChannel inner) : IGraphChannel
    {
        private IGraphChannel Inner { get; } = inner;

        public string Name => name;

        public int Version => Inner.Version;

        public ChannelUpdateSemantics UpdateSemantics => Inner.UpdateSemantics;

        private bool _isolated;

        public T Get<T>()
        {
            Isolate();
            return Inner.Get<T>();
        }

        // Another node's outputs are copied the first time this node reads them, so it cannot change them for others.
        private void Isolate()
        {
            if (_isolated || !name.StartsWith("node_output:", StringComparison.Ordinal))
                return;
            lock (this)
            {
                if (_isolated)
                    return;
                if (Inner.Get<object?>() is Dictionary<string, object> outputs)
                {
                    try
                    {
                        Inner.Set(OutputCloner.DeepClone(outputs));
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or System.Text.Json.JsonException)
                    {
                        // Outputs that cannot be copied are read as they are.
                    }
                }

                _isolated = true;
            }
        }

        public void Set<T>(T value)
        {
            _isolated = true;
            Inner.Set(value);
            set.Record(new StagedWrite(name, Abstractions.Journal.GraphChannelWriteKind.Set, value, Inner.UpdateSemantics));
        }

        public void Update<T>(IEnumerable<T> values)
        {
            var list = values.ToList();
            Inner.Update(list);
            set.Record(new StagedWrite(
                name, Abstractions.Journal.GraphChannelWriteKind.Update, list.Cast<object?>().ToList(), Inner.UpdateSemantics));
        }

        public void Clear()
        {
            Inner.Clear();
            set.Record(new StagedWrite(name, Abstractions.Journal.GraphChannelWriteKind.Clear, null, Inner.UpdateSemantics));
        }
    }

    // A channel of a type this assembly does not know: reads go to the shared channel until the node writes it.
    private sealed class ReadThroughChannel(IGraphChannel parent) : IGraphChannel
    {
        private readonly object _gate = new();
        private bool _written;
        private object? _value;

        public string Name => parent.Name;

        public int Version { get; private set; }

        public ChannelUpdateSemantics UpdateSemantics => parent.UpdateSemantics;

        public T Get<T>()
        {
            lock (_gate)
            {
                if (!_written)
                    return parent.Get<T>();
                return _value is T typed ? typed : default!;
            }
        }

        public void Set<T>(T value)
        {
            lock (_gate)
            {
                _written = true;
                _value = value;
                Version++;
            }
        }

        public void Update<T>(IEnumerable<T> values)
        {
            lock (_gate)
            {
                _written = true;
                _value = values.LastOrDefault();
                Version++;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _written = true;
                _value = null;
                Version++;
            }
        }
    }
}
