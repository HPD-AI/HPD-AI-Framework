using HPD.Agent.Client;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;

namespace HPD.Agent.Hosting.Remote;

/// <summary>Connection, retry and composition settings for <c>HPDAgentHostingServices.ConnectAsync</c>.</summary>
public sealed class RemoteHostingOptions
{
    /// <summary>Gets headers applied to every request, such as an authorization header.</summary>
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets a caller-owned <see cref="System.Net.Http.HttpClient"/>. Requests are forwarded through it, so the
    /// caller keeps its handler, base address and lifetime; the services never dispose it. When null, the services
    /// create and keep their own client (over <see cref="HttpMessageHandler"/> when set).
    /// </summary>
    public HttpClient? HttpClient { get; set; }

    /// <summary>Gets or sets the handler of the client the services create. Ignored when <see cref="HttpClient"/> is set.</summary>
    public HttpMessageHandler? HttpMessageHandler { get; set; }

    /// <summary>Gets or sets how long one request may take to return its response headers.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(100);

    /// <summary>Gets or sets the transport's bounded retry policy for replay-safe requests.</summary>
    public HpdAgentRetryOptions Retry { get; set; } = new();

    /// <summary>
    /// Gets or sets the provider composition that encodes and decodes run configurations on <c>/inputs</c>. When null,
    /// the application's generated composition is used.
    /// </summary>
    public ProviderComposition? ProviderComposition { get; set; }

    /// <summary>
    /// Gets or sets the event composition the connected server's event catalog must match. When null, the application's
    /// generated composition is used.
    /// </summary>
    public AgentEventComposition? EventComposition { get; set; }

    /// <summary>
    /// Gets or sets the input composition the connected server's input catalog must match. When null, the application's
    /// generated composition is used.
    /// </summary>
    public AgentInputComposition? InputComposition { get; set; }

    /// <summary>
    /// Gets or sets whether connecting fails with <see cref="RemoteCompositionMismatchException"/> when the server's
    /// event or input digest differs from the local composition. Turn it off only to inspect an incompatible server.
    /// </summary>
    public bool RequireMatchingComposition { get; set; } = true;
}
