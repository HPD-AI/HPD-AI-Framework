using System.Text.Json;
using HPD.AI.Platform.Studio;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using HPD.Agent.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Agent.Studio.Tests;

/// <summary>
/// Naming, defaulting and testing provider connections from the Providers page: connection IDs, which keys belong to
/// which backend, and the rename command end to end.
/// </summary>
public sealed partial class AgentStudioLifecycleCommandTests
{
    private const string RenameMethod = "agent.studio.command.agent.provider.connection.rename";
    private const string DefaultMethod = "agent.studio.command.agent.provider.connection.make-default";

    private static readonly ProviderDescriptor OpenAI = new("openai", "OpenAI", [], [ProviderClientFamily.Chat], null,
        ["openai:ApiKey"], [])
    {
        Backends =
        [
            new("platform", true, [ProviderClientFamily.Chat],
                [new(ProviderAuthenticationKind.ApiKey, true, false, "openai:ApiKey")]),
            new("codex", false, [ProviderClientFamily.Chat],
                [new(ProviderAuthenticationKind.OAuth, true, true, null)]),
        ]
    };

    [Theory]
    [InlineData("key:openai:ApiKey", true)]
    [InlineData("account:openai/codex/work", true)]
    [InlineData("account:openai/codex/not an account", false)]
    [InlineData("account:openai/codex", false)]
    [InlineData("key:", false)]
    [InlineData("secret:openai:ApiKey", false)]
    public void Connection_ids_are_keys_or_accounts(string connectionId, bool valid)
    {
        AgentStudioProviderConnections.Connection? connection = AgentStudioProviderConnections.Parse(connectionId);

        Assert.Equal(valid, connection is not null);
        if (connection is not null) Assert.Equal(connectionId, AgentStudioProviderConnections.Id(connection));
    }

    [Theory]
    [InlineData("openai:apikey", "openai:ApiKey")]
    [InlineData("openai:ApiKey_team_billing", "openai:ApiKey_team_billing")]
    [InlineData("OPENAI:APIKEY_team2", "openai:ApiKey_team2")]
    [InlineData("openai:ApiKey_Team", null)]
    [InlineData("openai:ApiKey_", null)]
    [InlineData("openai:ApiKey__a", null)]
    [InlineData("openai:ApiKey-team", null)]
    [InlineData("anthropic:ApiKey", null)]
    public void Further_keys_are_the_declared_name_and_a_lowercase_slug(string name, string? owned)
    {
        Assert.Equal(owned, AgentStudioProviderConnections.KeyOwner([OpenAI], name)?.SecretName);
    }

    [Theory]
    [InlineData("platform", "key:openai:ApiKey_team", true)]
    [InlineData("codex", "key:openai:ApiKey_team", false)]
    [InlineData("codex", "account:openai/codex/work", true)]
    [InlineData("platform", "account:openai/codex/work", false)]
    [InlineData("missing", "key:openai:ApiKey", false)]
    public void A_connection_fits_only_a_backend_that_authenticates_with_it(string backend, string connectionId, bool fits)
    {
        Assert.Equal(fits, AgentStudioProviderConnections.Fits([OpenAI], "openai", backend,
            AgentStudioProviderConnections.Parse(connectionId)!));
    }

