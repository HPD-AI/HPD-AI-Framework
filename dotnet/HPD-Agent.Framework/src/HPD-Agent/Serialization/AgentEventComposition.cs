using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace HPD.Agent.Serialization;

/// <summary>Declares whether an agent event may enter the canonical thread journal.</summary>
public enum AgentEventDurability
{
    /// <summary>The event may be observed but may not be persisted in a thread journal.</summary>
    LiveOnly,

    /// <summary>The event is part of the stable durable replay contract.</summary>
    Durable
}

internal static class AgentEventWireFormat
{
    internal const string Version = "1.0";

    internal static void Validate(JsonElement root, string surface)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException($"Agent {surface} envelope must be an object.");
        if (!root.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.String ||
            !StringComparer.Ordinal.Equals(version.GetString(), Version))
        {
            throw new JsonException(
                $"Agent {surface} envelope requires version '{Version}'.");
        }
    }
}

internal static class AgentEventContractDigest
{
    internal static string Compute(JsonTypeInfo typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        var contract = new StringBuilder();
        foreach (var property in typeInfo.Properties
                     .Where(static property => property.Get is not null || property.Set is not null)
                     .OrderBy(static property => property.Name, StringComparer.Ordinal))
        {
            contract.Append('\n')
                .Append(property.Name).Append('|')
                .Append(FormatType(property.PropertyType)).Append('|')
                .Append(property.IsRequired).Append('|')
                .Append(property.IsExtensionData);
        }

        if (typeInfo.PolymorphismOptions is { } polymorphism)
        {
            contract.Append("\npolymorphism|")
                .Append(polymorphism.TypeDiscriminatorPropertyName ?? string.Empty);
            foreach (var derived in polymorphism.DerivedTypes
                         .OrderBy(static value => value.TypeDiscriminator?.ToString(), StringComparer.Ordinal))
            {
                contract.Append('\n').Append(derived.TypeDiscriminator).Append('|').Append(FormatType(derived.DerivedType));
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contract.ToString()))).ToLowerInvariant();
    }

    private static string FormatType(Type type)
    {
        if (type.IsArray)
            return FormatType(type.GetElementType()!) + "[]";
        if (type.IsGenericType)
        {
            var definition = type.GetGenericTypeDefinition();
            return (definition.FullName ?? definition.Name) + "<" +
                string.Join(",", type.GetGenericArguments().Select(FormatType)) + ">";
        }
        if (type.IsEnum)
            return (type.FullName ?? type.Name) + "{" + string.Join(",", Enum.GetNames(type)) + "}";
        return type.FullName ?? type.Name;
    }
}

/// <summary>Complete reflection-free serialization metadata for one agent event contract.</summary>
public sealed record AgentEventDescriptor
{
    /// <summary>Gets the stable wire discriminator.</summary>
    public required string Discriminator { get; init; }

    /// <summary>Gets the concrete CLR event type.</summary>
    public required Type EventType { get; init; }

    /// <summary>Gets the source-generated JSON metadata for <see cref="EventType"/>.</summary>
    public required JsonTypeInfo JsonTypeInfo { get; init; }

    /// <summary>Gets the event's journal admission classification.</summary>
    public required AgentEventDurability Durability { get; init; }

    /// <summary>Gets whether runtime recovery requires durable journal admission.</summary>
    public bool RequiresDurable { get; init; }

    /// <summary>Gets a deterministic digest of the serialized property contract.</summary>
    public string ContractDigest => AgentEventContractDigest.Compute(JsonTypeInfo);

    /// <summary>Gets the stable identity of the module that owns the event.</summary>
    public required string ModuleId { get; init; }

    /// <summary>Gets the name of the family the event belongs to, or null when it stands alone.</summary>
    public string? FamilyId { get; init; }

    /// <summary>Gets the optional declarative content-archive policy.</summary>
    public AgentEventContentPolicy? ContentPolicy { get; init; }
}

/// <summary>Generated content-archive policy for an event contract.</summary>
public sealed record AgentEventContentPolicy(
    string Kind,
    string ContentType,
    ContentSource Origin,
    string? Scope = null);

/// <summary>Immutable event declarations owned by one assembly or capability module.</summary>
public sealed record AgentEventModuleFragment
{
    /// <summary>Gets the stable reverse-domain-style module identity.</summary>
    public required string ModuleId { get; init; }

