namespace HPD.Agent.ToolHarness.Computer;

/// <summary>What a native read established.</summary>
internal enum EvidenceKind
{
    /// <summary>The read failed, timed out, cannot be trusted or was never made (the default). Not an answer; never treat it as false.</summary>
    Unknown,

    /// <summary>The provider answered with a value.</summary>
    Known,

    /// <summary>The provider answered that it has no such value (unsupported or empty). An answer.</summary>
    Absent,
}

/// <summary>
/// The result of one native read. Every read in the computer harness returns this
/// instead of a bare value, so "could not tell" never turns into "no".
/// </summary>
internal readonly record struct Evidence<T>
{
    private Evidence(EvidenceKind kind, T? value, string? reason)
    {
        Kind = kind;
        Value = value;
        Reason = reason;
    }

    public EvidenceKind Kind { get; }

    /// <summary>The value when <see cref="Kind"/> is <see cref="EvidenceKind.Known"/>; otherwise default.</summary>
    public T? Value { get; }

    /// <summary>Why the value is absent or unknown, when the backend knows.</summary>
    public string? Reason { get; }

    public bool IsKnown => Kind == EvidenceKind.Known;
    public bool IsAbsent => Kind == EvidenceKind.Absent;
    public bool IsUnknown => Kind == EvidenceKind.Unknown;

    public static Evidence<T> Known(T value) => new(EvidenceKind.Known, value, null);
    public static Evidence<T> Absent(string? reason = null) => new(EvidenceKind.Absent, default, reason);
    public static Evidence<T> Unknown(string? reason = null) => new(EvidenceKind.Unknown, default, reason);

    /// <summary>The known value, or <paramref name="fallback"/>. Use only where a fallback is a decision, not a guess.</summary>
    public T? ValueOr(T? fallback) => IsKnown ? Value : fallback;

    public Evidence<TOut> Map<TOut>(Func<T, TOut> map) => Kind switch
    {
        EvidenceKind.Known => Evidence<TOut>.Known(map(Value!)),
        EvidenceKind.Absent => Evidence<TOut>.Absent(Reason),
        _ => Evidence<TOut>.Unknown(Reason),
    };

    public override string ToString() => Kind switch
    {
        EvidenceKind.Known => $"Known({Value})",
        EvidenceKind.Absent => Reason is null ? "Absent" : $"Absent({Reason})",
        _ => Reason is null ? "Unknown" : $"Unknown({Reason})",
    };
}

/// <summary>Helpers for boolean evidence.</summary>
internal static class Evidence
{
    public static Evidence<bool> True { get; } = Evidence<bool>.Known(true);
    public static Evidence<bool> False { get; } = Evidence<bool>.Known(false);

    /// <summary>Known true only. The only safe way to ask "did it say yes".</summary>
    public static bool IsTrue(this Evidence<bool> e) => e.IsKnown && e.Value;

    /// <summary>Known false, or Absent (the provider answered it has none). Unknown is not false.</summary>
    public static bool IsFalse(this Evidence<bool> e) => (e.IsKnown && !e.Value) || e.IsAbsent;

    /// <summary>
    /// Evidence for a failed native call from the generated <c>NativeErrors</c> table: Absent or Unknown with
    /// the spec's reason, or Unknown(<paramref name="unlisted"/>) for a code the spec does not list.
    /// </summary>
    public static Evidence<T> FromNativeError<T>((EvidenceKind Kind, string Reason)? classified, string unlisted) => classified switch
    {
        { Kind: EvidenceKind.Absent } c => Evidence<T>.Absent(c.Reason),
        { } c => Evidence<T>.Unknown(c.Reason),
        null => Evidence<T>.Unknown(unlisted),
    };

    /// <summary>Negates a known value and keeps Absent/Unknown as they are.</summary>
    public static Evidence<bool> Not(this Evidence<bool> e) => e.IsKnown ? Evidence<bool>.Known(!e.Value) : e;
}
