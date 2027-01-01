namespace HPD.ML.Abstractions;

/// <summary>
/// Data that can be read in batches. To write a source, derive from HPD.ML.Core's ScanNode (rows in blocks that can be
/// read in any order) or StreamNode (rows one after another), which do ordering, parts and positions for you.
/// </summary>
public interface IDataHandle
{
    DataSchema Schema { get; }
    /// <summary>The number of rows, or null if only a pass can tell.</summary>
    long? RowCount { get; }
    IBatchReader Read(ReadOptions options);
}

/// <summary>One pass over data. Not for several threads at once; each takes a reader of its own.</summary>
public interface IBatchReader : IAsyncDisposable
{
    /// <summary>The next batch, which the caller disposes, or null at the end.</summary>
    ValueTask<ColumnBatch?> NextAsync(CancellationToken ct = default);

    /// <summary>Where the pass is. A reader started there gives the batches that this one would give next.</summary>
    ReadPosition Position { get; }
}

/// <summary>What to read, in what order and in what portions.</summary>
public sealed record ReadOptions
{
    /// <summary>The columns of the batches, in this order; null for all.</summary>
    public IReadOnlyList<string>? Columns { get; init; }
    /// <summary>Only rows for which all of these are true, applied in order.</summary>
    public IReadOnlyList<Expr<bool>> Filters { get; init; } = [];
    /// <summary>The most rows, counted over all parts.</summary>
    public long? Limit { get; init; }
    /// <summary>The most rows of a batch.</summary>
    public int BatchRows { get; init; } = 4096;
    /// <summary>The most bytes of a batch, unless one row alone has more.</summary>
    public long BatchBytes { get; init; } = 64 << 20;
    public Order Order { get; init; } = Order.Stored;
    public Part Part { get; init; } = Part.All;
    /// <summary>Where to go on, from an earlier reader's <see cref="IBatchReader.Position"/>.</summary>
    public ReadPosition? From { get; init; }
    /// <summary>How many blocks may be read at once; by default one per processor. It never changes what is read.</summary>
    public int? Threads { get; init; }
    public BatchPool? Pool { get; init; }
}

public enum OrderKind { Stored, Shuffled, FullShuffle }

/// <summary>The order of rows: a function of the data, the seed, the epoch and the window, and of nothing else.</summary>
public sealed record Order
{
    private Order(OrderKind kind, int seed, int epoch, int? window) => (Kind, Seed, Epoch, Window) = (kind, seed, epoch, window);

    public OrderKind Kind { get; }
    public int Seed { get; }
    public int Epoch { get; }
    /// <summary>The number of rows that are mixed among each other, or null for what suits the source.</summary>
    public int? Window { get; }

    public static Order Stored { get; } = new(OrderKind.Stored, 0, 0, null);

    /// <summary>
    /// The source's blocks in random order, and the rows of each window of that in random order. A table's window is
    /// one block unless one is given.
    /// </summary>
    public static Order Shuffled(int seed, int epoch = 0, int? window = null)
    {
        if (window is { } rows)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows, nameof(window));
        return new(OrderKind.Shuffled, seed, epoch, window);
    }

    /// <summary>Every row anywhere. All rows must fit the memory budget together.</summary>
    public static Order FullShuffle(int seed, int epoch = 0) => new(OrderKind.FullShuffle, seed, epoch, null);
}

public enum PartEnd
{
    /// <summary>Leave out the rows that do not go evenly into the parts.</summary>
    Drop,
    /// <summary>Repeat some of the last rows, so that the parts are equal and no row is left out.</summary>
    Pad
}

/// <summary>
/// One of several equal shares of a pass, such as one device's. The parts take batches of the global order in turn, and
/// all get the same number of batches. A position is global, so a pass may go on with another number of parts.
/// </summary>
public readonly record struct Part
{
    private readonly int _count;

    private Part(int index, int count, PartEnd end) => (Index, _count, End) = (index, count, end);

    public int Index { get; }
    public int Count => Math.Max(_count, 1);
    public PartEnd End { get; }

    public static Part All => default;

    public static Part Of(int index, int count, PartEnd end)
        => index >= 0 && index < count ? new(index, count, end)
            : throw new ArgumentOutOfRangeException(nameof(index), index, $"A part's number is from 0 to one less than the {count} parts.");
}

/// <summary>A place in a pass, to save and go on from.</summary>
/// <param name="Data">Stands for the data and the order, so that a position is not used on others.</param>
/// <param name="Version">
/// Stands for the data's content where <paramref name="Data"/> does not tell every change of it, such as files' write
/// times; 0 where there is nothing beside it, null where the source cannot tell.
/// </param>
/// <param name="Row">The place in the order of the source's rows.</param>
/// <param name="Taken">The rows that the pass gave, counted over all parts.</param>
/// <param name="Batches">The batches given, which is the next one's <see cref="ColumnBatch.Sequence"/>.</param>
public readonly record struct ReadPosition(ulong Data, ulong? Version, long Row, long Taken, long Batches)
{
    public override string ToString()
        => FormattableString.Invariant($"{Data:x16}:{Version?.ToString("x16") ?? "-"}:{Row}:{Taken}:{Batches}");

    public static ReadPosition Parse(string text)
    {
        var parts = text.Split(':');
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        const System.Globalization.NumberStyles hex = System.Globalization.NumberStyles.HexNumber;
        ulong version = 0;
        return parts.Length == 5 && ulong.TryParse(parts[0], hex, invariant, out var data)
            && (parts[1] == "-" || ulong.TryParse(parts[1], hex, invariant, out version))
            && long.TryParse(parts[2], invariant, out var row) && long.TryParse(parts[3], invariant, out var taken)
            && long.TryParse(parts[4], invariant, out var batches)
            ? new(data, parts[1] == "-" ? null : version, row, taken, batches)
            : throw new FormatException($"'{text}' is not a saved position. Give what ReadPosition.ToString() wrote.");
    }
}

/// <summary>What a source does with a filter condition.</summary>
public enum FilterUse
{
    /// <summary>Nothing; it is applied after reading.</summary>
    Ignored,
    /// <summary>Leaves out rows that surely do not match; it is applied again after reading.</summary>
    Skips,
    /// <summary>Gives the matching rows only.</summary>
    Exact
}
