namespace HPD.Base;

/// <summary>
/// How much record content a mutation request may work on, whatever its payload was admitted under. Selection and module
/// mutations have the narrower budgets their definitions declare; the schema work is bounded alike for all. A request names what it deletes in a few bytes, and a replacement holds a record twice, so these exceed the
/// largest payload; as they do not follow the host's or a collection's limits, narrowing either strands no record.
/// </summary>
internal static class BaseMutationRecordCapacity
{
    /// <summary>The largest payload any collection may be allowed: L30's host maximum.</summary>
    internal const long MaximumPayloadBytes = 16_777_216;

    /// <summary>The records as they were: four of the largest.</summary>
    internal const long SelectedBytes = 4 * MaximumPayloadBytes;

    /// <summary>The records as they become, once for each operation that changes them.</summary>
    internal const long WrittenBytes = 4 * MaximumPayloadBytes;

    /// <summary>Canonical working copies of both, through capture, plan, facts and journal.</summary>
    internal const long TransientBytes = 16 * MaximumPayloadBytes;

    /// <summary>
    /// The receipt of a subject's retirement: L37's maximum, whatever the host allows other requests. It exceeds two of the
    /// largest record any contract may allow.
    /// </summary>
    internal const int LifecycleReceiptBytes = 16_777_216;

    /// <summary>
    /// The largest record a subject contract's collections may hold: one that the contract's limits leave room to read,
    /// replace and delete. A replacement holds up to sixteen copies' worth of it as retained work.
    /// </summary>
    internal static long RecordBytes(BaseSubjectValidationLimits contract) =>
        Math.Min(contract.MaximumSelectedBytes / 2, contract.MaximumTransientBytes / 16);

    /// <summary>What one request may carry in a collection.</summary>
    internal static long PayloadBytes(CollectionDefinition collection, HPDBaseRuntimeMutationOptions host) =>
        collection.MaximumPayloadBytes is { } declared
            ? Math.Min(declared, host.MaxCollectionPayloadBytes)
            : host.MaxCanonicalPayloadBytes;
}
