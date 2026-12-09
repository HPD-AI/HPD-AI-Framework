using FluentAssertions;
using HPD.Agent.AspNetCore.ProviderCredentials;
using HPD.Agent.Providers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.Unit;

/// <summary>Connection names and the runtime default per provider backend, kept beside the credential store.</summary>
public sealed class ProviderConnectionCatalogTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hpd-connections-" + Guid.NewGuid().ToString("N"));
    private readonly EphemeralDataProtectionProvider _dataProtection = new();

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Names_AndDefaults_SurviveANewStoreInstance()
    {
        var store = new ProviderCredentialStore(_directory, _dataProtection);
        await store.SetDisplayNameAsync("key:openai:ApiKey_team", "Team billing key");
        await store.SetDefaultAsync("openai", "platform", new ApiKeyProviderAuthentication { SecretKey = "openai:ApiKey_team" });

        var reopened = new ProviderCredentialStore(_directory, _dataProtection);
        var snapshot = await reopened.ReadAsync();

        snapshot.Connections["key:openai:ApiKey_team"].DisplayName.Should().Be("Team billing key");
        reopened.GetDefault("openai", "platform").Should().BeOfType<ApiKeyProviderAuthentication>()
            .Which.SecretKey.Should().Be("openai:ApiKey_team");
        reopened.GetDefault("openai", "codex").Should().BeNull();
    }

    [Fact]
    public async Task Rename_KeepsCreationTime_AndBlankClearsTheName()
    {
        var store = new ProviderCredentialStore(_directory, _dataProtection);
        await store.SetDisplayNameAsync("key:openai:ApiKey", "First");
        var created = (await store.ReadAsync()).Connections["key:openai:ApiKey"].CreatedAt;

        await store.SetDisplayNameAsync("key:openai:ApiKey", "  ");

        var metadata = (await store.ReadAsync()).Connections["key:openai:ApiKey"];
        metadata.DisplayName.Should().BeNull();
        metadata.CreatedAt.Should().Be(created);
    }

    [Fact]
    public async Task Forget_RemovesTheNameAndAnyDefaultThatNamesTheCredential()
    {
        var store = new ProviderCredentialStore(_directory, _dataProtection);
        await store.SetDisplayNameAsync("account:openai/codex/work", "Work");
        await store.SetDefaultAsync("openai", "codex", new OAuthProviderAuthentication { AccountId = "work" });
        await store.SetDefaultAsync("openai", "platform", new ApiKeyProviderAuthentication { SecretKey = "openai:ApiKey" });

        await store.ForgetAsync("account:openai/codex/work");

        (await store.ReadAsync()).Connections.Should().NotContainKey("account:openai/codex/work");
        store.GetDefault("openai", "codex").Should().BeNull();
        store.GetDefault("openai", "platform").Should().NotBeNull();
    }

    [Fact]
    public async Task ClearingADefault_FallsBackToNone()
    {
        var store = new ProviderCredentialStore(_directory, _dataProtection);
        await store.SetDefaultAsync("openai", "platform", new ApiKeyProviderAuthentication { SecretKey = "openai:ApiKey" });

        await store.SetDefaultAsync("openai", "platform", null);

        store.GetDefault("openai", "platform").Should().BeNull();
    }

    [Fact]
    public async Task ADamagedCatalog_MeansNoDefaults_NotAFailure()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(Path.Combine(_directory, "connections.json"), "{ not json");

        new ProviderCredentialStore(_directory, _dataProtection).GetDefault("openai", "platform").Should().BeNull();
    }

    [Fact]
    public void AddProviderCredentialStore_RegistersTheCatalogAndDefaults()
    {
        var services = new ServiceCollection().AddProviderCredentialStore(_directory).BuildServiceProvider();

        var store = services.GetRequiredService<ProviderCredentialStore>();
        services.GetRequiredService<IProviderConnectionCatalog>().Should().BeSameAs(store);
        services.GetRequiredService<IProviderAuthenticationDefaults>().Should().BeSameAs(store);
    }
}