    /// <summary>Gets the events declared by the module.</summary>
    public required IReadOnlyList<AgentEventDescriptor> Events { get; init; }
}

/// <summary>Assembly metadata used by the application generator to close referenced event modules.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class HpdAgentEventModuleManifestAttribute(
    string moduleId,
    Type fragmentProviderType,
    params Type[] dependencyFragmentProviderTypes) : Attribute
{
    /// <summary>Gets the module identity.</summary>
    public string ModuleId { get; } = moduleId;

    /// <summary>Gets the generated public fragment provider.</summary>
    public Type FragmentProviderType { get; } = fragmentProviderType;

    /// <summary>Gets the explicit transitive fragment dependencies.</summary>
    public IReadOnlyList<Type> DependencyFragmentProviderTypes { get; } = dependencyFragmentProviderTypes;
}

/// <summary>Safe remotely consumable description of one event contract.</summary>
public sealed record AgentEventCatalogEntry(
    string Discriminator,
    string ContractName,
    AgentEventDurability Durability,
    string ModuleId)
{
    /// <summary>Gets the deterministic serialized property-contract digest.</summary>
    public required string ContractDigest { get; init; }

    /// <summary>Gets the name of the family the event belongs to, or null when it stands alone.</summary>
    public string? FamilyId { get; init; }
}

/// <summary>Deterministic structural catalog for an immutable event composition.</summary>
public sealed record AgentEventCatalog
{
    /// <summary>Gets event entries in canonical order.</summary>
    public required IReadOnlyList<AgentEventCatalogEntry> Events { get; init; }

    /// <summary>Gets the deterministic structural compatibility digest.</summary>
    public required string Digest { get; init; }
}

/// <summary>Immutable host overrides for generated event durability defaults.</summary>
public sealed class AgentEventDurabilityPolicy
{
    private readonly IReadOnlyDictionary<Type, AgentEventDurability> _byType;
    private readonly IReadOnlyDictionary<string, AgentEventDurability> _byDiscriminator;

    private AgentEventDurabilityPolicy(
        IReadOnlyDictionary<Type, AgentEventDurability> byType,
        IReadOnlyDictionary<string, AgentEventDurability> byDiscriminator)
    {
        _byType = byType;
        _byDiscriminator = byDiscriminator;
    }

    /// <summary>Gets a policy that leaves every generated durability default unchanged.</summary>
    public static AgentEventDurabilityPolicy Empty { get; } = new(
        new Dictionary<Type, AgentEventDurability>(),
        new Dictionary<string, AgentEventDurability>(StringComparer.Ordinal));

    /// <summary>Gets whether the policy contains no overrides.</summary>
    public bool IsEmpty => _byType.Count == 0 && _byDiscriminator.Count == 0;

    /// <summary>Adds or replaces one CLR event-type override.</summary>
    public AgentEventDurabilityPolicy Set<TEvent>(AgentEventDurability durability)
        where TEvent : AgentEvent =>
        Set(typeof(TEvent), durability);

    /// <summary>Adds or replaces one CLR event-type override.</summary>
    public AgentEventDurabilityPolicy Set(Type eventType, AgentEventDurability durability)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        ValidateDurability(durability);
        if (!typeof(AgentEvent).IsAssignableFrom(eventType) ||
            eventType.IsAbstract ||
            eventType.ContainsGenericParameters)
        {
            throw new ArgumentException(
                $"Event type '{eventType.FullName}' must be a closed concrete AgentEvent.",
                nameof(eventType));
        }

