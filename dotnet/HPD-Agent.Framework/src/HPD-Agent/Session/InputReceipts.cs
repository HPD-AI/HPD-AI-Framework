namespace HPD.Agent;

/// <summary>A key a session received, kept so a repeat of it is recognized.</summary>
/// <param name="Key">The key, such as an input's <c>ClientInputId</c>.</param>
/// <param name="ReceivedAt">When the key was first received.</param>
/// <param name="Result">What the first input came to, such as a cancel's disposition, so a repeat can answer the same.</param>
public sealed record InputReceipt(string Key, DateTimeOffset ReceivedAt, string? Result = null);

/// <summary>How long a session remembers the keys of the inputs it received.</summary>
/// <param name="Window">Receipts older than this are forgotten.</param>
/// <param name="MaxPerSession">The most receipts one session keeps; the oldest go first.</param>
public sealed record InputReceiptRetention(TimeSpan Window, int MaxPerSession)
{
    /// <summary>Seven days, and at most 10,000 receipts per session.</summary>
    public static InputReceiptRetention Default { get; } = new(TimeSpan.FromDays(7), 10_000);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Window, TimeSpan.Zero, nameof(Window));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxPerSession, nameof(MaxPerSession));
    }
}

/// <summary>The outcome of recording an input receipt.</summary>
/// <param name="Recorded">True when the key was new; false when the session already held it.</param>
/// <param name="Receipt">The recorded receipt, or the one recorded first.</param>
public readonly record struct InputReceiptRecording(bool Recorded, InputReceipt Receipt);

/// <summary>One session's receipts, oldest first, pruned on each record. Callers serialize access.</summary>
internal sealed class InputReceiptLog
{
    private readonly Dictionary<string, LinkedListNode<InputReceipt>> _byKey = new(StringComparer.Ordinal);
    private readonly LinkedList<InputReceipt> _order = new();

    internal InputReceiptLog(IEnumerable<InputReceipt>? receipts = null)
    {
        foreach (var receipt in (receipts ?? []).OrderBy(static receipt => receipt.ReceivedAt))
            if (!_byKey.ContainsKey(receipt.Key))
                _byKey[receipt.Key] = _order.AddLast(receipt);
    }

    internal IReadOnlyCollection<InputReceipt> Receipts => _order;

    internal InputReceiptRecording Record(InputReceipt receipt, InputReceiptRetention retention)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentException.ThrowIfNullOrWhiteSpace(receipt.Key);
        ArgumentNullException.ThrowIfNull(retention);
        retention.Validate();

        var cutoff = receipt.ReceivedAt - retention.Window;
        while (_order.First is { } oldest && oldest.Value.ReceivedAt < cutoff)
            Remove(oldest);
        if (_byKey.TryGetValue(receipt.Key, out var first))
            return new InputReceiptRecording(false, first.Value);

        _byKey[receipt.Key] = _order.AddLast(receipt);
        while (_order.Count > retention.MaxPerSession)
            Remove(_order.First!);
        return new InputReceiptRecording(true, receipt);
    }

    private void Remove(LinkedListNode<InputReceipt> node)
    {
        _byKey.Remove(node.Value.Key);
        _order.Remove(node);
    }
}
