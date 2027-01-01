namespace HPD.Environment.Contracts;

using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>What an agent may do with a folder.</summary>
public enum FolderAccess
{
    None,
    ReadOnly,
    ReadWrite,
}

/// <summary>Whether an agent may use the internet access its sandbox has.</summary>
[JsonConverter(typeof(AgentInternetAccessJsonConverter))]
public enum AgentInternetAccess
{
    /// <summary>What the sandbox has.</summary>
    Inherit,

    /// <summary>None, whatever the sandbox has.</summary>
    Blocked,
}

/// <summary>
/// What one agent takes from its runtime's environment. It can only take less than the environment offers, and it never
/// says which kind of environment that is. A setting left out means "as offered" for files, commands and internet, and
/// "not used" for a desktop and services.
/// </summary>
public sealed record AgentEnvironmentSettings
{
    /// <summary>The sandbox the agent works in; null is the default one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sandbox { get; init; }

    /// <summary>The folders the agent may use; null is every folder as offered.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentFileAccess? Files { get; init; }

    /// <summary>Whether the agent may run commands. A command can read files, so it needs some.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Commands { get; init; }

    /// <summary>The desktop the agent may use, with everything on it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentDesktopChoice? Desktop { get; init; }

    /// <summary>The names of the services (<see cref="ServiceDefinition"/>) the agent may use; null is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentServiceNames? Services { get; init; }

    /// <summary>Whether the agent's commands may use the sandbox's internet access; null is <see cref="AgentInternetAccess.Inherit"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentInternetAccess? Internet { get; init; }
}

/// <summary>One access for every folder, or an access per folder name. A folder that is not named is not granted.</summary>
[JsonConverter(typeof(AgentFileAccessJsonConverter))]
public sealed class AgentFileAccess : IEquatable<AgentFileAccess>
{
    private readonly SortedDictionary<string, FolderAccess> _folders = new(StringComparer.Ordinal);

    private AgentFileAccess(FolderAccess? every) => Every = every;

    /// <summary>No folder.</summary>
    public static AgentFileAccess None { get; } = new(FolderAccess.None);

    /// <summary>Every folder declared in code, for reading.</summary>
    public static AgentFileAccess ReadOnly { get; } = new(FolderAccess.ReadOnly);

    /// <summary>Every folder declared in code, with writing where the environment allows it.</summary>
    public static AgentFileAccess ReadWrite { get; } = new(FolderAccess.ReadWrite);

    /// <summary>The access for every folder; null when folders are named.</summary>
    public FolderAccess? Every { get; }

    /// <summary>The access per folder name; empty when <see cref="Every"/> is set.</summary>
    public IReadOnlyDictionary<string, FolderAccess> Folders => _folders;

    /// <summary>Access per folder name.</summary>
    public static AgentFileAccess For(IEnumerable<KeyValuePair<string, FolderAccess>> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var access = new AgentFileAccess(null);
        foreach (var (name, value) in folders)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(folders));
            if (!Enum.IsDefined(value))
                throw new ArgumentOutOfRangeException(nameof(folders), value, $"Folder '{name}' has an unknown access.");
            access._folders.Add(name, value);
        }

        return access;
    }

    /// <summary>Whether it grants no folder at all.</summary>
    public bool GrantsNothing => Every is { } every ? every == FolderAccess.None : _folders.Values.All(access => access == FolderAccess.None);

    /// <summary>For each folder, the lesser of this access and <paramref name="limit"/>.</summary>
    public AgentFileAccess LimitTo(AgentFileAccess limit)
    {
        ArgumentNullException.ThrowIfNull(limit);
        if (Every is { } mine && limit.Every is { } most)
            return new(Lesser(mine, most));
        if (Every is not null)
            return limit.LimitTo(this);

        var access = new AgentFileAccess(null);
        foreach (var (name, value) in _folders)
        {
            if ((limit.Every ?? limit._folders.GetValueOrDefault(name)) is var allowed && Lesser(value, allowed) is var result && result != FolderAccess.None)
                access._folders.Add(name, result);
        }

        return access.GrantsNothing ? None : access;

        static FolderAccess Lesser(FolderAccess left, FolderAccess right) => left < right ? left : right;
    }

    public bool Equals(AgentFileAccess? other) =>
        other is not null && Every == other.Every && _folders.SequenceEqual(other._folders);

    public override bool Equals(object? obj) => Equals(obj as AgentFileAccess);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Every);
        foreach (var (name, access) in _folders)
        {
            hash.Add(name, StringComparer.Ordinal);
            hash.Add(access);
        }

        return hash.ToHashCode();
    }

    public override string ToString() => Every is { } every
        ? every.ToString()
        : string.Join(", ", _folders.Select(folder => $"{folder.Key}: {folder.Value}"));
}

/// <summary>The names of services, each once and in order, so that two with the same names are equal.</summary>
[JsonConverter(typeof(AgentServiceNamesJsonConverter))]
[System.Runtime.CompilerServices.CollectionBuilder(typeof(AgentServiceNames), nameof(Create))]
public sealed class AgentServiceNames : IReadOnlyList<string>, IEquatable<AgentServiceNames>
{
    private readonly string[] _names;

    private AgentServiceNames(string[] names) => _names = names;

    public static AgentServiceNames None { get; } = new([]);