        var byType = new Dictionary<Type, AgentEventDurability>(_byType)
        {
            [eventType] = durability
        };
        return new AgentEventDurabilityPolicy(byType, _byDiscriminator);
    }

    /// <summary>Adds or replaces one wire-discriminator override.</summary>
    public AgentEventDurabilityPolicy Set(string discriminator, AgentEventDurability durability)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(discriminator);
        ValidateDurability(durability);
        if (discriminator.Any(static value =>
                !(char.IsAsciiDigit(value) || char.IsAsciiLetterUpper(value) || value == '_')))
        {
            throw new ArgumentException(
                $"Event discriminator '{discriminator}' is not canonical SCREAMING_SNAKE_CASE.",
                nameof(discriminator));
        }

        var byDiscriminator = new Dictionary<string, AgentEventDurability>(_byDiscriminator, StringComparer.Ordinal)
        {
            [discriminator] = durability
        };
        return new AgentEventDurabilityPolicy(_byType, byDiscriminator);
    }

    internal bool TryGet(Type eventType, string discriminator, out AgentEventDurability durability)
    {
        var hasType = _byType.TryGetValue(eventType, out var typeDurability);
        var hasDiscriminator = _byDiscriminator.TryGetValue(discriminator, out var discriminatorDurability);
        if (hasType && hasDiscriminator && typeDurability != discriminatorDurability)
        {
            throw new InvalidOperationException(
                $"Event '{discriminator}' has conflicting durability overrides " +
                $"'{typeDurability}' by type and '{discriminatorDurability}' by discriminator.");
        }

        durability = hasType ? typeDurability : discriminatorDurability;
        return hasType || hasDiscriminator;
    }

    internal void ValidateResolved(
        IReadOnlySet<Type> resolvedTypes,
        IReadOnlySet<string> resolvedDiscriminators)
    {
        var unknownType = _byType.Keys.FirstOrDefault(type => !resolvedTypes.Contains(type));
        if (unknownType is not null)
            throw new InvalidOperationException($"Event durability policy references unknown event type '{unknownType.FullName}'.");
        var unknownDiscriminator = _byDiscriminator.Keys.FirstOrDefault(value => !resolvedDiscriminators.Contains(value));
        if (unknownDiscriminator is not null)
            throw new InvalidOperationException($"Event durability policy references unknown discriminator '{unknownDiscriminator}'.");
    }

    private static void ValidateDurability(AgentEventDurability durability)
    {
        if (!Enum.IsDefined(durability))
            throw new ArgumentOutOfRangeException(nameof(durability));
    }
}

/// <summary>Thrown when a live-only event is submitted to a durable journal operation.</summary>
public sealed class LiveOnlyAgentEventAppendException : InvalidOperationException
{
    /// <summary>Creates a live-only journal-admission failure.</summary>
    public LiveOnlyAgentEventAppendException(AgentEventDescriptor descriptor)
        : base($"Agent event '{descriptor.Discriminator}' is live-only and cannot enter a durable journal.")
    {
        Discriminator = descriptor.Discriminator;
        EventType = descriptor.EventType;
    }

    /// <summary>Gets the rejected discriminator.</summary>
    public string Discriminator { get; }

    /// <summary>Gets the rejected event type.</summary>
    public Type EventType { get; }
}

/// <summary>The sole output-event serialization authority for one immutable application composition.</summary>
public sealed class AgentEventCodec
{
    private readonly IReadOnlyDictionary<Type, AgentEventDescriptor> _byType;
    private readonly IReadOnlyDictionary<string, AgentEventDescriptor> _byDiscriminator;

    internal AgentEventCodec(
        IReadOnlyDictionary<Type, AgentEventDescriptor> byType,
        IReadOnlyDictionary<string, AgentEventDescriptor> byDiscriminator,
        AgentEventCatalog catalog)
    {
        _byType = byType;
        _byDiscriminator = byDiscriminator;
        Catalog = catalog;
    }

    /// <summary>Gets the immutable event catalog.</summary>
    public AgentEventCatalog Catalog { get; }

    /// <summary>Gets the composition compatibility digest.</summary>
    public string Digest => Catalog.Digest;

    /// <summary>Serializes an event using its exact generated metadata and stable flat envelope.</summary>
    public string Serialize(AgentEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var descriptor = Describe(value);

        var eventJson = JsonSerializer.Serialize(value, descriptor.JsonTypeInfo);
        var prefix = $"\"version\":{JsonSerializer.Serialize(AgentEventWireFormat.Version, AgentEventJsonContext.Default.String)}," +
            $"\"type\":{JsonSerializer.Serialize(descriptor.Discriminator, AgentEventJsonContext.Default.String)}";
        if (value is IErrorEvent errorEvent)
        {
            prefix += ",\"isError\":true";
            if (!eventJson.Contains("\"errorMessage\"", StringComparison.Ordinal))
                prefix += $",\"errorMessage\":{JsonSerializer.Serialize(errorEvent.ErrorMessage, AgentEventJsonContext.Default.String)}";
        }

        return eventJson == "{}"
            ? $"{{{prefix}}}"
            : eventJson.Insert(1, prefix + ",");
    }

