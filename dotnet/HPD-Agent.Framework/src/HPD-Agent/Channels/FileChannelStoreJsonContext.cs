using System.Text.Json.Serialization;

namespace HPD.Agent.Channels;

/// <summary>One stored key: its scope and, once saved, its checkpoint.</summary>
internal sealed record FileChannelStoreKeyRecord(
    string Kind,
    string Value,
    FileChannelStoreScopeRecord Scope,
    FileChannelStoreCheckpointRecord? Checkpoint);

/// <summary>A scope: a session, or a thread of a session when <see cref="ThreadId"/> is set.</summary>
internal sealed record FileChannelStoreScopeRecord(string SessionId, string? ThreadId);

/// <summary>A checkpoint, with the cursor as its token.</summary>
internal sealed record FileChannelStoreCheckpointRecord(string Cursor, string? AdapterState);

/// <summary>One alias and the key it finds.</summary>
internal sealed record FileChannelStoreAliasRecord(string Kind, string Value, string KeyKind, string KeyValue);

/// <summary>The key that holds one scope.</summary>
internal sealed record FileChannelStoreHolderRecord(string Kind, string Value, FileChannelStoreScopeRecord Scope);

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FileChannelStoreKeyRecord))]
[JsonSerializable(typeof(FileChannelStoreAliasRecord))]
[JsonSerializable(typeof(FileChannelStoreHolderRecord))]
internal sealed partial class FileChannelStoreJsonContext : JsonSerializerContext;
