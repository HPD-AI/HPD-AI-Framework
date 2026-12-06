using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using HPD.Agent.AspNetCore.ProviderCredentials;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using HPD.Agent.Secrets;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HPD.Agent.AspNetCore.Tests.Unit;

/// <summary>One durable store for saved API keys, OAuth authorizations and sign-ins in progress.</summary>
public sealed class ProviderCredentialStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hpd-credentials-" + Guid.NewGuid().ToString("N"));
    private readonly EphemeralDataProtectionProvider _dataProtection = new();

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task SavedKey_ResolvesByName_IgnoringCase_AndIsEncryptedOnDisk()
    {
        var store = new ProviderCredentialStore(_directory, _dataProtection);

        await store.SaveAsync("OpenAI:ApiKey", "sk-test-123".AsMemory());

        var resolved = await store.ResolveAsync("openai:apikey");
        resolved!.Value.Value.Should().Be("sk-test-123");
        resolved.Value.Source.Should().Be("secret-store:OpenAI:ApiKey");
        (await store.ListAsync()).Should().Equal("OpenAI:ApiKey");
        foreach (var file in Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories))
            (await File.ReadAllTextAsync(file)).Should().NotContain("sk-test-123");
    }

    [Fact]
    public async Task SavedKey_SurvivesANewStoreInstance_AndCanBeReplacedAndDeleted()
    {
        await new ProviderCredentialStore(_directory, _dataProtection).SaveAsync("Anthropic:ApiKey", "first".AsMemory());
        var store = new ProviderCredentialStore(_directory, _dataProtection);

        (await store.ResolveAsync("Anthropic:ApiKey"))!.Value.Value.Should().Be("first");
        await store.SaveAsync("anthropic:apikey", "second".AsMemory());
        (await store.ResolveAsync("Anthropic:ApiKey"))!.Value.Value.Should().Be("second");
        (await store.ListAsync()).Should().HaveCount(1);

        (await store.DeleteAsync("Anthropic:ApiKey")).Should().BeTrue();
        (await store.ResolveAsync("Anthropic:ApiKey")).Should().BeNull();
        (await store.DeleteAsync("Anthropic:ApiKey")).Should().BeFalse();
        (await store.ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task SavedKey_FromAnotherKeyRing_DoesNotResolve()
    {
        await new ProviderCredentialStore(_directory, _dataProtection).SaveAsync("OpenAI:ApiKey", "sk".AsMemory());

        var other = new ProviderCredentialStore(_directory, new EphemeralDataProtectionProvider());

        (await other.ResolveAsync("OpenAI:ApiKey")).Should().BeNull();
    }

    [Fact]
    public async Task Authorization_RoundTripsThroughTheProtector_WithRevisions()
    {
        var store = new ProviderCredentialStore(_directory, _dataProtection);
        var protector = new ProviderCredentialProtector(_dataProtection);
        var identity = Identity("work");

        await using (var envelope = await protector.ProtectAsync(identity, Session("access-1", "refresh-1")))
            (await store.TrySaveAsync(identity, null, envelope)).Should().BeOfType<ProviderAuthorizationWriteResult.Written>();

        await using var record = (await store.LoadAsync(identity))!;
        await using (var session = await protector.UnprotectAsync(identity, record.Envelope))
        {
            new string(session.Secrets.AccessToken.Value.Span).Should().Be("access-1");
            new string(session.Secrets.RefreshToken!.Value.Span).Should().Be("refresh-1");
            session.Subject.Should().Be("user@example.com");
        }

        await using (var stale = await protector.ProtectAsync(identity, Session("access-2", null)))
        {
            var conflict = await store.TrySaveAsync(identity, "not-the-revision", stale);
            conflict.Should().BeOfType<ProviderAuthorizationWriteResult.Conflict>();
            await ((ProviderAuthorizationWriteResult.Conflict)conflict).DisposeAsync();
        }

        (await store.TryDeleteAsync(identity, "not-the-revision")).Should().BeFalse();
        (await store.TryDeleteAsync(identity, record.Revision)).Should().BeTrue();
        (await store.LoadAsync(identity)).Should().BeNull();
    }

    [Fact]
    public async Task Authorization_OpenedForAnotherIdentity_Fails()
    {
        var protector = new ProviderCredentialProtector(_dataProtection);
        await using var envelope = await protector.ProtectAsync(Identity("work"), Session("access", null));

        var open = async () => await protector.UnprotectAsync(Identity("personal"), envelope);

        await open.Should().ThrowAsync<CryptographicException>();
    }

    [Fact]
    public async Task Transaction_IsScoped_ConsumedOnce_AndDroppedWhenExpired()
    {
        var time = new ManualTime(DateTimeOffset.Parse("2026-12-06T12:00:00Z"));
        var store = new ProviderCredentialStore(_directory, _dataProtection, time);
        var protector = new ProviderCredentialProtector(_dataProtection);
        var scope = new ProviderAuthorizationScope { TrustDomainId = "host" };

        await using var envelope = await protector.ProtectAsync(Transaction("t1", time.GetUtcNow().AddMinutes(10)));
        var revision = await store.CreateAsync(envelope);

        (await store.LoadAsync("t1", "another-scope")).Should().BeNull();
        await using (var loaded = (await store.LoadAsync("t1", envelope.AuthorizationScopeIdentity))!)
        await using (var state = await protector.UnprotectAsync(loaded.Envelope, scope))
            Encoding.UTF8.GetString(state.ProviderState.Value.Span).Should().Be("pkce-verifier");

        (await store.TryConsumeAsync("t1", envelope.AuthorizationScopeIdentity, revision)).Should().BeTrue();
        (await store.TryConsumeAsync("t1", envelope.AuthorizationScopeIdentity, revision)).Should().BeFalse();

        await using var later = await protector.ProtectAsync(Transaction("t2", time.GetUtcNow().AddMinutes(10)));
        await store.CreateAsync(later);
        time.Now = time.Now.AddMinutes(11);
        (await store.LoadAsync("t2", later.AuthorizationScopeIdentity)).Should().BeNull();
    }

    [Fact]
    public async Task AddProviderCredentialStore_PutsSavedKeysInTheRuntimeSecretChain_AndIsTheDefaultOAuthStore()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTestApplicationCompositions(new FakeChatClient());
        services.AddSingleton<IDataProtectionProvider>(_dataProtection);
        services.AddProviderCredentialStore(_directory);
        services.AddHPDAgentRuntime("hosted", runtime => runtime.AddAgent("assistant", TestAgentDefinitions.Create("assistant")));
        await using var provider = services.BuildServiceProvider();

        await provider.GetRequiredService<ISecretStore>().SaveAsync("Studio:SavedKey", "from-studio".AsMemory());
        foreach (var hosted in provider.GetServices<IHostedService>())
            await hosted.StartAsync(CancellationToken.None);

        var runtime = provider.GetRequiredKeyedService<HPDAgentHost>("hosted").Runtime;
        var resolved = await runtime.SecretResolver.ResolveAsync("studio:savedkey");
        resolved!.Value.Value.Should().Be("from-studio");
        resolved.Value.Source.Should().StartWith("secret-store:");

        var registration = provider.GetRequiredService<ProviderAuthorizationStoreRegistration>();
        registration.IsDefault.Should().BeTrue();
        registration.Identity.Should().Be(ProviderCredentialServiceCollectionExtensions.StoreIdentity);
        provider.GetRequiredService<IProviderAuthorizationTransactionStore>()
            .Should().BeSameAs(provider.GetRequiredService<ProviderCredentialStore>());

        foreach (var hosted in provider.GetServices<IHostedService>())
            await hosted.StopAsync(CancellationToken.None);
    }

    private static ProviderAuthorizationIdentity Identity(string account) => new()
    {
        ProviderKey = "openai",
        BackendKey = "codex",
        AccountId = account,
        AuthorizationServer = "https://auth.openai.com",
        ClientIdentity = "client",
        TrustDomainId = "host"
    };

    private static ProviderAuthorizationSession Session(string access, string? refresh) => new()
    {
        SchemaVersion = "test.v1",
        Secrets = new TestSecrets(access, refresh),
        TokenType = "Bearer",
        AuthorizationServer = "https://auth.openai.com",
        Subject = "user@example.com"
    };

    private static ProviderAuthorizationTransactionState Transaction(string id, DateTimeOffset expiresAt) => new()
    {
        TransactionId = id,
        Identity = Identity("work"),
        StrategyId = new("openai.codex.v1"),
        Flow = ProviderAuthorizationFlow.AuthorizationCodePkce,
        ExpiresAt = expiresAt,
        ProviderState = new TestBytes(Encoding.UTF8.GetBytes("pkce-verifier"))
    };

    private sealed class TestSecrets(string access, string? refresh) : IProviderAuthorizationSecretSet
    {
        public IProviderSecretBuffer AccessToken { get; } = new TestChars(access);
        public IProviderSecretBuffer? RefreshToken { get; } = refresh is null ? null : new TestChars(refresh);
        public IProviderSecretBuffer? ClientSecret => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestChars(string value) : IProviderSecretBuffer
    {
        public ReadOnlyMemory<char> Value { get; } = value.ToCharArray();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestBytes(byte[] value) : IProviderSensitiveBuffer
    {
        public ReadOnlyMemory<byte> Value { get; } = value;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