    /// <summary>Hydrates an event using its discriminator's exact generated metadata.</summary>
    public AgentEvent DeserializeEvent(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using var document = JsonDocument.Parse(json);
        AgentEventWireFormat.Validate(document.RootElement, "event");
        if (!document.RootElement.TryGetProperty("type", out var typeProperty) ||
            typeProperty.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("Agent event envelope requires a string 'type' property.");
        }

        var discriminator = typeProperty.GetString()!;
        if (!_byDiscriminator.TryGetValue(discriminator, out var descriptor))
            return DeserializeUnrecognized(document.RootElement, discriminator);

        using var payload = StripEnvelope(document.RootElement, descriptor.JsonTypeInfo);
        return payload.RootElement.Deserialize(descriptor.JsonTypeInfo) as AgentEvent
            ?? throw new JsonException($"Agent event '{discriminator}' hydrated to an invalid value.");
    }

    /// <summary>
    /// Hydrates an event read from a journal. Unlike <see cref="DeserializeEvent"/>, which rejects a payload that does
    /// not fit its contract, this keeps it as an <see cref="UnrecognizedAgentEvent"/> so that one outdated event does
    /// not block its thread. Events that reject unmapped fields define the thread and still fail.
    /// </summary>
    public AgentEvent DeserializeStoredEvent(string json)
    {
        try
        {
            return DeserializeEvent(json);
        }
        catch (JsonException failure)
        {
            using var document = JsonDocument.Parse(json);
            AgentEventWireFormat.Validate(document.RootElement, "event");
            if (!document.RootElement.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String ||
                !_byDiscriminator.TryGetValue(type.GetString()!, out var descriptor) ||
                descriptor.JsonTypeInfo.UnmappedMemberHandling ==
                    System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)
                throw;
            return DeserializeUnrecognized(document.RootElement, descriptor.Discriminator) with
            {
                DecodeError = failure.Message
            };
        }
    }

    /// <summary>
    /// Looks up a descriptor by concrete event type. <see cref="UnrecognizedAgentEvent"/> is always admitted as durable.
    /// </summary>
    public bool TryGetByType(Type eventType, out AgentEventDescriptor descriptor)
    {
        if (eventType != typeof(UnrecognizedAgentEvent))
            return _byType.TryGetValue(eventType, out descriptor!);
        descriptor = DescribeUnrecognized("UNRECOGNIZED");
        return true;
    }

    /// <summary>Looks up a descriptor by stable wire discriminator.</summary>
    public bool TryGetByDiscriminator(string discriminator, out AgentEventDescriptor descriptor) =>
        _byDiscriminator.TryGetValue(discriminator, out descriptor!);

    /// <summary>Requires that an event is registered and explicitly durable.</summary>
    public AgentEventDescriptor RequireDurable(AgentEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var descriptor = Describe(value);
        if (descriptor.Durability != AgentEventDurability.Durable)
            throw new LiveOnlyAgentEventAppendException(descriptor);
        return descriptor;
    }

    private AgentEventDescriptor Describe(AgentEvent value)
    {
        if (value is UnrecognizedAgentEvent unrecognized)
            return DescribeUnrecognized(unrecognized.Discriminator);
        return _byType.TryGetValue(value.GetType(), out var descriptor)
            ? descriptor
            : throw new JsonException($"Agent event type '{value.GetType().FullName}' is not present in codec '{Digest}'.");
    }

    // Unrecognized events only come from decoding, so writing one back preserves history rather than adding to it.
    private static AgentEventDescriptor DescribeUnrecognized(string discriminator) => new()
    {
        Discriminator = discriminator,
        EventType = typeof(UnrecognizedAgentEvent),
        JsonTypeInfo = AgentEventJsonContext.Default.UnrecognizedAgentEvent,
        Durability = AgentEventDurability.Durable,
        ModuleId = UnrecognizedAgentEvent.ModuleId
    };

