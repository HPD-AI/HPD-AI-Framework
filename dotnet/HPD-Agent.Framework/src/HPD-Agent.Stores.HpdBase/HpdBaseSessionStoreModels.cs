// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Text.Json.Serialization;
using HPD.Base;

namespace HPD.Agent.Stores.HpdBase;

[BaseCollection(
    "hpd.agent.sessions",
    typeof(HpdAgentStoreJsonContext),
    Name = "HPD Agent sessions",
    MaximumPayloadBytes = 16_777_216)]
public sealed partial record HpdBaseSessionRecord
{
    [BaseField(
        "session.session-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string SessionId { get; init; }

    [BaseField("session.payload")]
    public required string Payload { get; init; }

    [BaseField(
        "session.last-activity",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable)]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset LastActivity { get; init; }
}

[BaseCollection(
    "hpd.agent.threads",
    typeof(HpdAgentStoreJsonContext),
    Name = "HPD Agent thread descriptors")]
public sealed partial record HpdBaseThreadRecord
{
    [BaseField(
        "thread.session-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string SessionId { get; init; }

    [BaseField(
        "thread.thread-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 1024)]
    public required string ThreadId { get; init; }

    [BaseField(
        "thread.head",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable)]
    public required long Head { get; init; }

    [BaseField(
        "thread.updated-at",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable)]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset UpdatedAt { get; init; }

    [BaseField("thread.descriptor")]
    public required string DescriptorPayload { get; init; }
}

/// <summary>A message a thread has. Its descriptor counts them, and this tells a new message from one it counted.</summary>
[BaseCollection(
    "hpd.agent.thread-messages",
    typeof(HpdAgentStoreJsonContext),
    Name = "HPD Agent thread messages")]
public sealed partial record HpdBaseThreadMessage
{
    [BaseField(
        "thread-message.session-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string SessionId { get; init; }

    [BaseField(
        "thread-message.thread-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 1024)]
    public required string ThreadId { get; init; }

    [BaseField(
        "thread-message.message-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1)]
    public required string MessageId { get; init; }
}

[BaseCollection(
    "hpd.agent.thread-event-blocks",
    typeof(HpdAgentStoreJsonContext),
    Name = "HPD Agent thread event blocks",
    MaximumPayloadBytes = 16_777_216)]
public sealed partial record HpdBaseThreadEventBlock
{
    [BaseField(
        "event.session-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string SessionId { get; init; }

    [BaseField(
        "event.thread-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 1024)]
    public required string ThreadId { get; init; }

    [BaseField(
        "event.first-sequence",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable)]
    public required long FirstSequence { get; init; }

    [BaseField(
        "event.last-sequence",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable)]
    public required long LastSequence { get; init; }

    [BaseField(
        "event.created-at",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable)]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset CreatedAt { get; init; }

    [BaseField("event.payload")]
    public required string Payload { get; init; }
}

[BaseCollection(
    "hpd.agent.thread-event-identities",
    typeof(HpdAgentStoreJsonContext),
    Name = "HPD Agent thread event identities")]
public sealed partial record HpdBaseThreadEventIdentity
{
    [BaseField(
        "event-identity.session-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string SessionId { get; init; }

    [BaseField(
        "event-identity.thread-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 1024)]
    public required string ThreadId { get; init; }

    [BaseField(
        "event-identity.event-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 1024)]
    public required string EventId { get; init; }

    [BaseField(
        "event-identity.sequence",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable)]
    public required long Sequence { get; init; }
}

/// <summary>One execution's start: which agent ran on which thread, and when.</summary>
[BaseCollection(
    "hpd.agent.thread-execution-starts",
    typeof(HpdAgentStoreJsonContext),
    Name = "HPD Agent thread execution starts")]
public sealed partial record HpdBaseThreadExecutionStart
{
    [BaseField(
        "execution-start.agent-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string AgentId { get; init; }

    [BaseField(
        "execution-start.session-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string SessionId { get; init; }

    [BaseField(
        "execution-start.thread-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 1024)]
    public required string ThreadId { get; init; }

    [BaseField(
        "execution-start.execution-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 1024)]
    public required string ThreadExecutionId { get; init; }

    [BaseField(
        "execution-start.started-at",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable)]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset StartedAt { get; init; }
}

/// <summary>A key one session received, such as a <c>ClientInputId</c>, kept to recognize a repeat.</summary>
[BaseCollection(
    "hpd.agent.input-receipts",
    typeof(HpdAgentStoreJsonContext),
    Name = "HPD Agent input receipts")]
public sealed partial record HpdBaseInputReceipt
{
    [BaseField(
        "input-receipt.session-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string SessionId { get; init; }

    [BaseField(
        "input-receipt.key",
        Operators = BaseFieldOperator.Equal,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 1024)]
    public required string Key { get; init; }

    [BaseField(
        "input-receipt.received-at",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable)]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset ReceivedAt { get; init; }

    [BaseField(
        "input-receipt.result",
        Operators = BaseFieldOperator.None,
        Presence = BaseFieldPresence.Optional,
        Nullability = BaseFieldNullability.NonNullable,
        MaximumUtf8Bytes = 1024)]
    public string? Result { get; init; }
}

[BaseCollection(
    "hpd.agent.thread-deltas",
    typeof(HpdAgentStoreJsonContext),
    Name = "HPD Agent staged thread deltas")]
public sealed partial record HpdBaseThreadDelta
{
    [BaseField(
        "delta.session-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string SessionId { get; init; }

    [BaseField(
        "delta.thread-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 1024)]
    public required string ThreadId { get; init; }

    [BaseField(
        "delta.message-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 1024)]
    public required string MessageId { get; init; }

    [BaseField(
        "delta.kind",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 32)]
    public required string Kind { get; init; }

    [BaseField(
        "delta.ordinal",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable)]
    public required long Ordinal { get; init; }

    [BaseField(
        "delta.created-at",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable)]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset CreatedAt { get; init; }

    [BaseField("delta.payload")]
    public required string Payload { get; init; }
}