    public static AgentServiceNames Create(ReadOnlySpan<string> names)
    {
        foreach (string name in names)
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(names));
        return new([.. names.ToArray().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
    }

    public int Count => _names.Length;
    public string this[int index] => _names[index];

    /// <summary>The names that are also in <paramref name="limit"/>.</summary>
    public AgentServiceNames LimitTo(AgentServiceNames limit)
    {
        ArgumentNullException.ThrowIfNull(limit);
        return new([.. _names.Where(limit._names.Contains)]);
    }

    public IEnumerator<string> GetEnumerator() => _names.AsEnumerable().GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Equals(AgentServiceNames? other) => other is not null && _names.SequenceEqual(other._names);
    public override bool Equals(object? obj) => Equals(obj as AgentServiceNames);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (string name in _names)
            hash.Add(name, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    public override string ToString() => string.Join(", ", _names);
}

/// <summary>A desktop: none, the default one, or one by name.</summary>
[JsonConverter(typeof(AgentDesktopChoiceJsonConverter))]
public readonly record struct AgentDesktopChoice
{
    private AgentDesktopChoice(string? name) => Name = name;

    /// <summary>None.</summary>
    public static AgentDesktopChoice None => default;

    /// <summary>The default one.</summary>
    public static AgentDesktopChoice Default { get; } = new(EnvironmentPartNames.Default);

    /// <summary>The chosen name; null when there is none.</summary>
    public string? Name { get; }

    /// <summary>One by name.</summary>
    public static AgentDesktopChoice Named(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new(name);
    }
}

internal static class FolderAccessText
{
    public static string Write(FolderAccess access) => access switch
    {
        FolderAccess.None => "none",
        FolderAccess.ReadOnly => "readOnly",
        FolderAccess.ReadWrite => "readWrite",
        _ => throw new JsonException($"Unknown folder access '{access}'."),
    };

    public static FolderAccess Read(ref Utf8JsonReader reader) =>
        (reader.TokenType == JsonTokenType.String ? reader.GetString() : null) switch
        {
            "none" => FolderAccess.None,
            "readOnly" => FolderAccess.ReadOnly,
            "readWrite" => FolderAccess.ReadWrite,
            _ => throw new JsonException("Folder access is \"none\", \"readOnly\" or \"readWrite\"."),
        };
}

/// <summary>The saved form of <see cref="AgentFileAccess"/>. Public so that generated serializers in other assemblies can use it.</summary>
public sealed class AgentFileAccessJsonConverter : JsonConverter<AgentFileAccess>
{
    public override AgentFileAccess Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return FolderAccessText.Read(ref reader) switch
            {
                FolderAccess.None => AgentFileAccess.None,
                FolderAccess.ReadOnly => AgentFileAccess.ReadOnly,
                _ => AgentFileAccess.ReadWrite,
            };
        }

        var folders = new Dictionary<string, FolderAccess>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string name = reader.GetString()!;
            reader.Read();
            if (string.IsNullOrWhiteSpace(name) || !folders.TryAdd(name, FolderAccessText.Read(ref reader)))
                throw new JsonException($"Folder name '{name}' is empty or appears twice.");
        }

        return AgentFileAccess.For(folders);
    }

    public override void Write(Utf8JsonWriter writer, AgentFileAccess value, JsonSerializerOptions options)
    {
        if (value.Every is { } every)
        {
            writer.WriteStringValue(FolderAccessText.Write(every));
            return;
        }

        writer.WriteStartObject();
        foreach (var (name, access) in value.Folders)
            writer.WriteString(name, FolderAccessText.Write(access));
        writer.WriteEndObject();
    }
}

/// <summary>The saved form of <see cref="AgentDesktopChoice"/>. Public so that generated serializers in other assemblies can use it.</summary>
public sealed class AgentDesktopChoiceJsonConverter : JsonConverter<AgentDesktopChoice>
{
    public override AgentDesktopChoice Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.True => AgentDesktopChoice.Default,
            JsonTokenType.False => AgentDesktopChoice.None,
            JsonTokenType.String when !string.IsNullOrWhiteSpace(reader.GetString()) => AgentDesktopChoice.Named(reader.GetString()!),
            _ => throw new JsonException("Expected true, false, or a name."),
        };

    public override void Write(Utf8JsonWriter writer, AgentDesktopChoice value, JsonSerializerOptions options)
    {
        if (value.Name is null)
            writer.WriteBooleanValue(false);
        else if (value.Name == EnvironmentPartNames.Default)
            writer.WriteBooleanValue(true);
        else
            writer.WriteStringValue(value.Name);
    }
}

/// <summary>The saved form of <see cref="AgentInternetAccess"/>. Public so that generated serializers in other assemblies can use it.</summary>
public sealed class AgentInternetAccessJsonConverter : JsonConverter<AgentInternetAccess>
{
    public override AgentInternetAccess Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        (reader.TokenType == JsonTokenType.String ? reader.GetString() : null) switch
        {
            "inherit" => AgentInternetAccess.Inherit,
            "blocked" => AgentInternetAccess.Blocked,
            _ => throw new JsonException("Internet access is \"inherit\" or \"blocked\"."),
        };

    public override void Write(Utf8JsonWriter writer, AgentInternetAccess value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value == AgentInternetAccess.Blocked ? "blocked" : "inherit");
}

/// <summary>The saved form of <see cref="AgentServiceNames"/>. Public so that generated serializers in other assemblies can use it.</summary>
public sealed class AgentServiceNamesJsonConverter : JsonConverter<AgentServiceNames>
{
    public override AgentServiceNames Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var names = new List<string>();
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("Expected a list of names.");
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.String || string.IsNullOrWhiteSpace(reader.GetString()))
                throw new JsonException("Expected a list of names.");
            names.Add(reader.GetString()!);
        }

        return [.. names];
    }

    public override void Write(Utf8JsonWriter writer, AgentServiceNames value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (string name in value)
            writer.WriteStringValue(name);
        writer.WriteEndArray();
    }
}