    private static UnrecognizedAgentEvent DeserializeUnrecognized(JsonElement root, string discriminator)
    {
        var typeInfo = AgentEventJsonContext.Default.UnrecognizedAgentEvent;
        using var payload = StripEnvelope(root, typeInfo, keepUnknown: true);
        var value = payload.RootElement.Deserialize(typeInfo)
            ?? throw new JsonException($"Agent event '{discriminator}' hydrated to an invalid value.");
        return value with { Discriminator = discriminator };
    }

    private static JsonDocument StripEnvelope(JsonElement root, JsonTypeInfo typeInfo, bool keepUnknown = false)
    {
        var knownProperties = typeInfo.Properties.Select(static property => property.Name)
            .ToHashSet(StringComparer.Ordinal);
        var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (property.NameEquals("version") || property.NameEquals("type"))
                    continue;
                if (keepUnknown || knownProperties.Contains(property.Name))
                    property.WriteTo(writer);
                else if (typeInfo.UnmappedMemberHandling == System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)
                    throw new JsonException(
                        $"Agent event '{typeInfo.Type.Name}' does not accept the field '{property.Name}'; " +
                        "it was written by an earlier, incompatible event contract.");
            }
            writer.WriteEndObject();
        }
        return JsonDocument.Parse(stream.ToArray());
    }
}

/// <summary>Closed immutable event authority for one application.</summary>
public sealed class AgentEventComposition
{
    private AgentEventComposition(
        IReadOnlyList<AgentEventModuleFragment> fragments,
        AgentEventCatalog catalog,
        IReadOnlyDictionary<Type, AgentEventDescriptor> byType,
        IReadOnlyDictionary<string, AgentEventDescriptor> byDiscriminator,
        string behaviorDigest)
    {
        Fragments = fragments;
        Catalog = catalog;
        Codec = new AgentEventCodec(byType, byDiscriminator, catalog);
        BehaviorDigest = behaviorDigest;
    }

    /// <summary>Gets the exact immutable module fragments in canonical order.</summary>
    public IReadOnlyList<AgentEventModuleFragment> Fragments { get; }

    /// <summary>Gets the sole codec built from this composition.</summary>
    public AgentEventCodec Codec { get; }

    /// <summary>Gets the safe deterministic event catalog.</summary>
    public AgentEventCatalog Catalog { get; }

    /// <summary>Gets the structural catalog compatibility digest.</summary>
    public string Digest => Catalog.Digest;

    /// <summary>Gets the deterministic runtime-policy digest, including durability and content retention.</summary>
    public string BehaviorDigest { get; }

    /// <summary>Creates an effective composition with host-selected event durability.</summary>
    public AgentEventComposition WithDurabilityPolicy(AgentEventDurabilityPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.IsEmpty)
            return this;

        var resolvedTypes = new HashSet<Type>();
        var resolvedDiscriminators = new HashSet<string>(StringComparer.Ordinal);
        var fragments = Fragments.Select(fragment => new AgentEventModuleFragment
        {
            ModuleId = fragment.ModuleId,
            Events = Array.AsReadOnly(fragment.Events.Select(descriptor =>
            {
                if (!policy.TryGet(descriptor.EventType, descriptor.Discriminator, out var durability))
                    return descriptor;
                if (descriptor.RequiresDurable && durability != AgentEventDurability.Durable)
                {
                    throw new InvalidOperationException(
                        $"Event '{descriptor.Discriminator}' is required-durable and cannot be overridden to live-only.");
                }

                resolvedTypes.Add(descriptor.EventType);
                resolvedDiscriminators.Add(descriptor.Discriminator);
                return descriptor with { Durability = durability };
            }).ToArray())
        }).ToArray();

