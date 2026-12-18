#pragma warning disable MEAI001 // HPD pins Microsoft.Extensions.AI 11.1 while adopting its experimental realtime and media contracts.
using System.Text;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// Builds <see cref="ProcessLocalPart"/> descriptions for the process-local walk in <see cref="AgentConfigCopies"/>.
/// </summary>
/// <remarks>
/// Nothing here runs user code beyond what a definition read allows: a client's <c>GetService</c> for its family's
/// metadata type, <see cref="System.Delegate.Method"/>, <see cref="AIFunction.Name"/> and
/// <see cref="AIFunction.Description"/>, and type names. A client's endpoint is reduced to its scheme, host, port, and
/// path, so user information and query strings (which can carry keys) never appear. Literal keys are never read.
/// </remarks>
internal static class ProcessLocalDescriptions
{
    internal static ProcessLocalPart Function(string path, AIFunction function)
    {
        var details = Details(("name", function.Name));
        if (!string.IsNullOrWhiteSpace(function.Description))
            details["description"] = function.Description;
        return Part(path, ProcessLocalPartKinds.Function, $"Function '{function.Name}'", details);
    }

    /// <summary>
    /// Describes a process-local member of a settings section: a function as a function, a list item by item (<c>tools.additional[0]</c>),
    /// a delegate by its method, and anything else by its type.
    /// </summary>
    internal static IEnumerable<ProcessLocalPart> SettingsMember(SettingsLocalValue local)
    {
        if (local.Value is null)
            yield break;
        if (local.Value is System.Collections.IEnumerable items and not string)
        {
            var index = 0;
            foreach (var item in items)
                yield return SettingsItem($"{local.Path}[{index++}]", local, item);
            yield break;
        }
        yield return SettingsItem(local.Path, local, local.Value);
    }

    private static ProcessLocalPart SettingsItem(string path, SettingsLocalValue local, object item) => item switch
    {
        AIFunction function => Function(path, function),
        Delegate value => DelegatePart(path, ProcessLocalPartKinds.SettingsMember, $"Run setting '{local.Path}'", value),
        _ => Instance(path, ProcessLocalPartKinds.SettingsMember, $"Run setting '{local.Path}'", item)
    };

    internal static ProcessLocalPart CapabilitySource(string path, AgentCapabilitySourceRegistration registration)
    {
        var type = TypeName(registration.Factory.GetType());
        var details = Details(
            ("type", type),
            ("initialLoadPolicy", registration.InitialLoadPolicy.ToString()),
            ("refreshFailurePolicy", registration.RefreshFailurePolicy.ToString()),
            ("loadTimeout", registration.LoadTimeout.ToString("c", System.Globalization.CultureInfo.InvariantCulture)));
        return Part(path, ProcessLocalPartKinds.CapabilitySource, $"Capability source {ShortName(type)}", details);
    }

    /// <summary>Describes a value an optional package keeps on the definition as an untyped member.</summary>
    internal static ProcessLocalPart PackageValue(string path, string kind, string fallbackDescription, object value)
    {
        var details = Details(("type", TypeName(value.GetType())));
        var description = value is IDescribesProcessLocalPart describes
            ? describes.Describe(details)
            : fallbackDescription;
        return Part(path, kind, description, details);
    }

    internal static ProcessLocalPart Instance(
        string path,
        string kind,
        string description,
        object instance,
        params (string Name, string? Value)[] extra)
    {
        var type = TypeName(instance.GetType());
        var details = Details(extra);
        details["type"] = type;
        return Part(path, kind, $"{description}: {ShortName(type)}", details);
    }

    internal static ProcessLocalPart DelegatePart(
        string path,
        string kind,
        string description,
        Delegate value,
        params (string Name, string? Value)[] extra)
    {
        var details = Details(extra);
        var (declaringType, method) = DelegateTarget(value);
        details["declaringType"] = declaringType;
        details["method"] = method;
        return Part(path, kind, $"{description}: {ShortName(declaringType)}.{method}", details);
    }

