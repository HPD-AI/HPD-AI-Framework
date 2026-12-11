using System.Text.Json.Serialization;
using HPD.Base;

namespace HPD.Agent.Workflows.HpdBase;

/// <summary>The journal of a workflow run, whose session it belongs to, and who is running it.</summary>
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

    /// <summary>The journal entries, as a JSON array; empty until the run is journaled.</summary>
    [BaseField("workflow-run-journal")]
    public required string Journal { get; init; }

    [BaseField("workflow-run-journal-length")]
    public required long Length { get; init; }

    /// <summary>The journal holds the execution's end.</summary>
    [BaseField("workflow-run-ended")]
    public required bool Ended { get; init; }

    [BaseField("workflow-run-claimed-by")]
    public required string ClaimedBy { get; init; }

    [BaseField("workflow-run-claim-token")]
    public required string ClaimToken { get; init; }

    [BaseField("workflow-run-claimed-until")]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset ClaimedUntil { get; init; }
}