        policy.ValidateResolved(resolvedTypes, resolvedDiscriminators);
        return Create(fragments);
    }

    /// <summary>Validates and freezes a complete application event graph.</summary>
    public static AgentEventComposition Create(IReadOnlyList<AgentEventModuleFragment> fragments)
    {
        ArgumentNullException.ThrowIfNull(fragments);
        var orderedFragments = fragments
            .Select(static fragment => fragment ?? throw new InvalidOperationException("An agent event module fragment cannot be null."))
            .Select(static fragment => new AgentEventModuleFragment
            {
                ModuleId = fragment.ModuleId,
                Events = Array.AsReadOnly((fragment.Events ?? throw new InvalidOperationException(
                    $"Agent event module '{fragment.ModuleId}' has no event descriptor collection.")).ToArray())
            })
            .OrderBy(static fragment => fragment.ModuleId, StringComparer.Ordinal)
            .ToArray();
        var modules = new Dictionary<string, AgentEventModuleFragment>(StringComparer.Ordinal);
        var byType = new Dictionary<Type, AgentEventDescriptor>();
        var byDiscriminator = new Dictionary<string, AgentEventDescriptor>(StringComparer.OrdinalIgnoreCase);

        foreach (var fragment in orderedFragments)
        {
            ValidateModuleId(fragment.ModuleId);
            if (modules.TryGetValue(fragment.ModuleId, out var existing))
            {
                if (AreEquivalent(existing, fragment))
                    continue;
                throw new InvalidOperationException($"Agent event module ID '{fragment.ModuleId}' is claimed by non-identical fragments.");
            }
            modules.Add(fragment.ModuleId, fragment);

            foreach (var descriptor in fragment.Events.OrderBy(static value => value.Discriminator, StringComparer.Ordinal))
            {
                ValidateDescriptor(fragment, descriptor);
                if (byType.TryGetValue(descriptor.EventType, out var typeConflict))
                    throw new InvalidOperationException($"Agent event type '{descriptor.EventType.FullName}' claims both '{typeConflict.Discriminator}' and '{descriptor.Discriminator}'.");
                if (byDiscriminator.TryGetValue(descriptor.Discriminator, out var discriminatorConflict))
                    throw new InvalidOperationException($"Agent event discriminator '{descriptor.Discriminator}' is claimed by both '{discriminatorConflict.EventType.FullName}' and '{descriptor.EventType.FullName}'.");
                byType.Add(descriptor.EventType, descriptor);
                byDiscriminator.Add(descriptor.Discriminator, descriptor);
            }
        }

        foreach (var family in byType.Values.Where(static value => value.FamilyId is not null)
                     .GroupBy(static value => value.FamilyId!, StringComparer.Ordinal))
        {
            var bases = family.Select(static value => value.EventType.BaseType!).Distinct().ToArray();
            if (bases.Length > 1)
                throw new InvalidOperationException(
                    $"Agent event family '{family.Key}' is claimed by both '{bases[0].FullName}' and '{bases[1].FullName}'.");
        }

        var entries = byDiscriminator.Values
            .OrderBy(static descriptor => descriptor.ModuleId, StringComparer.Ordinal)
            .ThenBy(static descriptor => descriptor.Discriminator, StringComparer.Ordinal)
            .Select(static descriptor => new AgentEventCatalogEntry(
                descriptor.Discriminator,
                descriptor.EventType.FullName ?? descriptor.EventType.Name,
                descriptor.Durability,
                descriptor.ModuleId)
            {
                ContractDigest = descriptor.ContractDigest,
                FamilyId = descriptor.FamilyId
            })
            .ToArray();
        var digest = ComputeDigest(entries);
        var behaviorDigest = ComputeBehaviorDigest(byDiscriminator.Values);
        var catalog = new AgentEventCatalog
        {
            Events = Array.AsReadOnly(entries),
            Digest = digest
        };

        return new AgentEventComposition(
            Array.AsReadOnly(modules.Values.OrderBy(static fragment => fragment.ModuleId, StringComparer.Ordinal).ToArray()),
            catalog,
            new ReadOnlyDictionary<Type, AgentEventDescriptor>(byType),
            new ReadOnlyDictionary<string, AgentEventDescriptor>(byDiscriminator),
            behaviorDigest);
    }

    private static void ValidateDescriptor(AgentEventModuleFragment fragment, AgentEventDescriptor descriptor)
    {
        if (descriptor is null)
            throw new InvalidOperationException($"Agent event module '{fragment.ModuleId}' contains a null descriptor.");
        if (!StringComparer.Ordinal.Equals(fragment.ModuleId, descriptor.ModuleId))
            throw new InvalidOperationException($"Event '{descriptor.Discriminator}' declares module '{descriptor.ModuleId}' but is contained by '{fragment.ModuleId}'.");
        if (!typeof(AgentEvent).IsAssignableFrom(descriptor.EventType) || descriptor.EventType.IsAbstract || descriptor.EventType.ContainsGenericParameters)
            throw new InvalidOperationException($"Event type '{descriptor.EventType.FullName}' must be a closed concrete AgentEvent.");
        if (descriptor.RequiresDurable && descriptor.Durability != AgentEventDurability.Durable)
            throw new InvalidOperationException($"Event '{descriptor.EventType.FullName}' is required-durable but is classified as live-only.");
        if (descriptor.JsonTypeInfo is null)
            throw new InvalidOperationException($"Event '{descriptor.EventType.FullName}' has no source-generated JSON metadata.");
        if (descriptor.JsonTypeInfo.Type != descriptor.EventType)
            throw new InvalidOperationException($"JSON metadata for '{descriptor.JsonTypeInfo.Type.FullName}' cannot describe '{descriptor.EventType.FullName}'.");
        if (descriptor.JsonTypeInfo.Properties.Any(static property => property.Name is "version" or "type"))
            throw new InvalidOperationException($"Event '{descriptor.EventType.FullName}' declares a reserved envelope property.");
        if (string.IsNullOrWhiteSpace(descriptor.Discriminator) ||
            descriptor.Discriminator.Any(static value => !(char.IsAsciiDigit(value) || char.IsAsciiLetterUpper(value) || value == '_')))
            throw new InvalidOperationException($"Event discriminator '{descriptor.Discriminator}' is not canonical SCREAMING_SNAKE_CASE.");
        if (descriptor.ContentPolicy is { } policy &&
            (string.IsNullOrWhiteSpace(policy.Kind) || string.IsNullOrWhiteSpace(policy.ContentType)))
            throw new InvalidOperationException($"Event '{descriptor.Discriminator}' has an invalid content-retention policy.");
    }

    internal static bool AreEquivalent(AgentEventModuleFragment left, AgentEventModuleFragment right)
    {
        if (left.Events.Count != right.Events.Count)
            return false;
        var leftEvents = left.Events.OrderBy(static descriptor => descriptor.Discriminator, StringComparer.Ordinal).ToArray();
        var rightEvents = right.Events.OrderBy(static descriptor => descriptor.Discriminator, StringComparer.Ordinal).ToArray();
        return leftEvents.Zip(rightEvents).All(static pair =>
            StringComparer.Ordinal.Equals(pair.First.Discriminator, pair.Second.Discriminator) &&
            pair.First.EventType == pair.Second.EventType &&
            pair.First.JsonTypeInfo?.Type == pair.Second.JsonTypeInfo?.Type &&
            pair.First.Durability == pair.Second.Durability &&
            pair.First.RequiresDurable == pair.Second.RequiresDurable &&
            StringComparer.Ordinal.Equals(pair.First.FamilyId, pair.Second.FamilyId) &&
            StringComparer.Ordinal.Equals(pair.First.ContractDigest, pair.Second.ContractDigest) &&
            Equals(pair.First.ContentPolicy, pair.Second.ContentPolicy) &&
            StringComparer.Ordinal.Equals(pair.First.ModuleId, pair.Second.ModuleId));
    }

    private static void ValidateModuleId(string moduleId)
    {
        if (string.IsNullOrWhiteSpace(moduleId) ||
            moduleId.Any(static value => !(char.IsAsciiLetterOrDigit(value) || value is '.' or '-' or '_')))
            throw new InvalidOperationException($"Agent event module ID '{moduleId}' is invalid.");
    }

    private static string ComputeDigest(IReadOnlyList<AgentEventCatalogEntry> entries)
    {
        var canonical = new StringBuilder(AgentEventWireFormat.Version);
        foreach (var entry in entries)
            canonical.Append('\n').Append(entry.ModuleId).Append('|').Append(entry.Discriminator).Append('|')
                .Append(entry.ContractDigest).Append('|').Append(entry.FamilyId);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()))).ToLowerInvariant();
    }

    private static string ComputeBehaviorDigest(IEnumerable<AgentEventDescriptor> descriptors)
    {
        var canonical = new StringBuilder(AgentEventWireFormat.Version);
        foreach (var descriptor in descriptors
            .OrderBy(static value => value.ModuleId, StringComparer.Ordinal)
            .ThenBy(static value => value.Discriminator, StringComparer.Ordinal))
        {
            canonical.Append('\n').Append(descriptor.ModuleId).Append('|').Append(descriptor.Discriminator)
                .Append('|').Append(descriptor.Durability)
                .Append('|').Append(descriptor.RequiresDurable);
            if (descriptor.ContentPolicy is { } policy)
                canonical.Append('|').Append(policy.Kind).Append('|').Append(policy.ContentType)
                    .Append('|').Append(policy.Origin).Append('|').Append(policy.Scope);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()))).ToLowerInvariant();
    }
}