    [Fact]
    public async Task Renaming_a_key_records_its_name_and_never_touches_the_key()
    {
        var store = new MemorySecretStore();
        store.Values["OpenAI:ApiKey"] = Key;
        var catalog = new MemoryCatalog();
        (LifecycleHarness harness, AgentStudioProviderConnectionCommandProducer producer) = await ConnectionHarnessAsync(
            store, catalog, AgentStudioExperimentContracts.RenameConnection);

        StudioCanonicalJson preview = Assert.IsType<StudioCanonicalJson>(await producer.PreviewAsync(
            harness.Invocation(RenameMethod + ".preview", KeyPreviewRequest(harness, "agent.provider.connection.rename",
                new { connectionId = "key:OpenAI:ApiKey", displayName = "  Team billing  " })),
            CancellationToken.None));
        StudioL41JsonValidator.Require(preview, harness.Runtime.Endpoints
            .Single(value => value.EndpointId == RenameMethod + ".preview").ResultNodeId, harness.Runtime.Types);
        StudioCanonicalJson executed = Assert.IsType<StudioCanonicalJson>(await producer.ExecuteAsync(
            harness.Invocation(RenameMethod + ".execute", UnacknowledgedExecuteRequest(harness, preview,
                "agent.provider.connection.rename")), CancellationToken.None));

        Assert.Equal("Team billing", catalog.Names["key:OpenAI:ApiKey"]);
        Assert.Equal(Key, store.Values["OpenAI:ApiKey"]);
        using JsonDocument document = JsonDocument.Parse(executed.ToArray());
        Assert.Equal("renamed", document.RootElement.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("key:Missing:Secret")]
    [InlineData("key:Other:ApiKey")]
    [InlineData("account:openai/codex/work")]
    public async Task Renaming_refuses_a_connection_that_is_not_there(string connectionId)
    {
        var catalog = new MemoryCatalog();
        (LifecycleHarness harness, AgentStudioProviderConnectionCommandProducer producer) = await ConnectionHarnessAsync(
            new MemorySecretStore(), catalog, AgentStudioExperimentContracts.RenameConnection);

        Assert.Null(await producer.PreviewAsync(harness.Invocation(RenameMethod + ".preview",
            KeyPreviewRequest(harness, "agent.provider.connection.rename", new { connectionId, displayName = "x" })),
            CancellationToken.None));
        Assert.Empty(catalog.Names);
    }

    [Fact]
    public async Task Making_a_default_refuses_a_backend_the_runtime_does_not_have()
    {
        var store = new MemorySecretStore();
        store.Values["OpenAI:ApiKey"] = Key;
        var catalog = new MemoryCatalog();
        (LifecycleHarness harness, AgentStudioProviderConnectionCommandProducer producer) = await ConnectionHarnessAsync(
            store, catalog, AgentStudioExperimentContracts.MakeDefaultConnection);

        Assert.Null(await producer.PreviewAsync(harness.Invocation(DefaultMethod + ".preview",
            KeyPreviewRequest(harness, "agent.provider.connection.make-default",
                new { backendKey = "platform", connectionId = "key:OpenAI:ApiKey", providerKey = "openai" })),
            CancellationToken.None));
        Assert.Empty(catalog.Defaults);
    }

    private static async Task<(LifecycleHarness, AgentStudioProviderConnectionCommandProducer)> ConnectionHarnessAsync(
        MemorySecretStore store, MemoryCatalog catalog, string commandId)
    {
        AgentRuntime runtime = await new AgentRuntimeBuilder()
            .AddSecretResolver(store)
            .AddAgent("assistant", new AgentConfig { Name = "assistant" })
            .BuildAsync();
        var host = new HPDAgentHost(runtime);
        LifecycleHarness harness = Harness(configure: services =>
        {
            services.AddSingleton(host);
            services.AddSingleton<ISecretStore>(store);
            services.AddSingleton<IProviderConnectionCatalog>(catalog);
            services.AddSingleton<IAgentCompositionService>(new KeyedComposition(new AgentCompositionService(host)));
        });
        return (harness, new AgentStudioProviderConnectionCommandProducer(harness.Services, commandId));
    }

    private static StudioCanonicalJson UnacknowledgedExecuteRequest(
        LifecycleHarness harness, StudioCanonicalJson preview, string commandId)
    {
        using JsonDocument document = JsonDocument.Parse(preview.ToArray());
        return Json(new
        {
            acknowledgements = Array.Empty<object>(),
            commandId,
            freshAuthentication = (string?)null,
            pageId = "provider.catalog",
            preview = document.RootElement.Clone(),
            requestIdentity = "provider-connection-1",
            responseAuthorityChecksum = Hex(harness.Authority.Checksum),
            target = ApplicationTarget(),
        });
    }

    private sealed class MemoryCatalog : IProviderConnectionCatalog
    {
        public Dictionary<string, string?> Names { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ProviderAuthentication> Defaults { get; } = new(StringComparer.Ordinal);

        public ProviderAuthentication? GetDefault(string providerKey, string backendKey) =>
            Defaults.GetValueOrDefault(ProviderConnectionIds.DefaultKey(providerKey, backendKey));

        public ValueTask<ProviderConnectionCatalogSnapshot> ReadAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ProviderConnectionCatalogSnapshot(
                Names.ToDictionary(static item => item.Key, static item => new ProviderConnectionMetadata(item.Value, DateTimeOffset.UnixEpoch)),
                Defaults));

        public ValueTask SetDisplayNameAsync(string connectionId, string? displayName, CancellationToken cancellationToken = default)
        {
            Names[connectionId] = displayName;
            return ValueTask.CompletedTask;
        }

        public ValueTask SetDefaultAsync(string providerKey, string backendKey, ProviderAuthentication? authentication,
            CancellationToken cancellationToken = default)
        {
            if (authentication is null) Defaults.Remove(ProviderConnectionIds.DefaultKey(providerKey, backendKey));
            else Defaults[ProviderConnectionIds.DefaultKey(providerKey, backendKey)] = authentication;
            return ValueTask.CompletedTask;
        }

        public ValueTask ForgetAsync(string connectionId, CancellationToken cancellationToken = default)
        {
            Names.Remove(connectionId);
            return ValueTask.CompletedTask;
        }
    }
}
