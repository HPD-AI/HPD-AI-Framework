using System.Text.Json.Serialization;
using HPD.Base;

namespace HPD.Agent.Workflows.HpdBase;

/// <summary>
/// A workflow run: how long its journal is, whose session it belongs to, and who is running it. The entries are in
/// <see cref="HpdBaseWorkflowRunBlock"/>s, so that an append writes only what it adds.
/// </summary>
[BaseCollection(
    "hpd.agent.workflow-runs",
    typeof(HpdWorkflowStoreJsonContext),
    Name = "HPD Agent workflow runs")]
public sealed partial record HpdBaseWorkflowRun
{
    [BaseField(
        "workflow-run-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string RunId { get; init; }

    /// <summary>The session id the run belongs to; empty until the run is journaled.</summary>
    [BaseField("workflow-run-owner-key")]
    public required string OwnerKey { get; init; }

    /// <summary>The number of journal entries.</summary>
    [BaseField("workflow-run-journal-length")]
    public required long Length { get; init; }

    /// <summary>The journal holds the execution's end.</summary>
    [BaseField("workflow-run-ended")]
    public required bool Ended { get; init; }

    /// <summary>
    /// The journal's own token, which its blocks' IDs have too: a run started under the ID of a deleted one shares nothing
    /// with it.
    /// </summary>
    [BaseField("workflow-run-incarnation")]
    public required string Incarnation { get; init; }

    /// <summary>
    /// The journal is being deleted: nothing is read from or added to it any more, and its blocks may be partly gone.
    /// Deleting the run again, or starting it anew, finishes the deletion.
    /// </summary>
    [BaseField("workflow-run-deleting")]
    public required bool Deleting { get; init; }

    [BaseField("workflow-run-claimed-by")]
    public required string ClaimedBy { get; init; }

    [BaseField("workflow-run-claim-token")]
    public required string ClaimToken { get; init; }

    [BaseField("workflow-run-claimed-until")]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset ClaimedUntil { get; init; }
}

/// <summary>The entries of one append to a run's journal. Its ID names the run and the first entry.</summary>
[BaseCollection(
    "hpd.agent.workflow-run-blocks",
    typeof(HpdWorkflowStoreJsonContext),
    Name = "HPD Agent workflow run journal blocks",
    MaximumPayloadBytes = 16_777_216)]
public sealed partial record HpdBaseWorkflowRunBlock
{
    [BaseField(
        "workflow-run-block-run-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string RunId { get; init; }

    [BaseField("workflow-run-block-first-sequence")]
    public required long FirstSequence { get; init; }

    /// <summary>The sequence number after the last entry, which is where the next block starts.</summary>
    [BaseField("workflow-run-block-next-sequence")]
    public required long NextSequence { get; init; }

    /// <summary>The entries, as a JSON array.</summary>
    [BaseField("workflow-run-block-entries")]
    public required string Entries { get; init; }
}
