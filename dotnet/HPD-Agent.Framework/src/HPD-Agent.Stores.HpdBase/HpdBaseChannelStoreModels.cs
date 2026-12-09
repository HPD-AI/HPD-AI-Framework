// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Base;

namespace HPD.Agent.Stores.HpdBase;

/// <summary>
/// One channel key name: a key with its scope and checkpoint, or an alias of a key. Keys and aliases share the
/// record ID space, so a name is one or the other.
/// </summary>
[BaseCollection(
    "hpd.agent.channel-keys",
    typeof(HpdAgentStoreJsonContext),
    Name = "HPD Agent channel keys")]
public sealed partial record HpdBaseChannelKey
{
    /// <summary>The kind of the key or alias.</summary>
    [BaseField(
        "channel-key.kind",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 256)]
    public required string Kind { get; init; }

    /// <summary>The value of the key or alias.</summary>
    [BaseField(
        "channel-key.value",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 1024)]
    public required string Value { get; init; }

    /// <summary>For an alias, the kind of the key it finds.</summary>
    [BaseField(
        "channel-key.alias-of-kind",
        Operators = BaseFieldOperator.Equal,
        Presence = BaseFieldPresence.Optional,
        Nullability = BaseFieldNullability.NonNullable,
        MaximumUtf8Bytes = 256)]
    public string? AliasOfKind { get; init; }

    /// <summary>For an alias, the value of the key it finds.</summary>
    [BaseField(
        "channel-key.alias-of-value",
        Operators = BaseFieldOperator.Equal,
        Presence = BaseFieldPresence.Optional,
        Nullability = BaseFieldNullability.NonNullable,
        MaximumUtf8Bytes = 1024)]
    public string? AliasOfValue { get; init; }

    /// <summary>For a key, the session of its scope.</summary>
    [BaseField(
        "channel-key.session-id",
        Operators = BaseFieldOperator.None,
        Presence = BaseFieldPresence.Optional,
        Nullability = BaseFieldNullability.NonNullable,
        MaximumUtf8Bytes = 512)]
    public string? SessionId { get; init; }

    /// <summary>For a key attached to a thread, the thread of its scope.</summary>
    [BaseField(
        "channel-key.thread-id",
        Operators = BaseFieldOperator.None,
        Presence = BaseFieldPresence.Optional,
        Nullability = BaseFieldNullability.NonNullable,
        MaximumUtf8Bytes = 1024)]
    public string? ThreadId { get; init; }

    /// <summary>The checkpoint's cursor token, once a checkpoint is saved.</summary>
    [BaseField(
        "channel-key.cursor",
        Operators = BaseFieldOperator.None,
        Presence = BaseFieldPresence.Optional,
        Nullability = BaseFieldNullability.NonNullable)]
    public string? Cursor { get; init; }

    /// <summary>The checkpoint's adapter state.</summary>
    [BaseField(
        "channel-key.adapter-state",
        Operators = BaseFieldOperator.None,
        Presence = BaseFieldPresence.Optional,
        Nullability = BaseFieldNullability.NonNullable)]
    public string? AdapterState { get; init; }
}

/// <summary>The key that holds one session or thread. Created with the key, so a scope has at most one holder.</summary>
[BaseCollection(
    "hpd.agent.channel-scopes",
    typeof(HpdAgentStoreJsonContext),
    Name = "HPD Agent channel scopes")]
public sealed partial record HpdBaseChannelScope
{
    /// <summary>The scope's session.</summary>
    [BaseField(
        "channel-scope.session-id",
        Operators = BaseFieldOperator.Equal,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string SessionId { get; init; }

    /// <summary>The scope's thread, for a thread scope.</summary>
    [BaseField(
        "channel-scope.thread-id",
        Operators = BaseFieldOperator.None,
        Presence = BaseFieldPresence.Optional,
        Nullability = BaseFieldNullability.NonNullable,
        MaximumUtf8Bytes = 1024)]
    public string? ThreadId { get; init; }

    /// <summary>The kind of the key that holds the scope.</summary>
    [BaseField(
        "channel-scope.holder-kind",
        Operators = BaseFieldOperator.None,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 256)]
    public required string HolderKind { get; init; }

    /// <summary>The value of the key that holds the scope.</summary>
    [BaseField(
        "channel-scope.holder-value",
        Operators = BaseFieldOperator.None,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 1024)]
    public required string HolderValue { get; init; }
}

/// <summary>
/// One session that channel keys use. Setting a key in the session creates the record or rewrites it at its
/// revision, so two keys set in one session at once cannot both pass the check that a session-scope key and
/// thread-scope keys never share the session.
/// </summary>
[BaseCollection(
    "hpd.agent.channel-sessions",
    typeof(HpdAgentStoreJsonContext),
    Name = "HPD Agent channel sessions")]
public sealed partial record HpdBaseChannelSession
{
    /// <summary>The session.</summary>
    [BaseField(
        "channel-session.session-id",
        Operators = BaseFieldOperator.None,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string SessionId { get; init; }
}
