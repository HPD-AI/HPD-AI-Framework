using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using HPD.Agent.AspNetCore.ProviderCredentials;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HPD.Agent.AspNetCore.Tests.Unit;

/// <summary>
/// Signing an account in through the hosting service stores the authorization a run naming that account finds, in the
/// durable credential store, and signing out removes it.
/// </summary>
public sealed class ProviderSignInTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hpd-signin-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task DeviceSignIn_IsListed_IsFoundByARunNamingTheAccount_AndSignsOut()
    {
        // An agent whose chat client names the account (with a model and everything else an agent sets).
        var agent = new AgentConfig
        {
            Name = "assistant",
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    ModelName = "test-model",
                    Provider = new ProviderReference
                    {
                        Key = "oauth-test",
                        Authentication = new OAuthProviderAuthentication { AccountId = "work" }
                    }
                }
            }
        };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTestApplicationCompositions(providers: OAuthComposition());
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddProviderCredentialStore(_directory);
        services.AddSingleton<IProviderAuthenticationStrategy>(new DeviceStrategy());
        services.AddHPDAgentRuntime("hosted", runtime => runtime.AddAgent("assistant", agent));
        await using var provider = services.BuildServiceProvider();
        foreach (var hosted in provider.GetServices<IHostedService>())
            await hosted.StartAsync(CancellationToken.None);
        var accounts = provider.GetRequiredService<IProviderAccountManagementService>();
        var work = new ProviderAccountRequest("oauth-test", "account", "work");

        accounts.ListSignInMethods().Should().ContainSingle().Which.Should().BeEquivalentTo(
            new ProviderSignInMethodDto("oauth-test", "account", ["DeviceAuthorization"], false));

        var challenge = (DeviceAuthorizationChallenge)await accounts.BeginSignInAsync(work, ProviderAuthorizationFlow.DeviceAuthorization);
        challenge.UserCode.Should().Be("ABCD-EFGH");
        (await accounts.AdvanceDeviceSignInAsync(work, challenge.TransactionId)).Status
            .Should().Be(ProviderDeviceAuthorizationStatusKind.Authorized);

        var listed = (await accounts.ListAccountsAsync()).Should().ContainSingle().Subject;
        listed.AccountId.Should().Be("work");
        listed.Status.Should().Be(nameof(ProviderAuthorizationStatusKind.Authorized));

        // The agent's chat client finds the same sign-in.
        var host = provider.GetRequiredKeyedService<HPDAgentHost>("hosted");
        var runtime = host.Runtime;
        var request = new ProviderFamilyClientRuntime(runtime.ProviderComposition!, runtime.ProviderRegistry, runtime.Services)
            .CreateCredentialRequest<IChatClient>(agent, ProviderClientFamily.Chat);
        var coordinator = (ProviderAuthenticationCoordinator)runtime.Services.GetRequiredService<IProviderCredentialSource>();
        await using (var lease = await coordinator.AcquireAsync(await coordinator.PrepareAsync(request)))
        {
            var bearer = lease.Credential.Should().BeOfType<ProviderCredential.BearerToken>().Subject;
            new string(bearer.Value.Value.Span).Should().Be("device-access");
        }

        (await accounts.SignOutAsync(work)).LocalStateDeleted.Should().BeTrue();
        (await accounts.ListAccountsAsync()).Should().BeEmpty();

        foreach (var hosted in provider.GetServices<IHostedService>())
            await hosted.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task DurableStore_ListsOnlyTheScopesOwnAuthorizations()
    {
        var store = new ProviderCredentialStore(_directory, new EphemeralDataProtectionProvider());
        await using var envelope = new ProviderAuthorizationEnvelope
        {
            SchemaVersion = "test.v1",
            ProtectedPayload = new Bytes([1, 2, 3])
        };
        await store.TrySaveAsync(Identity("work", "host"), null, envelope);
        await store.TrySaveAsync(Identity("other", "elsewhere"), null, envelope);

        (await store.ListAsync(new ProviderAuthorizationScope { TrustDomainId = "host" }))
            .Select(static identity => identity.AccountId).Should().Equal("work");
    }

    private static ProviderAuthorizationIdentity Identity(string account, string trustDomain) => new()
    {
        ProviderKey = "oauth-test",
        BackendKey = "account",
        AccountId = account,
        AuthorizationServer = "https://issuer.test",
        ClientIdentity = "client",
        TrustDomainId = trustDomain
    };

    private static ProviderComposition OAuthComposition() => ProviderComposition.Create([
        new ProviderManifestFragment(
            [new Descriptor()],
            [new ProviderRuntimeFactoryRegistration("oauth-test", ["account"], [ProviderClientFamily.Chat],
                () => new OAuthChatProvider())],
            [],
            [])
    ]);

    private sealed class Descriptor : IProviderDescriptor
    {
        private static readonly ProviderFamilyDescriptor Family = new() { Family = ProviderClientFamily.Chat };
        public string ProviderKey => "oauth-test";
        public string DisplayName => "OAuth Test";
        public Uri? DocumentationUri => null;
        public IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families { get; } =
            new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor> { [ProviderClientFamily.Chat] = Family };
        public IReadOnlyDictionary<string, ProviderBackendDescriptor> Backends { get; } =
            new Dictionary<string, ProviderBackendDescriptor>
            {
                ["account"] = new()
                {
                    BackendKey = "account",
                    IsDefault = true,
                    Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor> { [ProviderClientFamily.Chat] = Family },
                    Authentication =
                    [
                        new ProviderAuthenticationDescriptor
                        {
                            Kind = ProviderAuthenticationKind.OAuth,
                            IsDefault = true,
                            IsInteractive = true,
                            SupportedFamilies = new HashSet<ProviderClientFamily> { ProviderClientFamily.Chat }
                        }
                    ]
                }
            };
        public IReadOnlyList<string> Aliases => [];
    }

    private sealed class OAuthChatProvider : TestChatClientProvider
    {
        public OAuthChatProvider() : base(new FakeChatClient()) { }
    }

    /// <summary>A device-flow strategy that authorizes on the first poll.</summary>
    private sealed class DeviceStrategy : IProviderAuthenticationStrategy
    {
        public ProviderAuthenticationStrategyDescriptor Descriptor { get; } = new()
        {
            StrategyId = new ProviderAuthenticationStrategyId("oauth-test.device:v1"),
            ProviderKey = "oauth-test",
            BackendKey = "account",
            Kind = ProviderAuthenticationKind.OAuth,
            Flows = [ProviderAuthorizationFlow.DeviceAuthorization],
            SupportsRefresh = false,
            SupportsRevocation = false
        };

        public ValueTask<NormalizedProviderAuthorizationRequest> NormalizeAsync(
            ProviderCredentialRequest request, CancellationToken cancellationToken = default)
        {
            var oauth = (OAuthProviderAuthentication)request.Authentication;
            string[] scopes = [.. (request.Audience.Scopes ?? []).Concat(oauth.Scopes ?? [])
                .Where(static value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            var scopeIdentity = Hash(string.Join('\n', scopes));
            return ValueTask.FromResult(new NormalizedProviderAuthorizationRequest
            {
                Original = request,
                Identity = new ProviderAuthorizationIdentity
                {
                    ProviderKey = request.ProviderKey,
                    BackendKey = request.BackendKey,
                    AccountId = oauth.AccountId,
                    AuthorizationServer = "https://issuer.test",
                    ClientIdentity = "client",
                    TrustDomainId = request.AuthorizationScope.TrustDomainId,
                    TenantId = request.AuthorizationScope.TenantId,
                    PrincipalId = request.AuthorizationScope.PrincipalId,
                    Resource = request.Audience.Resource?.AbsoluteUri,
                    Audience = request.Audience.Audience
                },
                Grant = new ProviderAuthorizationGrant
                {
                    GrantIdentity = Hash($"{request.Audience.Resource?.AbsoluteUri}|{request.Audience.Audience}|{scopeIdentity}"),
                    RequestedScopes = scopes,
                    RequestedScopeSetIdentity = scopeIdentity,
                    Audience = request.Audience
                }
            });
        }

        public ValueTask<ProviderAuthorizationStart> BeginAuthorizationAsync(
            ProviderAuthorizationBeginContext context, CancellationToken cancellationToken = default)
        {
            var id = Guid.NewGuid().ToString("N");
            var expiry = context.TimeProvider.GetUtcNow().AddMinutes(5);
            return ValueTask.FromResult(new ProviderAuthorizationStart
            {
                TransactionState = new ProviderAuthorizationTransactionState
                {
                    TransactionId = id,
                    Identity = context.Request.Identity,
                    StrategyId = Descriptor.StrategyId,
                    Flow = ProviderAuthorizationFlow.DeviceAuthorization,
                    ExpiresAt = expiry,
                    ProviderState = new Bytes([1])
                },
                Challenge = new DeviceAuthorizationChallenge
                {
                    TransactionId = id,
                    ProviderKey = Descriptor.ProviderKey,
                    BackendKey = Descriptor.BackendKey,
                    AccountId = context.Request.Identity.AccountId,
                    ExpiresAt = expiry,
                    VerificationUri = new Uri("https://issuer.test/device"),
                    UserCode = "ABCD-EFGH"
                }
            });
        }

        public ValueTask<ProviderDeviceAuthorizationProgress> AdvanceDeviceAuthorizationAsync(
            ProviderAuthorizationTransactionState transaction, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ProviderDeviceAuthorizationProgress>(new ProviderDeviceAuthorizationProgress.Authorized
            {
                Transaction = transaction with { ProviderState = new Bytes([2]) },
                Session = new ProviderAuthorizationSession
                {
                    SchemaVersion = "test.v1",
                    Secrets = new Secrets("device-access"),
                    TokenType = "Bearer",
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                    AuthorizationServer = "https://issuer.test",
                    ClientId = "client",
                    TokenEndpointAuthenticationMethod = "none",
                    GrantedScopes = []
                }
            });

        public ValueTask<ProviderCredential> CreateCredentialAsync(
            ProviderAuthorizationIdentity identity, ProviderAuthorizationSession current, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ProviderCredential>(new ProviderCredential.BearerToken(new Chars(new string(current.Secrets.AccessToken.Value.Span))));

        public ValueTask ValidateBrowserAuthorizationResponseAsync(ProviderAuthorizationTransactionState transaction,
            BrowserAuthorizationResponse response, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new NotSupportedException());

        public ValueTask<ProviderAuthorizationSession> CompleteBrowserAuthorizationAsync(ProviderAuthorizationTransactionState transaction,
            BrowserAuthorizationResponse response, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<ProviderAuthorizationSession>(new NotSupportedException());

        public ValueTask<ProviderAuthorizationRefreshResult> RefreshAsync(ProviderAuthorizationIdentity identity,
            ProviderAuthorizationSession current, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<ProviderAuthorizationRefreshResult>(new NotSupportedException());

        public ValueTask<ProviderRevocationResult> RevokeAsync(ProviderAuthorizationIdentity identity,
            ProviderAuthorizationSession current, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ProviderRevocationResult { Revoked = false });

        private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private sealed class Secrets(string access) : IProviderAuthorizationSecretSet
    {
        public IProviderSecretBuffer AccessToken { get; } = new Chars(access);
        public IProviderSecretBuffer? RefreshToken => null;
        public IProviderSecretBuffer? ClientSecret => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Chars(string value) : IProviderSecretBuffer
    {
        public ReadOnlyMemory<char> Value { get; } = value.ToCharArray();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Bytes(byte[] value) : IProviderSensitiveBuffer, IProviderProtectedBuffer
    {
        public ReadOnlyMemory<byte> Value { get; } = value;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