/// <summary>Keyed convenience publication for complete generated application compositions.</summary>
public static class AgentEventCompositionHost
{
    private static readonly ConcurrentDictionary<string, AgentEventComposition> Applications =
        new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, AgentEventModuleFragment> Modules =
        new(StringComparer.Ordinal);
    private static string? _defaultApplicationIdentity;

    /// <summary>Publishes one already-built application composition under its assembly identity.</summary>
    public static void RegisterApplication(AgentEventComposition composition, string applicationAssemblyIdentity)
    {
        ArgumentNullException.ThrowIfNull(composition);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationAssemblyIdentity);
        var registered = Applications.GetOrAdd(applicationAssemblyIdentity, composition);
        if (!StringComparer.Ordinal.Equals(registered.Digest, composition.Digest) ||
            !StringComparer.Ordinal.Equals(registered.BehaviorDigest, composition.BehaviorDigest))
            throw new InvalidOperationException($"Application '{applicationAssemblyIdentity}' attempted to publish conflicting agent event compositions '{registered.Digest}/{registered.BehaviorDigest}' and '{composition.Digest}/{composition.BehaviorDigest}'.");
    }

    /// <summary>Gets the composition published by one application identity.</summary>
    public static bool TryGetApplication(string applicationAssemblyIdentity, out AgentEventComposition composition) =>
        Applications.TryGetValue(applicationAssemblyIdentity, out composition!);

    /// <summary>Gets the currently published application identities for standalone ambiguity diagnostics.</summary>
    public static IReadOnlyList<string> GetApplicationIdentities() =>
        Applications.Keys.OrderBy(static identity => identity, StringComparer.Ordinal).ToArray();

    /// <summary>Selects the application composition used when a host loads multiple generated applications.</summary>
    public static void SetDefaultApplication(string applicationAssemblyIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationAssemblyIdentity);
        Volatile.Write(ref _defaultApplicationIdentity, applicationAssemblyIdentity);
    }

    /// <summary>Gets the selected default application composition if it has registered.</summary>
    public static bool TryGetDefaultApplication(out AgentEventComposition composition)
    {
        if (HPDApplicationCompositionHost.TryGetApplication(out var application))
        {
            composition = application.Events;
            return true;
        }

        var identity = Volatile.Read(ref _defaultApplicationIdentity);
        if (identity is not null && Applications.TryGetValue(identity, out composition!))
            return true;

        composition = null!;
        return false;
    }

    /// <summary>Gets the selected default application identity for diagnostics.</summary>
    public static string? DefaultApplicationIdentity => Volatile.Read(ref _defaultApplicationIdentity);

    /// <summary>Publishes the generated event fragment owned by one assembly or capability module.</summary>
    public static void RegisterModule(AgentEventModuleFragment fragment, string assemblyIdentity)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(fragment.ModuleId);
        var registered = Modules.GetOrAdd(fragment.ModuleId, fragment);
        if (!AgentEventComposition.AreEquivalent(registered, fragment))
        {
            throw new InvalidOperationException(
                $"Module '{fragment.ModuleId}' from assembly '{assemblyIdentity}' conflicts with the already registered fragment for that module identity.");
        }
    }

    /// <summary>Composes every currently loaded generated module when no application composition is available.</summary>
    public static bool TryComposeRegisteredModules(out AgentEventComposition composition)
    {
        var modules = Modules.Values
            .OrderBy(static module => module.ModuleId, StringComparer.Ordinal)
            .ToArray();
        if (modules.Length == 0)
        {
            composition = null!;
            return false;
        }

        composition = AgentEventComposition.Create(modules);
        return true;
    }

    /// <summary>Gets the currently registered module identities for diagnostics.</summary>
    public static IReadOnlyList<string> GetModuleIdentities() =>
        Modules.Keys.OrderBy(static identity => identity, StringComparer.Ordinal).ToArray();
}
