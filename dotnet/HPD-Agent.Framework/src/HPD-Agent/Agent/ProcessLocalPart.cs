namespace HPD.Agent;

/// <summary>
/// Describes one process-local part of a code definition: a live instance or delegate that the definition's portable
/// part (<see cref="AgentDefinition.Config"/>) leaves out.
/// </summary>
/// <remarks>
/// A description is read from the definition without running user code: client metadata through
/// <c>GetService</c>, delegates through their method, functions through their name and description, and otherwise
/// type names. It never contains a secret value.
/// </remarks>
/// <param name="Path">
/// The part's configuration path, for example <c>clients.Chat.override</c> or <c>functions[0]</c>.
/// </param>
/// <param name="Kind">What the part holds; one of the <see cref="ProcessLocalPartKinds"/> values.</param>
/// <param name="Description">A one-line description for people.</param>
/// <param name="Details">
/// What the part is, as named values (for example <c>type</c>, <c>provider</c>, <c>model</c>, <c>method</c>).
/// </param>
public sealed record ProcessLocalPart(
    string Path,
    string Kind,
    string Description,
    IReadOnlyDictionary<string, string> Details);

/// <summary>The kinds of <see cref="ProcessLocalPart"/>.</summary>
public static class ProcessLocalPartKinds
{
    /// <summary>A client instance for one provider family (<c>clients.{family}.override</c>).</summary>
    public const string Client = "client";

    /// <summary>A wrapper applied to one provider family's client (<c>clients.{family}.middleware[i]</c>).</summary>
    public const string ClientMiddleware = "clientMiddleware";

    /// <summary>A delegate that configures chat options (<c>clients.Chat.configureOptions</c>).</summary>
    public const string ChatOptions = "chatOptions";

    /// <summary>A literal API key or another process-local credential (<c>clients.{family}.provider.authentication</c>).</summary>
    public const string Credential = "credential";

    /// <summary>A code-supplied function (<c>functions[i]</c>).</summary>
    public const string Function = "function";

    /// <summary>A code-supplied capability source, such as an MCP manifest or OpenAPI specification (<c>capabilitySources[i]</c>).</summary>
    public const string CapabilitySource = "capabilitySource";

    /// <summary>The MCP runtime policy with its live providers (<c>mcpOptions</c>).</summary>
    public const string McpOptions = "mcpOptions";

    /// <summary>The Audio runtime parts: attachment options and a live transport (<c>audioRuntimeParts</c>).</summary>
    public const string Audio = "audio";

    /// <summary>A harness instance used instead of activating the harness (<c>toolHarnesses[i].instance</c>).</summary>
    public const string HarnessInstance = "harnessInstance";

    /// <summary>A harness metadata object without a JSON contract (<c>toolHarnesses[i].context</c>).</summary>
    public const string HarnessContext = "harnessContext";

    /// <summary>A dependency supplied to a harness's activation (<c>toolHarnesses[i].dependencies[j]</c>).</summary>
    public const string HarnessDependency = "harnessDependency";

    /// <summary>An activation override for middleware a harness declares (<c>toolHarnesses[i].middlewareOverrides[j]</c>).</summary>
    public const string HarnessMiddlewareOverride = "harnessMiddlewareOverride";

    /// <summary>A runtime skill source owned by a harness (<c>toolHarnesses[i].skillSources[j]</c>).</summary>
    public const string SkillSource = "skillSource";

    /// <summary>A content-backed skill store a harness loads skills from (<c>toolHarnesses[i].skillStores[j]</c>).</summary>
    public const string SkillStore = "skillStore";

    /// <summary>A function or model retry strategy (<c>resilience.functionRetryStrategy</c>, <c>resilience.modelRetryStrategy</c>).</summary>
    public const string RetryStrategy = "retryStrategy";

    /// <summary>A function-result error detector (<c>resilience.errorDetector</c>).</summary>
    public const string ErrorDetector = "errorDetector";

    /// <summary>An external PII detector (<c>privacy.externalPIIDetector</c>).</summary>
    public const string PiiDetector = "piiDetector";

    /// <summary>A custom image handling strategy (<c>imageHandling.strategy</c>).</summary>
    public const string ImageStrategy = "imageStrategy";
}

/// <summary>
/// A process-local value from an optional package that describes itself without running user code.
/// </summary>
internal interface IDescribesProcessLocalPart
{
    /// <summary>Adds the value's details and returns its one-line description.</summary>
    string Describe(IDictionary<string, string> details);
}