    internal static ProcessLocalPart Credential(
        string path,
        ProviderClientFamily family,
        ProviderReference provider,
        ExplicitApiKeyProviderAuthentication credential)
    {
        var literal = !credential.Literal.IsEmpty;
        var details = Details(
            ("family", family.ToString()),
            ("provider", provider.Key),
            ("backend", provider.Backend),
            ("literalKey", literal ? "set" : "not set"));
        var description = literal
            ? $"A literal API key for provider '{provider.Key}' is set; the key is not shown"
            : $"A process-local API key registration for provider '{provider.Key}'";
        return Part(path, ProcessLocalPartKinds.Credential, description, details);
    }

    internal static ProcessLocalPart SkillStore(string path, string harness, ToolHarnessSkillStoreSource source)
    {
        var type = TypeName(source.Store.GetType());
        var details = Details(("harness", harness), ("type", type), ("idPrefix", source.Query.IdPrefix));
        if (source.Query.Ids is { Count: > 0 } ids)
            details["ids"] = string.Join(",", ids.Order(StringComparer.Ordinal));
        if (source.Query.Tags is { Count: > 0 } tags)
            details["tags"] = string.Join(",", tags
                .OrderBy(static tag => tag.Key, StringComparer.Ordinal)
                .Select(static tag => $"{tag.Key}={tag.Value}"));
        return Part(path, ProcessLocalPartKinds.SkillStore, $"Skill store of harness '{harness}': {ShortName(type)}", details);
    }

    /// <summary>Describes a family's client override, or returns null when the family has none.</summary>
    internal static ProcessLocalPart? Client(string path, ProviderClientFamily family, IProviderClientSettings config) =>
        config switch
        {
            ChatClientSettings { Override: { } value } => Client(path, family, value,
                static client => client.GetService<ChatClientMetadata>() is { } metadata
                    ? new(metadata.ProviderName, metadata.ProviderUri, metadata.DefaultModelId)
                    : null),
            RealtimeClientSettings { Override: { } value } => Client(path, family, value, static _ => null),
            ImageGenerationClientSettings { Override: { } value } => Client(path, family, value,
                static client => client.GetService<ImageGeneratorMetadata>() is { } metadata
                    ? new(metadata.ProviderName, metadata.ProviderUri, metadata.DefaultModelId)
                    : null),
            EmbeddingsClientSettings { Override: { } value } => Client(path, family, value,
                static client => client.GetService<EmbeddingGeneratorMetadata>() is { } metadata
                    ? new(metadata.ProviderName, metadata.ProviderUri, metadata.DefaultModelId)
                    : null),
            TextToSpeechClientSettings { Override: { } value } => Client(path, family, value,
                static client => client.GetService<TextToSpeechClientMetadata>() is { } metadata
                    ? new(metadata.ProviderName, metadata.ProviderUri, metadata.DefaultModelId)
                    : null),
            SpeechToTextClientSettings { Override: { } value } => Client(path, family, value,
                static client => client.GetService<SpeechToTextClientMetadata>() is { } metadata
                    ? new(metadata.ProviderName, metadata.ProviderUri, metadata.DefaultModelId)
                    : null),
            HostedFilesClientSettings { Override: { } value } => Client(path, family, value,
                static client => client.GetService<HostedFileClientMetadata>() is { } metadata
                    ? new(metadata.ProviderName, metadata.ProviderUri, null)
                    : null),
            DecisionClientSettings { Override: { } value } => Client(path, family, value,
                static client => client.GetService<DecisionClientMetadata>() is { } metadata
                    ? new(metadata.ProviderName, metadata.ProviderUri, metadata.DefaultModelId)
                    : null),
            ModelCatalogClientSettings { Override: { } value } => Client(path, family, value, static _ => null),
            _ => null
        };

    private static ProcessLocalPart Client<TClient>(
        string path,
        ProviderClientFamily family,
        ClientOverride<TClient> value,
        Func<TClient, ClientMetadata?> readMetadata)
        where TClient : class
    {
        var type = TypeName(value.Client.GetType());
        var details = Details(
            ("family", family.ToString()),
            ("type", type),
            ("ownership", value is ClientOverride<TClient>.Transferred ? "transferred" : "borrowed"),
            ("providerKey", value.ProviderKey),
            ("backendKey", value.BackendKey));
        ClientMetadata? metadata;
        try
        {
            metadata = readMetadata(value.Client);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A client that cannot answer its metadata (for example one already disposed) is described by type.
            metadata = null;
        }
        if (metadata is { } known)
        {
            Set(details, "provider", known.Provider);
            Set(details, "model", known.Model);
            if (known.Endpoint is { IsAbsoluteUri: true } endpoint)
                details["endpoint"] = $"{endpoint.Scheme}://{endpoint.Authority}{endpoint.AbsolutePath}";
        }

        var description = new StringBuilder($"{family} client {ShortName(type)}");
        var provider = details.GetValueOrDefault("provider") ?? value.ProviderKey;
        var model = details.GetValueOrDefault("model");
        if (provider is not null || model is not null)
        {
            description.Append(" (");
            if (provider is not null)
                description.Append("provider '").Append(provider).Append('\'');
            if (provider is not null && model is not null)
                description.Append(", ");
            if (model is not null)
                description.Append("model '").Append(model).Append('\'');
            description.Append(')');
        }
        return Part(path, ProcessLocalPartKinds.Client, description.ToString(), details);
    }

    /// <summary>
    /// The type that declares a delegate's method and the method's name. A lambda or local function is attributed
    /// to the user type and member it is written in, not to the compiler-generated closure.
    /// </summary>
    internal static (string DeclaringType, string Method) DelegateTarget(Delegate value)
    {
        try
        {
            var method = value.Method;
            var type = method.DeclaringType;
            while (type is { DeclaringType: { } outer } && IsCompilerGenerated(type.Name))
                type = outer;
            var declaringType = TypeName(type ?? value.Target?.GetType() ?? value.GetType());
            return (declaringType, MemberName(method.Name));
        }
        catch (NotSupportedException)
        {
            // Native AOT can omit method metadata; the delegate is then named by its type.
            return (TypeName(value.Target?.GetType() ?? value.GetType()), "Invoke");
        }
    }

    /// <summary>A readable type name: namespace, enclosing types, and generic arguments, without assembly names.</summary>
    internal static string TypeName(Type type)
    {
        if (type.IsArray && type.GetElementType() is { } element)
            return $"{TypeName(element)}[]";
        var name = new StringBuilder();
        if (type.DeclaringType is { } declaring && !type.IsGenericParameter)
            name.Append(TypeName(declaring)).Append('.');
        else if (!string.IsNullOrEmpty(type.Namespace))
            name.Append(type.Namespace).Append('.');
        var simple = type.Name;
        var tick = simple.IndexOf('`');
        name.Append(tick < 0 ? simple : simple[..tick]);
        if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            // Arguments of the enclosing types are written with them; only this type's own arguments follow.
            var arguments = type.GetGenericArguments();
            var inherited = type.DeclaringType?.GetGenericArguments().Length ?? 0;
            var own = arguments.Skip(inherited).ToArray();
            if (own.Length > 0)
                name.Append('<').Append(string.Join(", ", own.Select(TypeName))).Append('>');
        }
        return name.ToString();
    }

    private static string ShortName(string typeName)
    {
        var generic = typeName.IndexOf('<');
        var head = generic < 0 ? typeName : typeName[..generic];
        var dot = head.LastIndexOf('.');
        return dot < 0 ? typeName : typeName[(dot + 1)..];
    }

    private static bool IsCompilerGenerated(string name) => name.StartsWith('<');

    // Lambdas compile to "<Member>b__0_0" and local functions to "<Member>g__Local|0_0".
    private static string MemberName(string name)
    {
        if (!name.StartsWith('<'))
            return Readable(name);
        var close = name.IndexOf('>');
        if (close <= 1)
            return name;
        var member = Readable(name[1..close]);
        var local = name.IndexOf("g__", close, StringComparison.Ordinal);
        if (local >= 0)
        {
            var end = name.IndexOf('|', local);
            return $"{member}.{(end < 0 ? name[(local + 3)..] : name[(local + 3)..end])}";
        }
        return $"{member} (lambda)";
    }

    private static string Readable(string member) => member switch
    {
        ".ctor" => "constructor",
        ".cctor" => "static constructor",
        _ => member
    };

    private static Dictionary<string, string> Details(params (string Name, string? Value)[] values)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in values)
            Set(details, name, value);
        return details;
    }

    private static void Set(IDictionary<string, string> details, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            details[name] = value;
    }

    private static ProcessLocalPart Part(string path, string kind, string description, Dictionary<string, string> details) =>
        new(path, kind, description, details.AsReadOnly());

    private sealed record ClientMetadata(string? Provider, Uri? Endpoint, string? Model);
}
